using System.Collections.Immutable;

namespace PipeWire.NET.Media;

/// <summary>How a video capture stream connects and what it asks for.</summary>
public sealed record VideoCaptureOptions
{
    /// <summary>Gets the defaults: any format, 1920x1080 at 30 fps preferred, linked by the session manager.</summary>
    public static VideoCaptureOptions Default { get; } = new();

    /// <summary>Gets or initializes the pixel formats asked for, most preferred first; empty for every supported one.</summary>
    public ImmutableArray<PixelFormat> PreferredFormats { get; init; } = [];

    /// <summary>Gets or initializes the DRM modifiers accepted for DMA-BUF frames; empty for memory frames only.</summary>
    public ImmutableArray<ulong> Modifiers { get; init; } = [];

    /// <summary>
    /// Gets or initializes the DMA-BUF offers of each device (device id negotiation, PipeWire 1.2); empty to offer
    /// <see cref="Modifiers"/> without a device.
    /// </summary>
    public ImmutableArray<DmaBufDeviceOffer> DeviceOffers { get; init; } = [];

    /// <summary>Gets or initializes the preferred width.</summary>
    public int PreferredWidth { get; init; } = 1920;

    /// <summary>Gets or initializes the preferred height.</summary>
    public int PreferredHeight { get; init; } = 1080;

    /// <summary>Gets or initializes the preferred frame rate.</summary>
    public VideoFrameRate PreferredFrameRate { get; init; } = 30;

    /// <summary>Gets or initializes a value indicating whether DMA-BUF frames carry explicit sync timelines.</summary>
    public bool RequestExplicitSync { get; init; }

    /// <summary>Gets or initializes a value indicating whether the stream ends when its source disappears, instead of going on with another one.</summary>
    public bool EndsWithTarget { get; init; }

    /// <summary>
    /// Gets or initializes a value indicating whether the stream drives the graph's cycles instead of following them, when the daemon picks it for that. Media then
    /// comes when it is asked for (<see cref="PipeWireStream.TriggerCycle"/>, <see cref="PipeWireStream.DriveInterval"/>).
    /// </summary>
    public bool Driver { get; init; }

    /// <summary>Gets or initializes a value indicating whether the session manager links the stream; false leaves the links to the caller.</summary>
    public bool AutoConnect { get; init; } = true;

    internal PipeWireStreamFlags Flags =>
        (AutoConnect ? PipeWireStreamFlags.Autoconnect : PipeWireStreamFlags.None)
        | (EndsWithTarget ? PipeWireStreamFlags.DontReconnect : PipeWireStreamFlags.None)
        | (Driver ? PipeWireStreamFlags.Driver : PipeWireStreamFlags.None);
}
