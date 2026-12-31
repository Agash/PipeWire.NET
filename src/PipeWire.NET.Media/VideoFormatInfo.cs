namespace PipeWire.NET.Media;

/// <summary>The negotiated video format extracted from a Format pod.</summary>
/// <param name="Format">Negotiated pixel format.</param>
/// <param name="Width">Frame width in pixels.</param>
/// <param name="Height">Frame height in pixels.</param>
/// <param name="Color">Negotiated color metadata.</param>
/// <param name="Modifier">
/// The negotiated DRM format modifier, or <see cref="DrmFormatModifier.Invalid"/> when none was
/// negotiated (host-memory path). When <paramref name="ModifierNeedsFixation"/> is set this is the
/// producer's <em>preferred</em> (first-returned) modifier rather than a final value.
/// </param>
/// <param name="ModifierNeedsFixation">
/// True when the producer returned more than one modifier (it honoured <c>DONT_FIXATE</c>) and the
/// negotiation must be fixated by re-offering a single modifier.
/// </param>
/// <param name="DeviceId">
/// The DRM device (<c>dev_t</c>) the format was negotiated for, when both ends negotiated device
/// IDs; null otherwise, which is upstream's "device undefined".
/// </param>
// One modifier is enough: the consumer offers only modifiers it can import, so the producer's first is a safe one to
// settle on.
internal readonly record struct VideoFormatInfo(
    PixelFormat Format,
    int Width,
    int Height,
    VideoColorInfo Color,
    ulong Modifier = DrmFormatModifier.Invalid,
    bool ModifierNeedsFixation = false,
    ulong? DeviceId = null
)
{
    /// <summary>Gets or initializes the frame rate, or null when the producer did not say.</summary>
    internal VideoFrameRate? FrameRate { get; init; }

    /// <summary>Gets or initializes the most frames per second of a variable rate, or null when the producer did not say.</summary>
    internal VideoFrameRate? MaxFrameRate { get; init; }
}
