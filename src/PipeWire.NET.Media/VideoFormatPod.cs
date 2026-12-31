using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>A video format as the parameter a stream offers and is answered with.</summary>
[SupportedOSPlatform("linux")]
internal static class VideoFormatPod
{
    // SAFETY: the bytes are those of one number, and both sides have its length.
    // The largest picture an open size allows.
    private const uint LargestSide = 8192;

    /// <summary>The parameter that offers formats in one geometry.</summary>
    /// <param name="offer">The geometry, the frame rate and the colour.</param>
    /// <param name="formats">The formats, most preferred first; every supported one when empty.</param>
    /// <param name="modifier">The modifiers of a DMA-BUF (<see cref="Modifiers"/>, <see cref="Fixed"/>), null for memory.</param>
    /// <param name="device">
    /// The device the DMA-BUF is for. Each device has an offer of its own, as in upstream's video-src-fixate.c
    /// (build_format).
    /// </param>
    internal static SpaObject Offer(
        VideoOffer offer,
        ReadOnlySpan<PixelFormat> formats,
        SpaPodProperty? modifier = null,
        ulong? device = null
    )
    {
        ImmutableArray<SpaPodProperty>.Builder properties =
            ImmutableArray.CreateBuilder<SpaPodProperty>();
        properties.Add(new(SpaFormat.MediaType, new SpaId(SpaMediaType.Video)));
        properties.Add(new(SpaFormat.MediaSubtype, new SpaId(SpaMediaSubtype.Raw)));

        // Mandatory: a peer on another device must not match it. Upstream has it before the format, and the modifier after.
        if (device is { } id)
        {
            properties.Add(
                new(SpaFormat.VideoDeviceId, SpaPodPropFlags.Mandatory, new SpaBytes(BytesOf(id)))
            );
        }

        properties.Add(new(SpaFormat.VideoFormat, FormatsOf(formats)));
        if (modifier is not null)
        {
            properties.Add(modifier);
        }

        AddGeometry(properties, offer);
        AddColor(properties, offer.Color, formats);
        return new SpaObject(
            SpaType.ObjectFormat,
            SpaParamType.EnumFormat,
            properties.ToImmutable()
        );
    }

    /// <summary>The modifiers a producer can choose from, which it narrows and does not settle on one of.</summary>
    /// <param name="modifiers">The modifiers, most preferred first.</param>
    internal static SpaPodProperty Modifiers(ImmutableArray<ulong> modifiers) =>
        new(
            SpaFormat.VideoModifier,
            SpaPodPropFlags.Mandatory | SpaPodPropFlags.DontFixate,
            SpaChoice.OneOf([.. modifiers.Select(ValueOf)])
        );

    /// <summary>The one modifier that was settled on.</summary>
    /// <remarks>A plain value, as in upstream's fixate_format: a choice of one would still ask for a decision.</remarks>
    /// <param name="modifier">The modifier.</param>
    internal static SpaPodProperty Fixed(ulong modifier) =>
        new(SpaFormat.VideoModifier, SpaPodPropFlags.Mandatory, ValueOf(modifier));

    /// <summary>Reads the format that was agreed on.</summary>
    /// <param name="parameter">The parameter.</param>
    /// <param name="current">
    /// The format before, whose pixel format, size and colour stay where the parameter has none. The modifier, the device
    /// and the frame rates do not stay: a format without them was agreed on without them.
    /// </param>
    internal static VideoFormatInfo Read(SpaObject parameter, in VideoFormatInfo current)
    {
        PixelFormat format = parameter.Id<SpaVideoFormat>(SpaFormat.VideoFormat) is { } pixels
            ? SpaMappings.FromSpaVideoFormat(pixels)
            : current.Format;

        // Unsigned on the wire. One without pixels or past int.MaxValue is no size.
        (int width, int height) = parameter.Preferred(SpaFormat.VideoSize)
            is SpaRectangle { Width: > 0 and <= int.MaxValue, Height: > 0 and <= int.MaxValue } size
            ? ((int)size.Width, (int)size.Height)
            : (current.Width, current.Height);

        // The producer's flag says whether a modifier is still to be settled on. The number of values does not: a choice
        // has its default once more, so one of a single modifier has two.
        SpaPodProperty? modifier = parameter.Find(SpaFormat.VideoModifier);
        ulong? preferred = PreferredModifier(modifier?.Value);
        return new VideoFormatInfo(
            format,
            width,
            height,
            ReadColor(parameter, current.Color),
            preferred ?? DrmFormatModifier.Invalid,
            preferred is not null
                && modifier is { Flags: var flags }
                && flags.HasFlag(SpaPodPropFlags.DontFixate),
            ReadDevice(parameter)
        )
        {
            FrameRate = ReadRate(parameter, SpaFormat.VideoFrameRate),
            MaxFrameRate = ReadRate(parameter, SpaFormat.VideoMaxFrameRate),
        };
    }

    private static SpaValue FormatsOf(ReadOnlySpan<PixelFormat> formats)
    {
        if (formats.IsEmpty)
        {
            // Every format this library reads: a producer takes one that is left out here for one that is not supported.
            formats =
            [
                PixelFormat.Bgra,
                PixelFormat.Rgba,
                PixelFormat.Bgrx,
                PixelFormat.Rgbx,
                PixelFormat.Yuyv,
                PixelFormat.Yuv420,
                PixelFormat.Nv12,
            ];
        }

        var ids = new SpaValue[formats.Length];
        for (int i = 0; i < ids.Length; i++)
        {
            ids[i] = new SpaId(SpaMappings.ToSpaVideoFormat(formats[i]));
        }

        return ids.Length == 1 ? ids[0] : SpaChoice.OneOf(ids);
    }

