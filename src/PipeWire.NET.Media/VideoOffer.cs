using System.Collections.Immutable;
using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>What a video stream offers its peer: formats on the GPU, formats in memory, and one geometry for all of them.</summary>
[SupportedOSPlatform("linux")]
internal sealed record VideoOffer
{
    /// <summary>Gets or initializes the width, wanted or demanded.</summary>
    internal required int Width { get; init; }

    /// <summary>Gets or initializes the height, wanted or demanded.</summary>
    internal required int Height { get; init; }

    /// <summary>Gets or initializes the frame rate, wanted or demanded.</summary>
    internal required VideoFrameRate FrameRate { get; init; }

    /// <summary>Gets or initializes a value indicating whether frames come as they are made, at most at <see cref="FrameRate"/>.</summary>
    internal bool IsFrameRateVariable { get; init; }

    /// <summary>Gets or initializes a value indicating whether exactly this geometry goes, or a range around it.</summary>
    internal bool IsFixedSize { get; init; }

    /// <summary>Gets or initializes the colour of the frames, stated where it is known.</summary>
    internal VideoColorInfo Color { get; init; }

    /// <summary>Gets or initializes the formats offered in memory, most preferred first; empty offers every supported one.</summary>
    internal ImmutableArray<PixelFormat> MemoryFormats { get; init; } = [];

    /// <summary>Gets or initializes a value indicating whether memory is offered beside shared buffers. Without shared buffers it always is.</summary>
    internal bool OffersMemory { get; init; } = true;

    /// <summary>Gets or initializes the formats offered in shared buffers, most preferred first; empty for memory only.</summary>
    internal ImmutableArray<PixelFormat> SharedFormats { get; init; } = [];

    /// <summary>Gets or initializes the modifiers of the shared formats when no device is named.</summary>
    internal ImmutableArray<ulong> Modifiers { get; init; } = [];

    /// <summary>Gets or initializes the devices with their modifiers, most preferred first; empty when none is named.</summary>
    internal ImmutableArray<DmaBufDeviceOffer> Devices { get; init; } = [];

    /// <summary>Gets the formats in memory as one choice.</summary>
    internal SpaObject MemoryParameter => VideoFormatPod.Offer(this, MemoryFormats.AsSpan());

    /// <summary>The same offer for other formats and another geometry.</summary>
    /// <param name="formats">The formats, most preferred first.</param>
    /// <param name="width">The width.</param>
    /// <param name="height">The height.</param>
    /// <param name="frameRate">The frame rate.</param>
    /// <param name="isFixedSize">Whether exactly this geometry goes.</param>
    /// <returns>The offer. Formats it had modifiers for stay offered in shared buffers.</returns>
    internal VideoOffer For(
        ImmutableArray<PixelFormat> formats,
        int width,
        int height,
        VideoFrameRate frameRate,
        bool isFixedSize
    ) =>
        this with
        {
            Width = width,
            Height = height,
            FrameRate = frameRate,
            IsFixedSize = isFixedSize,
            MemoryFormats = formats,
            SharedFormats = [.. formats.Where(IsShared)],
        };

    /// <summary>The offer as the formats a stream announces, in order of preference.</summary>
    /// <remarks>
    /// As upstream's video-src-fixate and video-play-fixate build theirs. A peer that negotiates devices gets a format for
    /// each device it can work with, naming the device; any other peer gets the first device's modifiers without a device.
    /// The formats in memory come last, for a peer that cannot take a shared buffer.
    /// </remarks>
    /// <param name="peer">What the peer can do.</param>
    internal ImmutableArray<SpaObject> ToParameters(in PeerCapabilities peer)
    {
        if (SharedFormats.IsEmpty)
        {
            return [MemoryParameter];
        }

        ImmutableArray<SpaObject>.Builder parameters = ImmutableArray.CreateBuilder<SpaObject>();
        if (!peer.NegotiatesDeviceIds)
        {
            AddShared(
                parameters,
                format => Devices.IsEmpty ? Modifiers : Devices[0].ModifiersFor(format),
                device: null
            );
        }
        else
        {
            foreach (DmaBufDeviceOffer device in Devices)
            {
                if (peer.Accepts(device.Device.Id))
                {
                    AddShared(parameters, device.ModifiersFor, device.Device.Id);
                }
            }
        }

        // One each, so every format states the colour that fits it: YUV its matrix and range, RGB neither.
        if (OffersMemory)
        {
            foreach (PixelFormat format in MemoryFormats)
            {
                parameters.Add(VideoFormatPod.Offer(this, [format]));
            }
        }

        return parameters.ToImmutable();
    }

    /// <summary>
    /// The one format that ends the choice of a modifier: the peer answered with the modifiers it can use too, and the first
    /// of them is settled on.
    /// </summary>
    /// <param name="answer">The peer's answer. Its device goes along, since each format of a negotiating peer demands one.</param>
    internal SpaObject ToFixation(in VideoFormatInfo answer) =>
        VideoFormatPod.Offer(
            this with
            {
                Width = answer.Width,
                Height = answer.Height,
            },
            [answer.Format],
            VideoFormatPod.Fixed(answer.Modifier),
            answer.DeviceId
        );

    private bool IsShared(PixelFormat format) =>
        Devices.IsEmpty
            ? SharedFormats.Contains(format)
            : Devices.Any(device => !device.ModifiersFor(format).IsEmpty);

    private void AddShared(
        ImmutableArray<SpaObject>.Builder parameters,
        Func<PixelFormat, ImmutableArray<ulong>> modifiersFor,
        ulong? device
    )
    {
        foreach (PixelFormat format in SharedFormats)
        {
            ImmutableArray<ulong> modifiers = modifiersFor(format);
            if (!modifiers.IsEmpty)
            {
                parameters.Add(
                    VideoFormatPod.Offer(
                        this,
                        [format],
                        VideoFormatPod.Modifiers(modifiers),
                        device
                    )
                );
            }
        }
    }
}
