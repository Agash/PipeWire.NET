namespace PipeWire.NET.Graph;

/// <summary>An event of a <see cref="PipeWireEventPort"/>, valid until the handler returns.</summary>
public readonly ref struct PipeWireEvent
{
    private readonly ReadOnlySpan<byte> _pod;

    internal PipeWireEvent(uint offset, SpaControlType type, ReadOnlySpan<byte> pod)
    {
        Offset = offset;
        Type = type;
        _pod = pod;
    }

    /// <summary>Gets the sample of the cycle it happens at.</summary>
    public uint Offset { get; }

    /// <summary>Gets what kind of event it is.</summary>
    public SpaControlType Type { get; }

    /// <summary>Gets the message of a MIDI, UMP or OSC event, empty for another one.</summary>
    public ReadOnlySpan<byte> Data =>
        SpaPodParser.TryReadBytes(_pod, out ReadOnlySpan<byte> data) ? data : [];

    /// <summary>
    /// Reads the value of an event, such as the properties a <see cref="SpaControlType.Properties"/> event sets. This
    /// allocates.
    /// </summary>
    /// <returns>The value, null when it is malformed.</returns>
    public SpaValue? ToValue() => SpaPod.TryParse(_pod, out SpaValue? value) ? value : null;
}
