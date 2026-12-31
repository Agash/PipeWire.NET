using System.Runtime.InteropServices;

namespace PipeWire.NET.Graph;

/// <summary>Writes the events of a cycle into the buffer of a <see cref="PipeWireEventPort"/>.</summary>
/// <remarks>The graph gets the events when the writer is disposed, none when it is not.</remarks>
public ref struct PipeWireEventWriter : IDisposable
{
    // SAFETY: the numbers are copied as bytes, into a span that is checked to have room.
    // The header of the sequence with its unit, which is samples, and the header of an event with that of its value.
    private const int SequenceHeader = 4 * sizeof(uint);
    private const int EventHeader = 4 * sizeof(uint);

    private readonly Span<byte> _buffer;
    private readonly ref spa_chunk _chunk;
    private int _length;
    private uint _last;

    internal PipeWireEventWriter(Span<byte> buffer, ref spa_chunk chunk)
    {
        // The buffer still says what the cycle before had in it.
        chunk = default;
        if (buffer.Length < SequenceHeader)
        {
            return;
        }

        _buffer = buffer;
        _chunk = ref chunk;
        _length = SequenceHeader;
    }

    /// <summary>Adds a MIDI, UMP or OSC message.</summary>
    /// <param name="offset">The sample of the cycle it happens at, not before that of the event added last.</param>
    /// <param name="type">What the message is.</param>
    /// <param name="data">The message.</param>
    /// <returns>False when it does not fit any more, or the port has no buffer in this cycle.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="offset"/> is before the last event's.</exception>
    public bool TryAdd(uint offset, SpaControlType type, scoped ReadOnlySpan<byte> data)
    {
        if (!TryReserve(offset, type, SpaType.Bytes, data.Length, out Span<byte> body))
        {
            return false;
        }

        data.CopyTo(body);
        return true;
    }

    /// <summary>Adds an event with a value, such as a <see cref="SpaObject"/> of properties to set.</summary>
    /// <param name="offset">The sample of the cycle it happens at, not before that of the event added last.</param>
    /// <param name="type">What the value means.</param>
    /// <param name="value">The value.</param>
    /// <returns>False when it does not fit any more, or the port has no buffer in this cycle.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="offset"/> is before the last event's.</exception>
    public bool TryAdd(uint offset, SpaControlType type, SpaValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        int size = SpaPod.GetByteCount(value) - (2 * sizeof(uint));
        int start = _length + (2 * sizeof(uint));
        return TryReserve(offset, type, value.Type, size, out _)
            && SpaPod.TryWrite(value, _buffer[start.._length], out _);
    }

    /// <summary>Hands the events to the graph.</summary>
    public void Dispose()
    {
        if (_buffer.IsEmpty)
        {
            return;
        }

        Span<uint> header = stackalloc uint[]
        {
            (uint)(_length - (2 * sizeof(uint))),
            (uint)SpaType.Sequence,
            0,
            0,
        };
        unsafe
        {
            MemoryMarshal.AsBytes(header).CopyTo(_buffer);
        }

        _chunk.size = (uint)_length;
        _chunk.stride = 1;
        this = default;
    }

    private bool TryReserve(
        uint offset,
        SpaControlType type,
        SpaType valueType,
        int size,
        out Span<byte> body
    )
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(offset, _last);
        int padded = (size + 7) & ~7;
        if (_buffer.IsEmpty || padded > _buffer.Length - _length - EventHeader)
        {
            body = default;
            return false;
        }

        Span<uint> header = stackalloc uint[] { offset, (uint)type, (uint)size, (uint)valueType };
        unsafe
        {
            MemoryMarshal.AsBytes(header).CopyTo(_buffer[_length..]);
        }

        body = _buffer.Slice(_length + EventHeader, size);
        _buffer.Slice(_length + EventHeader + size, padded - size).Clear();
        _length += EventHeader + padded;
        _last = offset;
        return true;
    }
}
