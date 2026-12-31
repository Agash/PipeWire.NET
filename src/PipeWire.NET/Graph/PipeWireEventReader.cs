using System.Runtime.InteropServices;

namespace PipeWire.NET.Graph;

/// <summary>The events of a cycle, for <see langword="foreach"/>.</summary>
public ref struct PipeWireEventReader
{
    // SAFETY: every number is read from a span that is checked to hold it.
    // The offset and the type of an event, then the header of its value.
    private const int EventHeader = 2 * sizeof(uint);
    private const int PodHeader = 2 * sizeof(uint);
    private const int SequenceBody = 2 * sizeof(uint);

    private ReadOnlySpan<byte> _rest;

    /// <param name="pod">A sequence (<c>struct spa_pod_sequence</c>); anything else has no events.</param>
    internal PipeWireEventReader(ReadOnlySpan<byte> pod)
    {
        unsafe
        {
            if (
                pod.Length < PodHeader + SequenceBody
                || MemoryMarshal.Read<uint>(pod[sizeof(uint)..]) != (uint)SpaType.Sequence
            )
            {
                return;
            }

            uint size = Math.Min(MemoryMarshal.Read<uint>(pod), (uint)(pod.Length - PodHeader));
            _rest = size < SequenceBody ? [] : pod.Slice(PodHeader, (int)size)[SequenceBody..];
        }
    }

    /// <summary>Gets the event <see cref="MoveNext"/> went to.</summary>
    public PipeWireEvent Current { get; private set; }

    /// <summary>Returns this reader.</summary>
    /// <returns>The reader.</returns>
    public readonly PipeWireEventReader GetEnumerator() => this;

    /// <summary>Goes to the next event.</summary>
    /// <returns>False when there is none.</returns>
    public bool MoveNext()
    {
        if (_rest.Length < EventHeader + PodHeader)
        {
            return false;
        }

        unsafe
        {
            uint size = MemoryMarshal.Read<uint>(_rest[EventHeader..]);
            if (size > _rest.Length - EventHeader - PodHeader)
            {
                _rest = [];
                return false;
            }

            Current = new PipeWireEvent(
                MemoryMarshal.Read<uint>(_rest),
                (SpaControlType)MemoryMarshal.Read<uint>(_rest[sizeof(uint)..]),
                _rest.Slice(EventHeader, PodHeader + (int)size)
            );

            // Values are padded to eight bytes, the last one perhaps not.
            long next = EventHeader + PodHeader + (((long)size + 7) & ~7L);
            _rest = next >= _rest.Length ? [] : _rest[(int)next..];
            return true;
        }
    }
}
