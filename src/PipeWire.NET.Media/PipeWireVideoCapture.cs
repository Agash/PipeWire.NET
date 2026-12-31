#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Media;

/// <summary>Takes video from the graph: a camera, a screencast, or what an output shows.</summary>
/// <remarks>
/// When its source disappears, the daemon links the stream to another one and the frames go on from there. Set
/// <see cref="VideoCaptureOptions.EndsWithTarget"/> to end the stream instead.
/// </remarks>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1003",
    Justification = "The event hands over one value, and EventHandler<T> takes any type: a class around it would only be unwrapped again."
)]
public sealed partial class PipeWireVideoCapture : PipeWireStream
{
    // SAFETY: the buffer is the stream's for the length of the cycle, and has as many blocks as it says.
    // How many changed regions a frame can name.
    private const int DamageRegions = 8;

    // The most planes a DMA-BUF has here: three for the format and some that a modifier adds.
    private const int MaxPlanes = 8;

    // How long a frame gets to be written before it is dropped.
    private static readonly TimeSpan _acquireTimeout = TimeSpan.FromSeconds(1);

    private readonly ILogger _logger;
    private readonly LatestFrame _latest;
    private VideoNegotiation _negotiation;
    private bool _explicitSync;
    private bool _incompleteLogged;
    private ulong _sequence;

    /// <summary>Initializes a new instance of the <see cref="PipeWireVideoCapture"/> class. A capture, not connected yet.</summary>
    /// <param name="context">A started context.</param>
    /// <param name="name">The name of its node.</param>
    public PipeWireVideoCapture(PipeWireContext context, string name = "PipeWire.NET.VideoCapture")
        : base(context, name)
    {
        _logger = Logger;
        _latest = new LatestFrame(Logger);
        _negotiation = new VideoNegotiation(Logger, OfferOf(VideoCaptureOptions.Default));
    }

    /// <summary>
    /// Raised on the loop thread with each frame, which is valid until the handler returns or as long as it is held
    /// (<see cref="VideoFrame.Hold"/>).
    /// </summary>
    public event EventHandler<VideoFrame>? FrameReady;

    /// <summary>
    /// Gets or initializes a value indicating whether the application's GPU waits until a frame is written. Frames then arrive earlier and carry the point to wait
    /// for (<see cref="VideoSyncTimeline.AcquireFd"/>). Otherwise the capture waits, under explicit sync.
    /// </summary>
    public bool WaitAcquireOnGpu { get; init; }

    /// <summary>
    /// Gets or initializes a value indicating whether the newest frame is kept for <see cref="TryGetLatestFrame"/>, for a consumer with a clock of its own. It takes
    /// one buffer of the source.
    /// </summary>
    public bool KeepLatestFrame { get; init; }

    /// <summary>Gets the DRM format modifier of the frames, or <see cref="DrmFormatModifier.Invalid"/> for memory.</summary>
    public ulong NegotiatedModifier => _negotiation.Format.Modifier;

    /// <summary>
    /// Gets the device the frames are on, or null when none was negotiated: no devices were offered, or the source does not
    /// negotiate them. Import on the device you would use without negotiation then.
    /// </summary>
    public DrmDevice? NegotiatedDevice => _negotiation.Device;

    /// <summary>Gets the format that was agreed on, or null while there is none.</summary>
    public VideoFormat? NegotiatedFormat => VideoFormat.From(_negotiation.Format);

    internal override bool WantsNewestOnly => true;

    /// <summary>Connects to a source.</summary>
    /// <param name="target">The source; what the session manager picks by default.</param>
    /// <param name="options">How to connect, <see cref="VideoCaptureOptions.Default"/> when null.</param>
    /// <param name="cancellationToken">Gives up before the request is sent.</param>
    /// <exception cref="ArgumentException">
    /// Modifiers are offered without a pixel format, both alone and for devices, or for none of the formats.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">The size or the frame rate is not positive.</exception>
    /// <exception cref="InvalidOperationException">The stream is connected already.</exception>
    /// <exception cref="PipeWireException">The request was refused.</exception>
    public void Connect(
        PipeWireTarget target = default,
        VideoCaptureOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        RequireUnconnected();
        options ??= VideoCaptureOptions.Default;
        Validate(options);
        VideoOffer offer = OfferOf(options);
        _negotiation = new VideoNegotiation(Logger, offer);
        _explicitSync = options.RequestExplicitSync && !offer.SharedFormats.IsEmpty;

        // As upstream's video-play-fixate: a format without devices, and the rest once the source has said which ones it can
        // work with. The stream starts then too.
        ImmutableArray<SpaObject> parameters = offer.Devices.IsEmpty
            ? offer.ToParameters(default)
            : [offer.MemoryParameter, DeviceIdNegotiation.Capability([])];
        Connect(
            SpaDirection.Input,
            StreamMediaType.Video,
            target,
            PipeWireStreamFlags.MapBuffers
                | options.Flags
                | (offer.Devices.IsEmpty ? PipeWireStreamFlags.None : PipeWireStreamFlags.Inactive),
            parameters,
            cancellationToken
        );
    }

