#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Collections.Immutable;
using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>Gives video to the graph: a virtual camera, or the picture of an application.</summary>
/// <remarks>
/// <para>
/// Frames are written into memory, or rendered into DMA-BUFs of the application, which the consumer reads on its GPU
/// without a copy (<see cref="ConnectDmaBuf"/>).
/// </para>
/// <para>
/// The graph asks for a frame in each of its cycles, through <see cref="FillFrame"/> or <see cref="FillDmaBuf"/>. With
/// <see cref="PushFrames"/> the application publishes frames when it has them, on its own thread
/// (<see cref="TryBeginFrame"/>).
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
public sealed class PipeWireVideoOutput : PipeWireOutputStream
{
    // SAFETY: the buffer is the stream's until it is queued or removed, and removing waits for whoever writes to it.
    private static readonly VideoFrameRate _defaultFrameRate = 30;
    private readonly VideoOffer _offer;
    private readonly PushedFrames _pushed;
    private volatile int _transform;
    private VideoNegotiation _negotiation;

    /// <summary>Initializes a new instance of the <see cref="PipeWireVideoOutput"/> class. An output, not connected yet.</summary>
    /// <param name="context">A started context.</param>
    /// <param name="name">The name of its node, which lists of cameras show.</param>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <param name="formats">
    /// The pixel formats it can give, most preferred first; BGRA when default. The consumer picks one of them
    /// (<see cref="NegotiatedFormat"/>).
    /// </param>
    /// <param name="frameRate">The frames per second, 30 when null.</param>
    /// <param name="color">The colour of the frames, so that consumers convert them correctly.</param>
    /// <exception cref="ArgumentException">There is no format, an unknown one, or one twice.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The size or the frame rate is not positive.</exception>
    public PipeWireVideoOutput(
        PipeWireContext context,
        string name,
        int width,
        int height,
        ImmutableArray<PixelFormat> formats = default,
        VideoFrameRate? frameRate = null,
        VideoColorInfo color = default
    )
        : base(context, name)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        VideoFrameRate rate = frameRate ?? _defaultFrameRate;
        VideoFrameRate.Require(rate, nameof(frameRate));
        Formats = formats.IsDefault ? [PixelFormat.Bgra] : formats;
        RequireFormats(Formats, nameof(formats));
        _offer = new VideoOffer
        {
            Width = width,
            Height = height,
            FrameRate = rate,
            IsFixedSize = true,
            Color = color,
        };
        _negotiation = new VideoNegotiation(Logger, _offer);
        Buffers = new OutputBufferPool(Logger);
        _pushed = new PushedFrames(this, Logger);
    }

    /// <summary>
    /// Gets a value indicating whether explicit sync works on this machine without timelines of the application's own: it has a render node to
    /// create them on.
    /// </summary>
    public static bool ExplicitSyncAvailable => DrmSyncobj.IsAvailable;

    /// <summary>Gets or sets what writes the next frame into memory. Called on the loop thread, once for each cycle.</summary>
    public FillVideoCallback? FillFrame { get; set; }

    /// <summary>
    /// Gets or sets what renders the next frame into the DMA-BUF with the given index and says whether there is one. Called on the loop
    /// thread, once for each cycle.
    /// </summary>
    /// <remarks>
    /// Without explicit sync the kernel orders the access, so the GPU may still be working when this returns. With explicit
    /// sync and timelines of the library the frame has to be finished. With timelines of the application it does not: call
    /// <see cref="StampSyncPoints"/> in here with the point the GPU will signal.
    /// </remarks>
    public Func<int, bool>? FillDmaBuf { get; set; }

    /// <summary>Gets the pixel formats it can give, most preferred first.</summary>
    public ImmutableArray<PixelFormat> Formats { get; }

    /// <summary>
    /// Gets or initializes the order in which a DMA-BUF stream offers its formats in memory (<see cref="HostMemoryFallback"/>); that of
    /// <see cref="Formats"/> by default.
    /// </summary>
    /// <remarks>
    /// Shared buffers go first in the format frames are rendered in, which costs nothing. In memory they have to be read
    /// back anyway, and most consumers read packed RGB best.
    /// </remarks>
    /// <exception cref="ArgumentException">A format is not one of <see cref="Formats"/>.</exception>
    public ImmutableArray<PixelFormat> HostMemoryFormats
    {
        get => field.IsDefault ? Formats : field;
        init
        {
            foreach (PixelFormat format in value.IsDefault ? [] : value)
            {
                if (!Formats.Contains(format))
                {
                    throw new ArgumentException(
                        $"{format} is not one of the formats of this output.",
                        nameof(value)
                    );
                }
            }

            field = value;
        }
    }

    /// <summary>
    /// Gets or initializes a value indicating whether a DMA-BUF stream offers memory too, for a consumer that cannot take a shared buffer. Frames then go through
    /// <see cref="FillFrame"/>.
    /// </summary>
    public bool HostMemoryFallback { get; init; }

    /// <summary>
    /// Gets or initializes a value indicating whether the application publishes frames itself with <see cref="TryBeginFrame"/>, on its own thread. The callbacks
    /// are not called then.
    /// </summary>
    /// <remarks>
    /// A DMA-BUF stream then drives the graph, so each frame reaches the consumer when it is published. A stream in memory
    /// does so when it is connected with <see cref="StreamOutputOptions.Driver"/>.
    /// </remarks>
    public bool PushFrames { get; init; }

    /// <summary>
    /// Gets or initializes a value indicating whether frames come when there is something new to see, as in a screencast. The frame rate is then the most there
    /// can be, and consumers do not wait for a frame that is late.
    /// </summary>
    public bool HasVariableFrameRate
    {
        get => _offer.IsFrameRateVariable;
        init => _offer = _offer with { IsFrameRateVariable = value };
    }

    /// <summary>
    /// Gets or sets how consumers have to turn the frames to have them upright, as for a camera that is mounted sideways. Goes for every
    /// frame that is finished from now on.
    /// </summary>
    public VideoTransform Transform
    {
        get => (VideoTransform)_transform;
        set => _transform = (int)value;
    }

    /// <summary>Gets a value indicating whether <see cref="TryBeginFrame"/> can give a buffer: frames are pushed and a consumer chose a format.</summary>
    public bool IsPushing => CoreOrNull?.Buffers.ProducerDequeues ?? false;

    /// <summary>Gets a value indicating whether the frames that are pushed go into shared buffers. False while the consumer takes memory.</summary>
    public bool SharesBuffers => IsPushing && IsShared;

    /// <summary>Gets the format the consumer chose, or null while there is none.</summary>
    public VideoFormat? NegotiatedFormat => VideoFormat.From(_negotiation.Format);

    /// <summary>
    /// Gets the device the DMA-BUFs are for, or null when none was negotiated: the stream named no devices, or the consumer does
    /// not negotiate them.
    /// </summary>
    public DrmDevice? NegotiatedDevice => _negotiation.Device;

    /// <summary>Gets the buffers and what is behind them.</summary>
    internal OutputBufferPool Buffers { get; }

    // Whether the stream brings the memory of its buffers itself. Otherwise the daemon does.
    private bool BringsMemory => Buffers.Allocator is not null;

    private bool IsShared => _negotiation.Format.Modifier != DrmFormatModifier.Invalid;

    /// <summary>Connects with frames in memory.</summary>
    /// <param name="target">The node to link to; what the session manager picks by default.</param>
    /// <param name="options">How to connect, <see cref="StreamOutputOptions.Default"/> when null.</param>
    /// <param name="cancellationToken">Gives up before the request is sent.</param>
    /// <exception cref="InvalidOperationException">The stream is connected already.</exception>
    /// <exception cref="PipeWireException">The request was refused.</exception>
    public void Connect(
        PipeWireTarget target = default,
        StreamOutputOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        RequireUnconnected();
        _negotiation = new VideoNegotiation(Logger, _offer with { MemoryFormats = Formats });
        Connect(
            SpaDirection.Output,
            StreamMediaType.Video,
            target,
            PipeWireStreamFlags.MapBuffers | (options ?? StreamOutputOptions.Default).Flags,
            [_negotiation.Offer.MemoryParameter],
            cancellationToken
        );
    }

    /// <summary>
    /// Connects with frames in DMA-BUFs, and agrees with the consumer on the device they are allocated on.
    /// </summary>
    /// <remarks>
    /// A consumer that does not negotiate devices gets the modifiers of the first one, and <see cref="NegotiatedDevice"/>
    /// stays null.
    /// </remarks>
    /// <param name="allocator">Allocates the DMA-BUFs.</param>
    /// <param name="offers">The devices that can be allocated on, most preferred first, with the modifiers of each.</param>
    /// <param name="explicitSync">
    /// Whether frames carry points on timelines that say when they are written and read, instead of fences in the DMA-BUFs.
    /// Give such a stream a context of its own: the loop waits when a consumer is late.
    /// </param>
    /// <param name="cancellationToken">Gives up before the request is sent.</param>
    /// <exception cref="ArgumentException">
    /// There is no offer, one has no modifiers, a device is there twice, or the first one cannot do the first format.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The stream is connected already, or explicit sync is not available here.
    /// </exception>
    /// <exception cref="PipeWireException">The request was refused.</exception>
    public void ConnectDmaBuf(
        IDmaBufAllocator allocator,
        ReadOnlySpan<DmaBufDeviceOffer> offers,
        bool explicitSync = false,
        CancellationToken cancellationToken = default
    )
    {
        RequireDmaBuf(allocator, explicitSync);
        DeviceIdNegotiation.Validate(offers, nameof(offers));
        if (offers[0].ModifiersFor(Formats[0]).IsEmpty)
        {
            throw new ArgumentException(
                $"The first offer has no modifiers for the first format, {Formats[0]}.",
                nameof(offers)
            );
        }

        ConnectShared(
            allocator,
            _offer with
            {
                SharedFormats = Formats,
                Devices = [.. offers],
            },
            explicitSync,
            cancellationToken
        );
    }

    /// <summary>Connects with frames in DMA-BUFs, without saying which device they are for.</summary>
    /// <param name="allocator">Allocates the DMA-BUFs.</param>
    /// <param name="modifiers">The DRM format modifiers the first of <see cref="Formats"/> can have, most preferred first.</param>
    /// <param name="explicitSync">
    /// Whether frames carry points on timelines that say when they are written and read, instead of fences in the DMA-BUFs.
    /// Give such a stream a context of its own: the loop waits when a consumer is late.
    /// </param>
    /// <param name="cancellationToken">Gives up before the request is sent.</param>
    /// <exception cref="ArgumentException">There is no modifier.</exception>
    /// <exception cref="InvalidOperationException">
    /// The stream is connected already, or explicit sync is not available here.
    /// </exception>
    /// <exception cref="PipeWireException">The request was refused.</exception>
    public void ConnectDmaBufWithoutDevice(
        IDmaBufAllocator allocator,
        ReadOnlySpan<ulong> modifiers,
        bool explicitSync = false,
        CancellationToken cancellationToken = default
    )
    {
        RequireDmaBuf(allocator, explicitSync);
        if (modifiers.IsEmpty)
        {
            throw new ArgumentException("There has to be a modifier.", nameof(modifiers));
        }

        ConnectShared(
            allocator,
            _offer with
            {
                SharedFormats = [Formats[0]],
                Modifiers = [.. modifiers],
            },
            explicitSync,
            cancellationToken
        );
    }

    /// <summary>
    /// Offers the consumer other formats or another size while the stream runs, as when a captured window is resized.
    /// </summary>
    /// <remarks>
    /// Keep giving frames of the old size until the consumer has accepted: each frame says which size it has to have.
    /// </remarks>
    /// <param name="formats">The pixel formats, most preferred first.</param>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <param name="frameRate">The frames per second, 30 when null.</param>
    /// <param name="fixedSize">Whether exactly this size goes, or the consumer may pick another around it.</param>
    /// <returns>Whether the offer went out. The consumer can still refuse it.</returns>
    /// <exception cref="ArgumentException">There is no format, an unknown one, or one twice.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The size or the frame rate is not positive.</exception>
    /// <exception cref="InvalidOperationException">The stream is not connected.</exception>
    public bool RequestFormat(
        ReadOnlySpan<PixelFormat> formats,
        int width,
        int height,
        VideoFrameRate? frameRate = null,
        bool fixedSize = false
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        VideoFrameRate rate = frameRate ?? _defaultFrameRate;
        VideoFrameRate.Require(rate, nameof(frameRate));
        ImmutableArray<PixelFormat> wanted = [.. formats];
        RequireFormats(wanted, nameof(formats));
        return _negotiation.Change(
            Core,
            _negotiation.Offer.For(wanted, width, height, rate, fixedSize)
        );
    }

    /// <summary>
    /// Sets the points of the next frame of a DMA-BUF on its timelines, under explicit sync. Without this frames are
    /// numbered.
    /// </summary>
    /// <param name="bufferIndex">The buffer.</param>
    /// <param name="acquirePoint">The point that is reached when the frame is written.</param>
    /// <param name="releasePoint">The point the consumer signals when it has read it.</param>
    /// <exception cref="ArgumentOutOfRangeException">There is no such buffer.</exception>
    public void StampSyncPoints(int bufferIndex, ulong acquirePoint, ulong releasePoint)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bufferIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(
            bufferIndex,
            OutputBufferPool.MaxBuffers
        );
        Buffers.Stamp(bufferIndex, new SyncPoints(acquirePoint, releasePoint));
    }

    /// <summary>
    /// Takes a free buffer to write the next frame into, on any thread (<see cref="PushFrames"/>). Under explicit sync this
    /// waits until the consumer has read what was in it.
    /// </summary>
    /// <param name="frame">The frame. Publish it, and dispose it in any case.</param>
    /// <returns>
    /// False when there is nothing to write into: no consumer has chosen a format, no buffer is free, or the last frame has
    /// not been taken yet. A consumer that is slow misses frames and never falls behind by more than one.
    /// </returns>
    /// <exception cref="InvalidOperationException">A frame is open already.</exception>
    public bool TryBeginFrame(out PipeWireOutputFrame frame)
    {
        frame = default;
        return CoreOrNull is { Buffers.ProducerDequeues: true } core
            && _negotiation.IsSettled
            && _pushed.TryBegin(core, _negotiation.Format, out frame);
    }

    /// <summary>Ends the writing of a buffer and gives its frame a time.</summary>
    /// <param name="buffer">The buffer.</param>
    /// <param name="picture">Where the frame went.</param>
    /// <param name="hasFrame">Whether there is one.</param>
    /// <param name="isWritten">Whether it is finished.</param>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal unsafe void Finish(
        pw_buffer* buffer,
        in OutputPicture picture,
        bool hasFrame,
        bool isWritten
    )
    {
        unsafe
        {
            Buffers.Close(buffer, picture, hasFrame, isWritten);
            if (!hasFrame)
            {
                return;
            }

            StampPresentationTime(buffer);
            BufferMetadata.WriteTransform(buffer->buffer, Transform);
        }
    }

    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal override unsafe void OnBuffer(spa_data* data, pw_buffer* buffer, in StreamClock clock)
    {
        unsafe
        {
            if (
                !_negotiation.IsSettled
                || !Buffers.TryOpen(buffer, _negotiation.Format, out OutputPicture picture)
            )
            {
                return;
            }

            bool hasFrame = picture.Shared is { } shared
                ? FillDmaBuf?.Invoke(shared.Index) ?? false
                : FillFrame?.Invoke(
                    new VideoBuffer(
                        picture.Memory(picture.Length),
                        picture.Stride,
                        picture.Format.Width,
                        picture.Format.Height,
                        picture.Format.Format
                    )
                )
                    ?? false;
            Finish(buffer, picture, hasFrame, isWritten: true);
        }
    }

    internal override void OnFormat(SpaObject? param)
    {
        _negotiation.Take(param);
        CoreOrNull?.Buffers.ProducerDequeues = PushFrames && param is not null;
    }

    internal override void OnPeerCapability(SpaObject? param)
    {
        if (BringsMemory && CoreOrNull is { } core)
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

        _ = core.UpdateParameters([
            .. IsShared ? SharedBuffers() : [MemoryBuffers()],
            SpaBufferParameters.Header,
            BufferMetadata.Transform,
            .. IsShared && Buffers.ExplicitSync
                ? [BufferMetadata.SyncTimeline]
                : ImmutableArray<SpaObject>.Empty,
        ]);
    }

    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal override unsafe void OnAddBuffer(pw_buffer* buffer)
    {
        unsafe
        {
            if (BringsMemory && _negotiation.IsSettled)
            {
                Buffers.Add(buffer, _negotiation.Format, NegotiatedDevice);
            }
        }
    }

    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal override unsafe void OnRemoveBuffer(pw_buffer* buffer)
    {
        unsafe
        {
            _pushed.WaitForWriter(buffer);
            Buffers.Remove(buffer);
        }
    }

    private protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Buffers.Dispose();
    }

    private static void RequireFormats(ImmutableArray<PixelFormat> formats, string parameter)
    {
        if (formats.IsEmpty)
        {
            throw new ArgumentException("There has to be a pixel format.", parameter);
        }

        for (int i = 0; i < formats.Length; i++)
        {
            if (formats[i] == PixelFormat.Unknown || formats.IndexOf(formats[i]) != i)
            {
                throw new ArgumentException(
                    $"The formats have to be known ones, each once; {formats[i]} is not.",
                    parameter
                );
            }
        }
    }

    // One block for the whole image. The size has to be there: without it the daemon cannot make the buffers, and 1.0
    // crashed. Whole pages on page boundaries, so a GPU can import the memory and read a frame back into it.
    private SpaObject MemoryBuffers()
    {
        VideoFormatInfo format = _negotiation.Format;
        return BufferRequirements.Video(
            OutputBufferPool.PageRounded(
                ImageLayout.VideoImageSize(format.Format, format.Width, format.Height)
            ),
            ImageLayout.VideoStride(format.Format, format.Width),
            1 << (int)(BringsMemory ? SpaDataType.MemFd : SpaDataType.MemPtr),
            align: Environment.SystemPageSize
        );
    }

    // With timelines there is also a way out for a consumer that does not take them, as in upstream's video-src-sync.
    private ImmutableArray<SpaObject> SharedBuffers()
    {
        VideoFormatInfo format = _negotiation.Format;
        return Buffers.ExplicitSync
            ? [WithBlocks(BufferRequirements.SyncTimelineDataBlocks), WithBlocks(0)]
            : [WithBlocks(0)];

        SpaObject WithBlocks(int timelines) =>
            BufferRequirements.Video(
                ImageLayout.VideoBlockSize(format.Format, format.Width, format.Height),
                ImageLayout.VideoStride(format.Format, format.Width),
                1 << (int)SpaDataType.DmaBuf,
                ImageLayout.VideoPlaneCount(format.Format),
                syncDataBlocks: timelines
            );
    }

    private void RequireDmaBuf(IDmaBufAllocator allocator, bool explicitSync)
    {
        ArgumentNullException.ThrowIfNull(allocator);
        RequireUnconnected();

        // Before connecting: the buffers would be refused after everything was agreed on.
        if (explicitSync && !DrmSyncobj.IsAvailable && !allocator.ProvidesTimelines)
        {
            throw new InvalidOperationException(
                "Explicit sync needs a render node (/dev/dri/renderD*) to create timelines on, and none can be opened. "
                    + "Let the allocator provide them, or connect without explicit sync."
            );
        }
    }

    // The stream starts when a consumer has said what it can do (VideoNegotiation.Announce). What goes out now is what a
    // consumer without device negotiation gets, since the daemon can link the port at once and needs a format for that.
    private void ConnectShared(
        IDmaBufAllocator allocator,
        VideoOffer offer,
        bool explicitSync,
        CancellationToken cancellationToken
    )
    {
        offer = offer with { MemoryFormats = HostMemoryFormats, OffersMemory = HostMemoryFallback };
        _negotiation = new VideoNegotiation(Logger, offer);
        ImmutableArray<SpaObject> parameters = offer.ToParameters(default);
        if (!offer.Devices.IsEmpty)
        {
            parameters = parameters.Add(
                DeviceIdNegotiation.Capability([.. offer.Devices.Select(device => device.Device)])
            );
        }

        Buffers.Allocator = allocator;
        Buffers.ExplicitSync = explicitSync;
        try
        {
            // Pushed frames run the graph's cycles themselves, as in pipewiresink's provide mode. A stream that follows
            // waits for another node's cycle, and loses the second of two frames that come within one.
            Connect(
                SpaDirection.Output,
                StreamMediaType.Video,
                PipeWireTarget.Any,
                PipeWireStreamFlags.Inactive
                    | PipeWireStreamFlags.AllocBuffers
                    | (PushFrames ? PipeWireStreamFlags.Driver : PipeWireStreamFlags.None),
                parameters,
                cancellationToken
            );
        }
        catch
        {
            Buffers.Allocator = null;
            Buffers.ExplicitSync = false;
            throw;
        }
    }
}
