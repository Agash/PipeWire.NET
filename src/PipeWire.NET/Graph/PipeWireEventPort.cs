using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>MIDI or control events of a <see cref="PipeWireFilter"/>, each at its sample of the cycle.</summary>
[SupportedOSPlatform("linux")]
public sealed class PipeWireEventPort : PipeWireFilterPort
{
    // SAFETY: the block is the port's for the length of the cycle, and the content is limited to its size.
    internal PipeWireEventPort(
        PipeWireFilter filter,
        SpaDirection direction,
        string name,
        PipeWireEventFormat format
    )
        : base(filter, direction, name) => Format = format;

    /// <summary>Gets what the events are.</summary>
    public PipeWireEventFormat Format { get; }

    /// <inheritdoc/>
    internal override string DspFormat =>
        Format switch
        {
            PipeWireEventFormat.Midi => "8 bit raw midi",
            PipeWireEventFormat.Ump => "32 bit raw UMP",
            _ => "8 bit raw control",
        };

    /// <summary>The events that arrived in a cycle.</summary>
    /// <param name="cycle">The cycle.</param>
    /// <returns>The events in the order of their time.</returns>
    /// <exception cref="ArgumentException">The cycle is another filter's.</exception>
    /// <exception cref="InvalidOperationException">The port is an output.</exception>
    public PipeWireEventReader ReadEvents(PipeWireFilterCycle cycle)
    {
        if (Direction != SpaDirection.Input)
        {
            throw new InvalidOperationException($"Port '{Name}' is an output.");
        }

        unsafe
        {
            spa_data* data = TakeBuffer(cycle);
            if (data is null)
            {
                return default;
            }

            // The other side writes these, so they are read once and kept inside the buffer.
            uint offset = Math.Min(data->chunk->offset, data->maxsize);
            uint size = Math.Min(data->chunk->size, data->maxsize - offset);
            return new PipeWireEventReader(
                new ReadOnlySpan<byte>((byte*)data->data + offset, checked((int)size))
            );
        }
    }

    /// <summary>Starts writing the events of a cycle.</summary>
    /// <param name="cycle">The cycle.</param>
    /// <returns>What takes the events. The graph gets them when it is disposed.</returns>
    /// <exception cref="ArgumentException">The cycle is another filter's.</exception>
    /// <exception cref="InvalidOperationException">The port is an input.</exception>
    public PipeWireEventWriter WriteEvents(PipeWireFilterCycle cycle)
    {
        if (Direction != SpaDirection.Output)
        {
            throw new InvalidOperationException($"Port '{Name}' is an input.");
        }

        unsafe
        {
            spa_data* data = TakeBuffer(cycle);
            return data is null
                ? default
                : new PipeWireEventWriter(
                    new Span<byte>(data->data, checked((int)data->maxsize)),
                    ref *data->chunk
                );
        }
    }
}