    private static void AddGeometry(
        ImmutableArray<SpaPodProperty>.Builder properties,
        VideoOffer offer
    )
    {
        var size = new SpaRectangle((uint)offer.Width, (uint)offer.Height);
        var rate = new SpaFraction(
            (uint)offer.FrameRate.Numerator,
            (uint)offer.FrameRate.Denominator
        );
        properties.Add(
            new(
                SpaFormat.VideoSize,
                offer.IsFixedSize
                    ? size
                    : SpaChoice.Between(
                        size,
                        new SpaRectangle(1, 1),
                        new SpaRectangle(LargestSide, LargestSide)
                    )
            )
        );
        if (offer.IsFrameRateVariable)
        {
            // As the desktops offer their screencasts: no rate, and a highest one that the consumer can lower.
            properties.Add(new(SpaFormat.VideoFrameRate, new SpaFraction(0, 1)));
            properties.Add(
                new(
                    SpaFormat.VideoMaxFrameRate,
                    SpaChoice.Between(rate, new SpaFraction(1, 1), rate)
                )
            );
            return;
        }

        properties.Add(
            new(
                SpaFormat.VideoFrameRate,
                offer.IsFixedSize
                    ? rate
                    : SpaChoice.Between(rate, new SpaFraction(0, 1), new SpaFraction(1000, 1))
            )
        );
    }

    // An unknown property is left out, which a consumer reads as not stated. The matrix, the range and the place of the
    // chroma samples describe YUV, and the parameter states them for all of its formats: with an RGB one it has none.
    private static void AddColor(
        ImmutableArray<SpaPodProperty>.Builder properties,
        VideoColorInfo color,
        ReadOnlySpan<PixelFormat> formats
    )
    {
        bool isYuv = !formats.ContainsAny([
            PixelFormat.Rgba,
            PixelFormat.Bgra,
            PixelFormat.Rgbx,
            PixelFormat.Bgrx,
        ]);
        if (isYuv && color.Range != VideoColorRange.Unknown)
        {
            Add(SpaFormat.VideoColorRange, SpaMappings.ToSpa(color.Range));
        }

        if (isYuv && color.Matrix != VideoColorMatrix.Unknown)
        {
            Add(SpaFormat.VideoColorMatrix, SpaMappings.ToSpa(color.Matrix));
        }

        if (color.Transfer != VideoTransferFunction.Unknown)
        {
            Add(SpaFormat.VideoTransferFunction, SpaMappings.ToSpa(color.Transfer));
        }

        if (color.Primaries != VideoColorPrimaries.Unknown)
        {
            Add(SpaFormat.VideoColorPrimaries, SpaMappings.ToSpa(color.Primaries));
        }

        if (isYuv && color.ChromaSite != VideoChromaSite.None)
        {
            Add(SpaFormat.VideoChromaSite, (SpaVideoChromaSite)color.ChromaSite);
        }

        void Add(SpaKey key, SpaIdValue value) => properties.Add(new(key, new SpaId(value)));
    }

    private static VideoColorInfo ReadColor(SpaObject parameter, VideoColorInfo current) =>
        current with
        {
            Range = parameter.Id<SpaVideoColorRange>(SpaFormat.VideoColorRange) is { } range
                ? SpaMappings.MapColorRange(range)
                : current.Range,
            Matrix = parameter.Id<SpaVideoColorMatrix>(SpaFormat.VideoColorMatrix) is { } matrix
                ? SpaMappings.MapColorMatrix(matrix)
                : current.Matrix,
            Transfer = parameter.Id<SpaVideoTransferFunction>(SpaFormat.VideoTransferFunction)
                is { } transfer
                ? SpaMappings.MapTransfer(transfer)
                : current.Transfer,
            Primaries = parameter.Id<SpaVideoColorPrimaries>(SpaFormat.VideoColorPrimaries)
                is { } primaries
                ? SpaMappings.MapPrimaries(primaries)
                : current.Primaries,
            ChromaSite = (VideoChromaSite?)
                parameter.Id<SpaVideoChromaSite>(SpaFormat.VideoChromaSite)
                ?? current.ChromaSite,
        };

    // The values of a range are bounds, and those of a step a stride too.
    private static ulong? PreferredModifier(SpaValue? value) =>
        value switch
        {
            SpaLong modifier => unchecked((ulong)modifier.Value),
            SpaChoice
            {
                Kind: SpaChoiceType.Enum or SpaChoiceType.None,
                Default: SpaLong modifier,
            } => unchecked((ulong)modifier.Value),
            _ => null,
        };

    private static VideoFrameRate? ReadRate(SpaObject parameter, SpaKey key) =>
        parameter.Preferred(key)
            is SpaFraction { Numerator: <= int.MaxValue, Denominator: > 0 and <= int.MaxValue } rate
            ? new VideoFrameRate((int)rate.Numerator, (int)rate.Denominator)
            : null;

    // SPA has no unsigned Long: the bits are the same.
    private static SpaValue ValueOf(ulong modifier) => new SpaLong(unchecked((long)modifier));

    // A dev_t in the byte order of the machine. video-src-fixate.c (find_device_id_from_param) refuses any other size.
    private static ulong? ReadDevice(SpaObject parameter)
    {
        if (
            parameter.Preferred(SpaFormat.VideoDeviceId)
            is not SpaBytes { Value: { Length: sizeof(ulong) } bytes }
        )
        {
            return null;
        }

        unsafe
        {
            return MemoryMarshal.Read<ulong>(bytes.AsSpan());
        }
    }

    private static ImmutableArray<byte> BytesOf(ulong device)
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        unsafe
        {
            MemoryMarshal.Write(bytes, in device);
        }

        return [.. bytes];
    }
}
