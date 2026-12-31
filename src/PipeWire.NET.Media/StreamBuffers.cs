#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Media;

/// <summary>
/// The buffers of a stream on their way between producer and consumer: one per cycle for the handler, or taken by the
/// producer on its own thread.
/// </summary>
/// <param name="core">The stream.</param>
/// <param name="owner">Whose buffers they are.</param>
/// <param name="logger">Where the first buffer is described.</param>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1031",
    Justification = "An exception that leaves a native callback ends the process, so what the callback raised is recorded instead."
)]
internal sealed partial class StreamBuffers(
    PipeWireStreamCore core,
    PipeWireStream owner,
    ILogger logger
)
{
    // SAFETY: a buffer is touched only between the stream's adding and removing it, on the loop or under its lock.
    private readonly ILogger _logger = logger;

    // Buffers someone outside a cycle has. Under the loop lock.
    private readonly HashSet<nint> _outside = [];

    // The memory of the buffers that were kept, until the stream takes them away. Under the loop lock.
    private readonly Dictionary<nint, BufferMemory> _memory = [];

    // The buffer the running handler has, whether it does not want it, and the hold it asked for. Loop thread only.
    private unsafe pw_buffer* _current;
    private bool _skipCurrent;
    private BufferHold? _holdCurrent;
    private SyncRelease _releaseCurrent;
    private bool _firstBufferLogged;

    private volatile bool _producerDequeues;

    // The stream's buffer queues are rings with one producer and one consumer each. The processing thread recycles buffers
    // and queues from its own callback, and pw_stream_dequeue_buffer puts a busy buffer back (stream.c), so another thread
    // doing the same at that moment corrupts them. From outside these run under the data loop's lock.
    private enum RingOperation
    {
        // A free buffer, unless a frame already waits: a producer faster than its consumer would otherwise fill the queue
        // and the consumer would fall behind by its length.
        DequeueOne,
        Queue,
        Return,
    }

    /// <summary>
    /// Gets or sets a value indicating whether the producer takes buffers on its own thread (<see cref="Take"/>). Cycles then leave the buffers alone and
    /// publish what it queued: each of the stream's queues has one reader.
    /// </summary>
    internal bool ProducerDequeues
    {
        get => _producerDequeues;
        set => _producerDequeues = value;
    }

    /// <summary>Runs a cycle: hands its buffer to the owner and queues it back afterwards.</summary>
    /// <param name="stream">The stream, on its processing thread.</param>
    /// <safety>The stream is the core's own, in its process callback.</safety>
    internal unsafe void Process(pw_stream* stream)
    {
        if (_producerDequeues)
        {
            return;
        }

        unsafe
        {
            pw_buffer* buffer = Dequeue(stream);
            if (buffer is null)
            {
                LogDequeueEmpty();
                return;
            }

            _current = buffer;
            _skipCurrent = false;
            try
            {
                Deliver(stream, buffer);
            }
            catch (Exception exception)
            {
                // Deliberately not logged: this can be a realtime thread. The application reads it from the stream.
                core.Faults.Record(exception);
            }
            finally
            {
                _current = null;
                EndCycle(stream, buffer);
            }
        }
    }

    /// <summary>From inside a handler: the buffer goes back without counting as consumed.</summary>
    internal void SkipCurrent()
    {
        RequireCycle();
        _skipCurrent = true;
    }

    /// <summary>What the producer of the current buffer waits for. The cycle signals it, or the hold when there is one.</summary>
    /// <param name="release">The release point.</param>
    internal void SetRelease(SyncRelease release) => _releaseCurrent = release;

    /// <summary>From inside a handler: keeps the buffer until the hold is released.</summary>
    /// <returns>The hold, with one holder more, or null when its memory cannot outlive the pool.</returns>
    /// <exception cref="IOException">The process has no file descriptors left.</exception>
    internal BufferHold? HoldCurrent()
    {
        RequireCycle();
        if (_holdCurrent is null)
        {
            unsafe
            {
                if (MemoryOf(_current) is not { } memory)
                {
                    return null;
                }

                _holdCurrent = new BufferHold(this, _current, memory, _releaseCurrent);
            }

            _releaseCurrent = default;
        }

        _ = _holdCurrent.TryAdd();
        return _holdCurrent;
    }

    /// <summary>Hands a held buffer back.</summary>
    /// <param name="buffer">The buffer.</param>
    /// <param name="release">What its producer waits for, signalled first.</param>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal unsafe void Return(pw_buffer* buffer, SyncRelease release)
    {
        core.Signal(release);
        unsafe
        {
            _ = Queue(buffer, publish: true);
        }
    }

    /// <summary>
    /// Takes a free buffer for the producer to fill on its own thread; <see cref="Queue"/> hands it back. Null when none is
    /// free, when a frame still waits for the consumer, or when the stream has gone.
    /// </summary>
    /// <safety>The caller queues the buffer again, and leaves it alone once the stream has removed it.</safety>
    internal unsafe pw_buffer* Take()
    {
        using StreamAccess access = core.Enter();
        if (!access.IsOpen)
        {
            return null;
        }

        unsafe
        {
            pw_buffer* buffer = OnDataLoop(access.Stream, RingOperation.DequeueOne, buffer: null);
            if (buffer is not null)
            {
                _outside.Add((nint)buffer);
            }
            else
            {
                // A frame may still wait because its cycle found the one before it not yet taken, as happens while a
                // consumer joins. Nothing else would ask for the cycle that takes it.
                core.Cycles.Trigger();
            }

            return buffer;
        }
    }

    /// <summary>Whether a buffer is still out. Under the loop lock.</summary>
    /// <param name="buffer">The buffer.</param>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal unsafe bool IsOutside(pw_buffer* buffer)
    {
        unsafe
        {
            return _outside.Contains((nint)buffer);
        }
    }

    /// <summary>Hands a buffer back that was taken or held.</summary>
    /// <param name="buffer">The buffer.</param>
    /// <param name="publish">Whether it counts: a producer's holds a frame, a consumer's was read.</param>
    /// <returns>False when the stream has taken the buffer away meanwhile, or has gone.</returns>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal unsafe bool Queue(pw_buffer* buffer, bool publish)
    {
        using StreamAccess access = core.Enter();
        unsafe
        {
            if (!access.IsOpen || !_outside.Remove((nint)buffer))
            {
                return false;
            }

            _ = OnDataLoop(
                access.Stream,
                publish ? RingOperation.Queue : RingOperation.Return,
                buffer
            );
            return true;
        }
    }

    /// <summary>The stream takes a buffer away: whoever has it has nothing to hand back any more.</summary>
    /// <param name="buffer">The buffer.</param>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal unsafe void Removed(pw_buffer* buffer)
    {
        unsafe
        {
            _ = _outside.Remove((nint)buffer);
            if (_memory.Remove((nint)buffer, out BufferMemory? memory))
            {
                memory.Release();
            }
        }
    }

    private static unsafe pw_buffer* OnDataLoop(
        pw_stream* stream,
        RingOperation operation,
        pw_buffer* buffer
    )
    {
        unsafe
        {
            RingCall call = new()
            {
                Stream = stream,
                Buffer = buffer,
                Operation = operation,
            };
            int result = LoopCalls.Locked(Native.pw_stream_get_data_loop(stream), &OnLocked, &call);

            // A loop without that method processes on the caller's thread, so there is nothing to race with.
            if (result == -NativeLibc.EOPNOTSUPP)
            {
                Run(&call);
            }

            return call.Buffer;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnLocked(
        spa_loop* loop,
        bool isAsync,
        uint seq,
        void* data,
        nuint size,
        void* userData
    )
    {
        unsafe
        {
            Run((RingCall*)userData);
        }

        return 0;
    }

    private static unsafe void Run(RingCall* call)
    {
        unsafe
        {
            switch (call->Operation)
            {
                case RingOperation.DequeueOne:
                    call->Buffer = StreamClock.Read(call->Stream) is { Queue.QueuedBuffers: > 0 }
                        ? null
                        : Native.pw_stream_dequeue_buffer(call->Stream);
                    break;
                case RingOperation.Queue:
                    _ = Native.pw_stream_queue_buffer(call->Stream, call->Buffer);
                    break;
                case RingOperation.Return:
                    _ = Native.pw_stream_return_buffer(call->Stream, call->Buffer);
                    break;
            }
        }
    }

    // One buffer; for live video the newest, with the older ones going straight back, as upstream's video-play does.
    private unsafe pw_buffer* Dequeue(pw_stream* stream)
    {
        unsafe
        {
            pw_buffer* buffer = Native.pw_stream_dequeue_buffer(stream);
            if (buffer is null || !owner.WantsNewestOnly)
            {
                return buffer;
            }

            for (
                pw_buffer* newer = Native.pw_stream_dequeue_buffer(stream);
                newer is not null;
                newer = Native.pw_stream_dequeue_buffer(stream)
            )
            {
                _ = Native.pw_stream_queue_buffer(stream, buffer);
                buffer = newer;
                owner.OnBufferSkipped();
            }

            return buffer;
        }
    }

    private unsafe void Deliver(pw_stream* stream, pw_buffer* buffer)
    {
        unsafe
        {
            // The count and the array are separate fields of memory this process does not own.
            spa_buffer* content = buffer->buffer;
            if (content is null || content->datas is null || content->n_datas == 0)
            {
                return;
            }

            spa_data* first = &content->datas[0];
            if (!_firstBufferLogged)
            {
                _firstBufferLogged = true;
                LogFirstBuffer(
                    content->n_datas,
                    first->type,
                    first->chunk is null ? 0u : first->chunk->size,
                    first->maxsize
                );
            }

            owner.OnBuffer(first, buffer, StreamClock.Read(stream) ?? StreamClock.Unknown);
        }
    }

    // Queued back, unless the handler holds it. A buffer it did not want is returned instead, which does not count as
    // consumed: the depth of the queue, which rate controllers read, stays what was really taken.
    private unsafe void EndCycle(pw_stream* stream, pw_buffer* buffer)
    {
        unsafe
        {
            BufferHold? hold = _holdCurrent;
            _holdCurrent = null;
            core.Signal(_releaseCurrent);
            _releaseCurrent = default;
            if (hold is not null)
            {
                _outside.Add((nint)buffer);
                hold.Release();
            }
            else if (_skipCurrent)
            {
                _ = Native.pw_stream_return_buffer(stream, buffer);
            }
            else
            {
                _ = Native.pw_stream_queue_buffer(stream, buffer);
            }
        }
    }

    private unsafe BufferMemory? MemoryOf(pw_buffer* buffer)
    {
        unsafe
        {
            if (_memory.TryGetValue((nint)buffer, out BufferMemory? memory))
            {
                return memory;
            }

            memory = BufferMemory.Of(buffer->buffer);
            if (memory is not null)
            {
                _memory.Add((nint)buffer, memory);
            }

            return memory;
        }
    }

    private void RequireCycle()
    {
        unsafe
        {
            if (!core.IsOnLoopThread || _current is null)
            {
                throw new InvalidOperationException(
                    "A frame can be held or skipped only inside the handler it was delivered to."
                );
            }
        }
    }

    [LoggerMessage(
        EventId = 2003,
        Level = LogLevel.Debug,
        Message = "first buffer: n_datas={Blocks} type={DataType} size={Size} maxsize={MaxSize}"
    )]
    private partial void LogFirstBuffer(uint blocks, uint dataType, uint size, uint maxSize);

    [LoggerMessage(
        EventId = 2004,
        Level = LogLevel.Trace,
        Message = "process: no buffer dequeued (producer underrun or not yet started)"
    )]
    private partial void LogDequeueEmpty();

    [StructLayout(LayoutKind.Auto)]
    private struct RingCall
    {
        /// <safety>Set for one call that is made at once.</safety>
        internal unsafe pw_stream* Stream;

        /// <safety>Set for one call that is made at once.</safety>
        internal unsafe pw_buffer* Buffer;
        internal RingOperation Operation;
    }
}