    /// <summary>
    /// Asks the source for another size, frame rate or pixel format while the stream runs, as when a connection cannot carry
    /// the current one.
    /// </summary>
    /// <param name="formats">The pixel formats, most preferred first; empty for every supported one.</param>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <param name="frameRate">The frames per second, 30 when null.</param>
    /// <returns>Whether the request went out. The source can still refuse it.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The size or the frame rate is not positive.</exception>
    /// <exception cref="InvalidOperationException">The stream is not connected.</exception>
    public bool RequestFormat(
        ReadOnlySpan<PixelFormat> formats,
        int width,
        int height,
        VideoFrameRate? frameRate = null
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        VideoFrameRate rate = frameRate ?? VideoCaptureOptions.Default.PreferredFrameRate;
        VideoFrameRate.Require(rate, nameof(frameRate));
        return _negotiation.Change(
            Core,
            _negotiation.Offer.For([.. formats], width, height, rate, isFixedSize: false)
        );
    }

    /// <summary>Takes the newest frame, on any thread. Needs <see cref="KeepLatestFrame"/>.</summary>
    /// <param name="frame">The frame; dispose it when it has been read, its source waits for that.</param>
    /// <returns>Whether there was one that had not been taken yet.</returns>
    public bool TryGetLatestFrame([NotNullWhen(true)] out OwnedVideoFrame? frame)
    {
        frame = _latest.Take();
        return frame is not null;
    }

    // Counted all the same, so that a gap in the numbers shows what was missed.
    internal override void OnBufferSkipped() => _sequence++;

    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal override unsafe void OnBuffer(spa_data* data, pw_buffer* buffer, in StreamClock clock)
    {
        unsafe
        {
            if (!_negotiation.IsSettled || data->chunk is null || data->chunk->size == 0)
            {
                return;
            }

            VideoFormatInfo format = _negotiation.Format;
            spa_buffer* content = buffer->buffer;
            var host = HostPlanes.Read(content, format);
            if (host.IsIncomplete)
            {
                ReportIncomplete(content, format.Format);
            }

            PipeWireBufferType type = BufferRequirements.ToBufferType((SpaDataType)data->type);
            bool hasDescriptors =
                type is PipeWireBufferType.DmaBuf or PipeWireBufferType.SharedMemory;
            Span<VideoPlane> planes = stackalloc VideoPlane[MaxPlanes];
            planes = planes[..(hasDescriptors ? ReadPlanes(content, planes) : 0)];
            if (host.Pixels.IsEmpty && planes.IsEmpty)
            {
                return;
            }

            if (!TryAcquire(content, out VideoSyncTimeline? timeline, out SyncRelease release))
            {
                return;
            }

            Span<VideoRegion> damage = stackalloc VideoRegion[DamageRegions];
            damage = damage[..BufferMetadata.ReadDamage(content, damage)];
            _ = BufferMetadata.TryFindCursor(content, out VideoCursor cursor);
            var info = new VideoFrameInfo
            {
                Width = format.Width,
                Height = format.Height,
                Format = format.Format,
                SequenceNumber = ++_sequence,
                BufferType = type,
                Modifier =
                    type == PipeWireBufferType.DmaBuf ? format.Modifier : DrmFormatModifier.Invalid,
                Color = format.Color,
                Timing = BufferMetadata.TimingOf(buffer, clock),
                Crop = BufferMetadata.FindCrop(content),
                Transform = BufferMetadata.FindTransform(content),
                SyncTimeline = timeline,
            };
            var frame = new VideoFrame(info, host)
            {
                Buffers = CoreOrNull?.Buffers,
                Planes = planes,
                Damage = damage,
                Cursor = cursor,
            };

            // Signalled when the handler has returned, or by whoever keeps the frame.
            CoreOrNull?.Buffers.SetRelease(release);
            if (KeepLatestFrame)
            {
                _latest.Keep(frame);
            }

            FrameReady?.Invoke(this, frame);
        }
    }

