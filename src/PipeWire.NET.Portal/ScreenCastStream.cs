using System.Drawing;

namespace PipeWire.NET.Portal;

/// <summary>One stream the user agreed to share.</summary>
/// <param name="NodeId">The PipeWire node to connect a stream to.</param>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Naming",
    "CA1711",
    Justification = "A stream is what PipeWire calls a connection that carries media."
)]
public readonly record struct ScreenCastStream(uint NodeId)
{
    /// <summary>Gets or initializes an identifier that stays the same across restored sessions; null before version 4.</summary>
    public string? Id { get; init; }

    /// <summary>Gets or initializes where the source is in the compositor's coordinate space; null when not known.</summary>
    public Point? Position { get; init; }

    /// <summary>Gets or initializes the source's size in compositor coordinates; null when not known.</summary>
    public Size? Size { get; init; }

    /// <summary>Gets or initializes the kind of source.</summary>
    public ScreenCastSources Source { get; init; }

    /// <summary>
    /// Gets or initializes the identifier that ties the stream to input regions of a remote desktop session; null when the
    /// portal gives none.
    /// </summary>
    public string? MappingId { get; init; }

    /// <summary>
    /// Gets or initializes the node's PipeWire object serial, which unlike the node id is never reused; null before version 6.
    /// </summary>
    public ulong? Serial { get; init; }
}
