#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>
/// A buffer kept from the producer past its cycle. The cycle and every holder count; the last to let go signals the
/// release point and hands the buffer back.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class BufferHold
{
    // SAFETY: the stream gives the buffer back only once, and keeps it until then.
    private readonly StreamBuffers _buffers;
    private readonly unsafe pw_buffer* _buffer;
    private readonly SyncRelease _release;

    // The cycle itself is the first holder.
    private int _holders = 1;

    /// <param name="buffers">Where the buffer goes back to.</param>
    /// <param name="buffer">The buffer.</param>
    /// <param name="memory">Its memory.</param>
    /// <param name="release">What its producer waits for.</param>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal unsafe BufferHold(
        StreamBuffers buffers,
        pw_buffer* buffer,
        BufferMemory memory,
        SyncRelease release
    )
    {
        _buffers = buffers;
        Memory = memory;
        memory.Add();
        _release = release.Through(memory);
        unsafe
        {
            _buffer = buffer;
        }
    }

    /// <summary>Gets the memory of the buffer, which can be read while there is a holder.</summary>
    internal BufferMemory Memory { get; }

    /// <summary>One more holder, unless the last has let go already.</summary>
    /// <returns>Whether there is one more.</returns>
    internal bool TryAdd()
    {
        for (int holders = Volatile.Read(ref _holders); holders > 0; )
        {
            int seen = Interlocked.CompareExchange(ref _holders, holders + 1, holders);
            if (seen == holders)
            {
                return true;
            }

            holders = seen;
        }

        return false;
    }

    /// <summary>A holder lets go, from any thread.</summary>
    internal void Release()
    {
        if (Interlocked.Decrement(ref _holders) != 0)
        {
            return;
        }

        unsafe
        {
            _buffers.Return(_buffer, _release);
        }

        Memory.Release();
    }
}
