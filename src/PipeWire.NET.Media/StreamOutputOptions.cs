namespace PipeWire.NET.Media;

/// <summary>How an output stream joins the graph.</summary>
public sealed record StreamOutputOptions
{
    /// <summary>Gets the defaults: linked by the session manager, not driving the graph.</summary>
    public static StreamOutputOptions Default { get; } = new();

    /// <summary>Gets or initializes a value indicating whether the session manager links the stream; false leaves the links to the caller.</summary>
    public bool AutoConnect { get; init; } = true;

    /// <summary>
    /// Gets or initializes a value indicating whether the stream drives the graph's cycles instead of following them, when the daemon picks it for that
    /// (<see cref="PipeWireStream.IsDriving"/>).
    /// </summary>
    public bool Driver { get; init; }

    internal PipeWireStreamFlags Flags =>
        (AutoConnect ? PipeWireStreamFlags.Autoconnect : PipeWireStreamFlags.None)
        | (Driver ? PipeWireStreamFlags.Driver : PipeWireStreamFlags.None);
}