    internal override void OnFormat(SpaObject? param) => _negotiation.Take(param);

    internal override void OnPeerCapability(SpaObject? param)
    {
        if (!_negotiation.Offer.Devices.IsEmpty && CoreOrNull is { } core)
        {
            _negotiation.Announce(core, param);
        }
    }

    internal override void OnFormatSet()
    {
        if (CoreOrNull is not { } core || _negotiation.Fixate(core) || !_negotiation.IsSettled)
        {
            return;
        }

        // A block for each plane, or one for all of them: GStreamer splits them, this library's output does not. The source
        // lays its planes out, so the size is open. Two blocks more carry the timelines.
        VideoFormatInfo format = _negotiation.Format;
        SpaObject buffers = BufferRequirements.Video(
            ImageLayout.VideoBlockSize(format.Format, format.Width, format.Height),
            ImageLayout.VideoStride(format.Format, format.Width),
            BufferRequirements.VideoCaptureDataTypeMask,
            ImageLayout.VideoPlaneCount(format.Format),
            isSizeOpen: true,
            syncDataBlocks: _explicitSync ? BufferRequirements.SyncTimelineDataBlocks : 0,
            minBlocks: 1
        );

        // A source gives only what is asked for: without these every frame counts as changed all over, and the pointer is
        // painted into it.
        ImmutableArray<SpaObject> parameters =
        [
            buffers,
            SpaBufferParameters.Header,
            BufferMetadata.Crop,
            BufferMetadata.Damage(DamageRegions),
            BufferMetadata.Transform,
            BufferMetadata.Cursor,
        ];
        if (_explicitSync)
        {
            parameters = parameters.Add(BufferMetadata.SyncTimeline);
        }

        _ = core.UpdateParameters(parameters);
    }

