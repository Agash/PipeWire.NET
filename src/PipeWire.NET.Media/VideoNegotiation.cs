using System.Collections.Immutable;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Media;

/// <summary>How a video stream and its peer agree on a format: the offer, the peer's devices, the modifier and the result.</summary>
/// <param name="logger">Where the steps are written.</param>
/// <param name="offer">What the stream offers first.</param>
[SupportedOSPlatform("linux")]
internal sealed partial class VideoNegotiation(ILogger logger, VideoOffer offer)
{
    private readonly ILogger _logger = logger;
    private readonly Published<VideoFormatInfo> _format = new(None);
    private PeerCapabilities _peer;
    private bool _announced;
    private bool _fixated;

    /// <summary>Gets what the stream offers.</summary>
    internal VideoOffer Offer { get; private set; } = offer;

    /// <summary>Gets what was agreed on; an unknown format while nothing is.</summary>
    internal VideoFormatInfo Format => _format.Value;

    /// <summary>Gets a value indicating whether a format with a size is agreed on.</summary>
    internal bool IsSettled =>
        Format is { Format: not PixelFormat.Unknown, Width: > 0, Height: > 0 };

    /// <summary>Gets the device that was agreed on, or null when none was negotiated.</summary>
    internal DrmDevice? Device =>
        DeviceIdNegotiation.Resolve(Format.DeviceId, Offer.Devices.AsSpan());

    private static VideoFormatInfo None => new(PixelFormat.Unknown, 0, 0, VideoColorInfo.Unknown);

    /// <summary>
    /// Announces the offer once the first peer says what it can do, and starts the stream, which was connected inactive.
    /// </summary>
    /// <remarks>
    /// Only once: a peer reports each time something links, and announcing again would negotiate again under a running
    /// stream.
    /// </remarks>
    /// <param name="core">The stream.</param>
    /// <param name="param">The peer's capabilities, null when they cannot be read.</param>
    internal void Announce(PipeWireStreamCore core, SpaObject? param)
    {
        if (_announced)
        {
            return;
        }

        _announced = true;
        _peer = DeviceIdNegotiation.Parse(param);
        ImmutableArray<SpaObject> formats = Offer.ToParameters(_peer);
        int result = core.UpdateParameters(formats);
        int deviceFormats = formats.Count(static format =>
            format.Find(SpaFormat.VideoDeviceId) is not null
        );
        LogAnnounced(
            _peer.NegotiatesDeviceIds,
            _peer.AvailableDevices.IsDefault ? 0 : _peer.AvailableDevices.Length,
            deviceFormats,
            Offer.Devices.Length
        );
        if (result < 0)
        {
            LogAnnounceRefused(result);
        }

        core.Activate();
    }

    /// <summary>Offers something else while the stream runs.</summary>
    /// <param name="core">The stream.</param>
    /// <param name="offer">The offer.</param>
    /// <returns>Whether the offer went out.</returns>
    internal bool Change(PipeWireStreamCore core, VideoOffer offer)
    {
        using StreamAccess access = core.Enter();
        if (!access.IsOpen)
        {
            return false;
        }

        VideoOffer before = Offer;
        Offer = offer;
        _fixated = false;
        if (core.UpdateParameters(offer.ToParameters(_peer)) >= 0)
        {
            return true;
        }

        Offer = before;
        return false;
    }

    /// <summary>Takes the format the daemon reports.</summary>
    /// <param name="param">The format, or null when it was withdrawn.</param>
    internal void Take(SpaObject? param)
    {
        if (param is null)
        {
            _format.Value = None;
            _fixated = false;
            LogWithdrawn();
            return;
        }

        VideoFormatInfo format = VideoFormatPod.Read(param, Format);
        _format.Value = format;
        LogNegotiated(
            format.Format,
            format.Width,
            format.Height,
            format.Modifier,
            format.ModifierNeedsFixation
        );
    }

    /// <summary>
    /// Settles on a modifier when the peer left a choice of them. Whichever it returned can be used: only modifiers this
    /// side can use were offered.
    /// </summary>
    /// <param name="core">The stream.</param>
    /// <returns>Whether the final format is still to come.</returns>
    internal bool Fixate(PipeWireStreamCore core)
    {
        if (_fixated || Offer.SharedFormats.IsEmpty || !Format.ModifierNeedsFixation)
        {
            return false;
        }

        int result = core.UpdateParameters([Offer.ToFixation(Format)]);

        // Tried again with the next format when it was refused: without it no buffers would ever come.
        _fixated = result >= 0;
        if (!_fixated)
        {
            LogFixationRefused(result);
        }

        return _fixated;
    }

    [LoggerMessage(
        EventId = 2400,
        Level = LogLevel.Debug,
        Message = "negotiated format {Format} {Width}x{Height} modifier=0x{Modifier:x} needsFixation={NeedsFixation}"
    )]
    private partial void LogNegotiated(
        PixelFormat format,
        int width,
        int height,
        ulong modifier,
        bool needsFixation
    );

    [LoggerMessage(
        EventId = 2401,
        Level = LogLevel.Debug,
        Message = "the daemon withdrew the format; the stream waits for another"
    )]
    private partial void LogWithdrawn();

    [LoggerMessage(
        EventId = 2402,
        Level = LogLevel.Debug,
        Message = "peer: negotiates devices={Negotiates}, names {PeerDevices}; announcing {DeviceFormats} formats for {Devices} devices"
    )]
    private partial void LogAnnounced(
        bool negotiates,
        int peerDevices,
        int deviceFormats,
        int devices
    );

    [LoggerMessage(
        EventId = 2403,
        Level = LogLevel.Warning,
        Message = "the daemon refused the announced formats ({Result}); the stream starts anyway and will not negotiate"
    )]
    private partial void LogAnnounceRefused(int result);

    [LoggerMessage(
        EventId = 2404,
        Level = LogLevel.Warning,
        Message = "the daemon refused the chosen modifier ({Result}); it is tried again with the next format"
    )]
    private partial void LogFixationRefused(int result);
}
