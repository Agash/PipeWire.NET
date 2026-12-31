#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>
/// The realtime half of a <see cref="PipeWireNodeProvider"/>: the buffers of its port and what happens to them in a cycle.
/// </summary>
/// <remarks>
/// Cycles run on the data loop. The loop thread hands over buffers and areas in the meantime; what a running cycle must not
/// lose is swapped under the data loop's lock.
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed class NodeCycle(SpaDirection direction)
{
    // SAFETY: the graph's areas and buffers are swapped on the data loop, so a cycle sees either the old or the
    // new ones, and buffer numbers are checked against how many there are.
    // One pointer in memory the collector leaves in place, so that it is swapped by native code alone.
    private readonly nint[] _io = GC.AllocateArray<nint>(1, pinned: true);
    private unsafe spa_io_position* _position;
    private unsafe pw_loop* _loop;
    private unsafe spa_buffer** _buffers;
    private uint _count;
    private uint _next;
    private bool[] _free = [];
    private volatile bool _closed;

    /// <summary>Gets how many buffers there are.</summary>
    internal int BufferCount => (int)_count;

    /// <summary>Gets a value indicating whether the graph has run a cycle.</summary>
    internal bool HasRun { get; private set; }

    /// <summary>Gets a value indicating whether a cycle moved data.</summary>
    internal bool HasProcessed { get; private set; }

    /// <summary>Takes the loop the cycles run on, null when the context has none.</summary>
    /// <safety>The loop outlives the node.</safety>
    internal unsafe void Attach(pw_loop* loop)
    {
        unsafe
        {
            _loop = loop;
        }
    }

    /// <summary>Takes the area with the graph's position, which says how much one cycle is.</summary>
    /// <remarks>A plain store, as in audioconvert: the pointer is swapped whole and read once in a cycle.</remarks>
    /// <safety>The area stays valid until it is replaced.</safety>
    internal unsafe void SetPosition(spa_io_position* area)
    {
        unsafe
        {
            _position = area;
        }
    }

    /// <summary>Takes the area that says which buffer is current. Once this returns, no cycle uses the one before.</summary>
    /// <remarks>
    /// <c>spa/node/node.h</c> allows this while the node runs and leaves it to the node to synchronise with its processing;
    /// audioconvert does the same (<c>spa_loop_locked(this->data_loop, do_set_port_io, ...)</c>).
    /// </remarks>
    /// <safety>The area stays valid until it is replaced.</safety>
    internal unsafe void SetIo(spa_io_buffers* area)
    {
        unsafe
        {
            var swap = new IoSwap
            {
                Slot = (nint*)Marshal.UnsafeAddrOfPinnedArrayElement(_io, 0),
                Area = _closed ? 0 : (nint)area,
            };
            if (_loop is null)
            {
                *swap.Slot = swap.Area;
                return;
            }

            _ = LoopCalls.Locked(_loop, &OnSwapIo, &swap);
        }
    }

    /// <summary>Takes the buffers, none to give them back.</summary>
    /// <safety>The buffers stay valid until they are replaced, which happens between cycles.</safety>
    internal unsafe void UseBuffers(spa_buffer** buffers, uint count)
    {
        unsafe
        {
            // The count is what a cycle goes by: first to go and last to arrive, so that it never describes buffers that are
            // not there.
            Volatile.Write(ref _count, 0);
            _next = 0;
            if (buffers is null || count == 0 || _closed)
            {
                _buffers = null;
                _free = [];
                return;
            }

            bool[] free = new bool[count];
            Array.Fill(free, value: true);
            _free = free;
            _buffers = buffers;
            Volatile.Write(ref _count, count);
        }
    }

    /// <summary>Marks a buffer free again.</summary>
    /// <returns>False when there is no such buffer.</returns>
    internal bool TryReuse(uint buffer)
    {
        uint count = Volatile.Read(ref _count);
        bool[] free = _free;
        if (buffer >= count || buffer >= (uint)free.Length)
        {
            return false;
        }

        free[buffer] = true;
        return true;
    }

    /// <summary>Lets go of everything the graph handed over. Once this returns, no cycle uses any of it.</summary>
    internal void Close()
    {
        _closed = true;
        unsafe
        {
            SetIo(area: null);
            UseBuffers(buffers: null, count: 0);
            _position = null;
        }
    }

    /// <summary>Runs one cycle.</summary>
    /// <returns>A <see cref="SpaStatus"/>, or a negative errno.</returns>
    internal int Run(PipeWireNodeProvider node)
    {
        // Also without buffers: the graph is driving the node, which is what a caller wants to know.
        HasRun = true;
        uint count = Volatile.Read(ref _count);
        unsafe
        {
            var io = (spa_io_buffers*)_io[0];
            spa_buffer** buffers = _buffers;
            bool[] free = _free;
            bool consuming = direction == SpaDirection.Input;
            if (io is null || buffers is null || count == 0)
            {
                return consuming ? (int)SpaStatus.NeedData : (int)SpaStatus.Ok;
            }

            return consuming
                ? Consume(node, io, buffers, count)
                : Produce(node, io, buffers, free, count);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnSwapIo(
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
            var swap = (IoSwap*)userData;
            *swap->Slot = swap->Area;
            return 0;
        }
    }

    /// <summary>One cycle of a sink: read the buffer the graph handed over, then ask for the next.</summary>
    /// <remarks>
    /// Upstream's <c>export-sink.c</c> <c>impl_node_process</c>, step for step: nothing to read
    /// unless the status is <c>SPA_STATUS_HAVE_DATA</c> and the id is in the pool; otherwise, and
    /// after reading, the answer is <c>SPA_STATUS_NEED_DATA</c>, written to the io area as well as
    /// returned. The buffer goes back even if the handler throws: left at <c>HAVE_DATA</c>, the
    /// same buffer would be read a second time next cycle.
    /// </remarks>
    private unsafe int Consume(
        PipeWireNodeProvider node,
        spa_io_buffers* io,
        spa_buffer** buffers,
        uint bufferCount
    )
    {
        unsafe
        {
            if (io->status != (int)SpaStatus.HaveData)
            {
                return (int)SpaStatus.NeedData;
            }

            uint index = io->buffer_id;
            if (index >= bufferCount)
            {
                return (int)SpaStatus.NeedData;
            }

            try
            {
                HasProcessed = true;

                spa_buffer* buffer = buffers[index];
                if (buffer is null || buffer->n_datas == 0 || buffer->datas is null)
                {
                    return (int)SpaStatus.NeedData;
                }

                spa_data* d = &buffer->datas[0];
                if (d->data is null || d->chunk is null || node.ProcessCallback is not { } handler)
                {
                    return (int)SpaStatus.NeedData;
                }

                // Only what the producer wrote, bounded by the mapping: the offset is clamped to the
                // block and the size to what remains after it, as every upstream reader of a chunk
                // does. Clamping the size alone reads past the block whenever the offset is non-zero.
                uint offset = Math.Min(d->chunk->offset, d->maxsize);
                uint size = Math.Min(d->chunk->size, d->maxsize - offset);
                _ = handler(node, new Span<byte>((byte*)d->data + offset, checked((int)size)));

                return (int)SpaStatus.NeedData;
            }
            finally
            {
                io->status = (int)SpaStatus.NeedData;
            }
        }
    }

    /// <summary>One cycle of a source: recycle what the graph returned, fill a free buffer, hand it over.</summary>
    /// <remarks>
    /// <para>
    /// A buffer still published (<c>SPA_STATUS_HAVE_DATA</c>) is left where it is and the cycle
    /// produces nothing: the consumer has not taken it yet, so it is the next thing it must read.
    /// That is what spa's own sources do (<c>audiotestsrc</c>, <c>videotestsrc</c>) and what
    /// <c>pw_stream</c>'s output does (<c>stream.c</c> <c>impl_node_process_output</c>). Upstream's
    /// <c>export-source.c</c> example skips the check and recycles the unread buffer, so every cycle
    /// its consumer misses loses a whole quantum: pipewiresrc read that as a ramp jumping forward by
    /// whole buffers.
    /// </para>
    /// <para>
    /// Otherwise the buffer the graph finished with comes back in <c>buffer_id</c>, is recycled, and
    /// the field is cleared, because it is stale until the graph hands another one back; recycling
    /// it again on a cycle that runs first would hand out a buffer the consumer is still reading,
    /// which arrives as a stream intact per buffer but jumping between them. Then a free buffer is
    /// filled and published with <c>SPA_STATUS_HAVE_DATA</c>, or <c>-EPIPE</c> when every buffer is
    /// still out.
    /// </para>
    /// <para>
    /// Where this goes beyond the example is the handler, which may write nothing or throw. A
    /// buffer is marked taken only once it is published, so neither loses it from the pool; taking
    /// it first leaked one per empty cycle until every buffer looked busy and the node answered
    /// <c>-EPIPE</c> for good.
    /// </para>
    /// </remarks>
    private unsafe int Produce(
        PipeWireNodeProvider node,
        spa_io_buffers* io,
        spa_buffer** buffers,
        bool[] free,
        uint bufferCount
    )
    {
        unsafe
        {
            if (io->status == (int)SpaStatus.HaveData)
            {
                return (int)SpaStatus.HaveData;
            }

            if (io->buffer_id < bufferCount)
            {
                free[io->buffer_id] = true;
                io->buffer_id = NativeConstants.SPA_ID_INVALID;
            }

            if (NextFree(free.AsSpan(0, (int)bufferCount)) is not { } index)
            {
                return -NativeLibc.EPIPE;
            }

            spa_buffer* buffer = buffers[index];
            if (buffer is null || buffer->n_datas == 0 || buffer->datas is null)
            {
                return (int)SpaStatus.Ok;
            }

            spa_data* d = &buffer->datas[0];
            if (d->data is null || d->chunk is null || node.ProcessCallback is not { } handler)
            {
                return (int)SpaStatus.Ok;
            }

            PipeWireExportedFormat format = node.CurrentFormat;

            int written = handler(
                node,
                new Span<byte>(d->data, CycleSize(d->maxsize, format.BytesPerFrame))
            );
            if (written <= 0)
            {
                return (int)SpaStatus.Ok;
            }

            free[index] = false;
            _next = (index + 1) % bufferCount;

            // Stride is the frame size, what spa/buffer/buffer.h means by "stride of valid data" for
            // interleaved audio and what upstream's pw_stream producers (audio-src.c) write.
            d->chunk->offset = 0;
            d->chunk->size = Math.Min((uint)written, d->maxsize);
            d->chunk->stride = format.BytesPerFrame;

            io->buffer_id = index;
            io->status = (int)SpaStatus.HaveData;
        }

        HasProcessed = true;
        return (int)SpaStatus.HaveData;
    }

    // The buffers go round, so one the peer has just returned rests the longest.
    private uint? NextFree(ReadOnlySpan<bool> free)
    {
        int start = (int)(_next % (uint)free.Length);
        int after = free[start..].IndexOf(value: true);
        if (after >= 0)
        {
            return (uint)(start + after);
        }

        int before = free[..start].IndexOf(value: true);
        return before >= 0 ? (uint)before : null;
    }

    // What one cycle plays, which is less than the buffer holds: the graph counts it in frames. Without a position yet it
    // is all of the buffer.
    private int CycleSize(uint capacity, int bytesPerFrame)
    {
        unsafe
        {
            spa_io_position* position = _position;
            ulong wanted = position is null ? 0 : position->clock.duration * (ulong)bytesPerFrame;
            return checked((int)(wanted > 0 ? Math.Min(wanted, capacity) : capacity));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoSwap
    {
        /// <safety>Set for one call that is made at once.</safety>
        public unsafe nint* Slot;
        public nint Area;
    }
}