    private protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        _latest.Take()?.Dispose();
    }

    private static void Validate(VideoCaptureOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.PreferredWidth, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.PreferredHeight, nameof(options));
        VideoFrameRate.Require(options.PreferredFrameRate, nameof(options));
        if (options.Modifiers.IsDefaultOrEmpty && options.DeviceOffers.IsDefaultOrEmpty)
        {
            return;
        }

        if (options.PreferredFormats.IsDefaultOrEmpty)
        {
            throw new ArgumentException(
                "Name a pixel format when offering modifiers: they belong to one.",
                nameof(options)
            );
        }

        if (options.DeviceOffers.IsDefaultOrEmpty)
        {
            return;
        }

        if (!options.Modifiers.IsDefaultOrEmpty)
        {
            throw new ArgumentException(
                "Offer modifiers alone or for devices, not both.",
                nameof(options)
            );
        }

        DeviceIdNegotiation.Validate(options.DeviceOffers.AsSpan(), nameof(options));
        if (SharedOn(options.DeviceOffers, options.PreferredFormats).IsEmpty)
        {
            throw new ArgumentException(
                "No device has modifiers for any of the pixel formats.",
                nameof(options)
            );
        }
    }

    private static VideoOffer OfferOf(VideoCaptureOptions options)
    {
        ImmutableArray<PixelFormat> formats = options.PreferredFormats.IsDefault
            ? []
            : options.PreferredFormats;
        ImmutableArray<ulong> modifiers = options.Modifiers.IsDefault ? [] : options.Modifiers;
        ImmutableArray<DmaBufDeviceOffer> devices = options.DeviceOffers.IsDefault
            ? []
            : options.DeviceOffers;
        return new VideoOffer
        {
            Width = options.PreferredWidth,
            Height = options.PreferredHeight,
            FrameRate = options.PreferredFrameRate,
            MemoryFormats = formats,
            SharedFormats = SharedFormatsOf(formats, modifiers, devices),
            Modifiers = modifiers,
            Devices = devices,
        };
    }

    private static ImmutableArray<PixelFormat> SharedFormatsOf(
        ImmutableArray<PixelFormat> formats,
        ImmutableArray<ulong> modifiers,
        ImmutableArray<DmaBufDeviceOffer> devices
    )
    {
        if (!devices.IsEmpty)
        {
            return SharedOn(devices, formats);
        }

        return modifiers.IsEmpty ? [] : [formats[0]];
    }

    private static ImmutableArray<PixelFormat> SharedOn(
        ImmutableArray<DmaBufDeviceOffer> devices,
        ImmutableArray<PixelFormat> formats
    ) =>
        [
            .. formats
                .Distinct()
                .Where(format => devices.Any(device => !device.ModifiersFor(format).IsEmpty)),
        ];

    // Each plane has a block with its descriptor. One without memory is left out: an importer would only fail on it later.
    private static unsafe int ReadPlanes(spa_buffer* buffer, Span<VideoPlane> planes)
    {
        int count = 0;
        unsafe
        {
            for (uint i = 0; i < buffer->n_datas && count < planes.Length; i++)
            {
                spa_data* data = &buffer->datas[i];
                if (
                    data->chunk is null
                    || data->fd is < 0 or > int.MaxValue
                    || data->type == (uint)SpaDataType.SyncObj
                )
                {
                    continue;
                }

                // The map offset is where the block starts in memory that several share, and 0 in a DMA-BUF.
                planes[count++] = new VideoPlane(
                    (int)data->fd,
                    data->mapoffset + data->chunk->offset,
                    data->chunk->stride,
                    data->maxsize
                );
            }
        }

        return count;
    }

    // Under explicit sync: waits until the frame is written, and promises to say when it has been read. The promise is made
    // by clearing UNSCHEDULED_RELEASE before the buffer goes back, and only when it can be kept.
    private unsafe bool TryAcquire(
        spa_buffer* buffer,
        out VideoSyncTimeline? timeline,
        out SyncRelease release
    )
    {
        release = default;
        timeline = null;
        unsafe
        {
            var sync = (spa_meta_sync_timeline*)
                BufferMetadata.FindMeta(
                    buffer,
                    SpaMetaType.SyncTimeline,
                    (uint)sizeof(spa_meta_sync_timeline)
                );
            if (sync is null)
            {
                return true;
            }

            bool synced = BufferRequirements.TryFindSyncDataFds(
                buffer,
                out int acquire,
                out int read
            );
            ulong acquirePoint = sync->acquire_point;
            timeline = new VideoSyncTimeline(
                acquirePoint,
                sync->release_point,
                WaitAcquireOnGpu && synced ? acquire : null
            );
            if (!synced)
            {
                return true;
            }

            if (!WaitAcquireOnGpu && acquirePoint != 0)
            {
                SyncWait wait = SyncTimeline.Wait(acquire, acquirePoint, _acquireTimeout);
                if (!wait.Reached)
                {
                    if (wait.Outcome == SyncWaitOutcome.TimedOut)
                    {
                        LogAcquireTimedOut(acquirePoint, _acquireTimeout.TotalMilliseconds);
                    }
                    else
                    {
                        LogAcquireFailed(acquirePoint, wait.Errno);
                    }

                    return false;
                }
            }

            release = SyncRelease.For(read, sync->release_point);
            if (release.IsPending)
            {
                sync->flags &= ~(uint)SpaMetaSyncTimelineFlags.UnscheduledRelease;
            }

            return true;
        }
    }

    private unsafe void ReportIncomplete(spa_buffer* buffer, PixelFormat format)
    {
        if (_incompleteLogged)
        {
            return;
        }

        _incompleteLogged = true;
        unsafe
        {
            LogIncomplete(format, buffer->n_datas);
        }
    }

    [LoggerMessage(
        EventId = 2103,
        Level = LogLevel.Warning,
        Message = "acquire point {Point} was not reached within {TimeoutMs}ms; the frame is dropped, since it may still be written"
    )]
    private partial void LogAcquireTimedOut(ulong point, double timeoutMs);

    [LoggerMessage(
        EventId = 2104,
        Level = LogLevel.Warning,
        Message = "waiting for acquire point {Point} failed with errno {Errno}; the frame is dropped"
    )]
    private partial void LogAcquireFailed(ulong point, int errno);

    [LoggerMessage(
        EventId = 2109,
        Level = LogLevel.Warning,
        Message = "{Format} frames in {Blocks} blocks have chroma that cannot be read; they come with the luma alone"
    )]
    private partial void LogIncomplete(PixelFormat format, uint blocks);
}
