#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.

namespace PipeWire.NET.Media;

/// <summary>The library's formats and colours as SPA's, and back.</summary>
internal static class SpaMappings
{
    internal static SpaVideoFormat ToSpaVideoFormat(PixelFormat fmt) =>
        fmt switch
        {
            PixelFormat.Rgba => SpaVideoFormat.Rgba,
            PixelFormat.Bgra => SpaVideoFormat.Bgra,
            PixelFormat.Rgbx => SpaVideoFormat.Rgbx,
            PixelFormat.Bgrx => SpaVideoFormat.Bgrx,
            PixelFormat.Yuyv => SpaVideoFormat.Yuy2,
            PixelFormat.Yuv420 => SpaVideoFormat.I420,
            PixelFormat.Nv12 => SpaVideoFormat.Nv12,

            // Unknown is what a negotiation reports when the producer named a format this version does
            // not model; there is nothing to ask for. Falling through to BGRA would offer the wrong format
            // and decode whatever comes back as BGRA, which renders as a tinted, sheared image
            // rather than failing.
            _ => throw new ArgumentOutOfRangeException(
                nameof(fmt),
                fmt,
                "not a pixel format that can be offered"
            ),
        };

    internal static PixelFormat FromSpaVideoFormat(SpaVideoFormat spa) =>
        spa switch
        {
            SpaVideoFormat.Rgba => PixelFormat.Rgba,
            SpaVideoFormat.Bgra => PixelFormat.Bgra,
            SpaVideoFormat.Rgbx => PixelFormat.Rgbx,
            SpaVideoFormat.Bgrx => PixelFormat.Bgrx,
            SpaVideoFormat.Yuy2 => PixelFormat.Yuyv,
            SpaVideoFormat.I420 => PixelFormat.Yuv420,
            SpaVideoFormat.Nv12 => PixelFormat.Nv12,
            // Not BGRA. Reinterpreting an unrecognised layout as BGRA produces a plausible-looking but
            // wrong image, which is far harder to notice than a format that is simply unsupported.
            _ => PixelFormat.Unknown,
        };

    internal static SpaAudioFormat ToSpaAudioFormat(AudioSampleFormat fmt) =>
        fmt switch
        {
            AudioSampleFormat.U8 => SpaAudioFormat.U8,
            AudioSampleFormat.S16Le => SpaAudioFormat.S16Le,
            AudioSampleFormat.S24Le => SpaAudioFormat.S24Le,
            AudioSampleFormat.S32Le => SpaAudioFormat.S32Le,
            AudioSampleFormat.F32Le => SpaAudioFormat.F32Le,
            AudioSampleFormat.S24_32Le => SpaAudioFormat.S24_32Le,
            AudioSampleFormat.F64Le => SpaAudioFormat.F64Le,

            // Unknown is what a negotiation reports, never something to offer: there is nothing to ask
            // for. Anything else is a caller passing a value the enum does not define.
            _ => throw new ArgumentOutOfRangeException(
                nameof(fmt),
                fmt,
                "not a format that can be offered"
            ),
        };

    // - Color enum mapping -
    // SPA's enum numbering is not contiguous with our public enums, so map by the
    // generated enum values explicitly (a plain cast would be wrong).
    internal static VideoColorRange MapColorRange(SpaVideoColorRange spa) =>
        spa switch
        {
            SpaVideoColorRange.Full => VideoColorRange.Full,
            SpaVideoColorRange.Limited => VideoColorRange.Limited,
            _ => VideoColorRange.Unknown,
        };

    internal static VideoColorMatrix MapColorMatrix(SpaVideoColorMatrix spa) =>
        spa switch
        {
            SpaVideoColorMatrix.Rgb => VideoColorMatrix.Rgb,
            SpaVideoColorMatrix.Bt709 => VideoColorMatrix.Bt709,
            SpaVideoColorMatrix.Bt601 => VideoColorMatrix.Bt601,
            SpaVideoColorMatrix.Bt2020 => VideoColorMatrix.Bt2020,
            _ => VideoColorMatrix.Unknown,
        };

    internal static VideoTransferFunction MapTransfer(SpaVideoTransferFunction spa) =>
        spa switch
        {
            SpaVideoTransferFunction.Gamma22 => VideoTransferFunction.Gamma22,
            SpaVideoTransferFunction.Bt709 => VideoTransferFunction.Bt709,
            SpaVideoTransferFunction.Srgb => VideoTransferFunction.Srgb,
            SpaVideoTransferFunction.Bt2020_12 => VideoTransferFunction.Bt2020_12,
            SpaVideoTransferFunction.Bt601 => VideoTransferFunction.Bt601,
            SpaVideoTransferFunction.Smpte2084 => VideoTransferFunction.Pq,
            SpaVideoTransferFunction.AribStdB67 => VideoTransferFunction.Hlg,
            SpaVideoTransferFunction.Gamma10 => VideoTransferFunction.Linear,
            _ => VideoTransferFunction.Unknown,
        };

    internal static VideoColorPrimaries MapPrimaries(SpaVideoColorPrimaries spa) =>
        spa switch
        {
            SpaVideoColorPrimaries.Bt709 => VideoColorPrimaries.Bt709,
            SpaVideoColorPrimaries.Bt2020 => VideoColorPrimaries.Bt2020,
            SpaVideoColorPrimaries.Smpte170M or SpaVideoColorPrimaries.Bt470Bg =>
                VideoColorPrimaries.Bt601,
            _ => VideoColorPrimaries.Unknown,
        };

    // The reverse of the maps above, for the colour a producer declares.
    internal static SpaVideoColorRange ToSpa(VideoColorRange range) =>
        range switch
        {
            VideoColorRange.Full => SpaVideoColorRange.Full,
            VideoColorRange.Limited => SpaVideoColorRange.Limited,
            _ => SpaVideoColorRange.Unknown,
        };

    internal static SpaVideoColorMatrix ToSpa(VideoColorMatrix matrix) =>
        matrix switch
        {
            VideoColorMatrix.Rgb => SpaVideoColorMatrix.Rgb,
            VideoColorMatrix.Bt709 => SpaVideoColorMatrix.Bt709,
            VideoColorMatrix.Bt601 => SpaVideoColorMatrix.Bt601,
            VideoColorMatrix.Bt2020 => SpaVideoColorMatrix.Bt2020,
            _ => SpaVideoColorMatrix.Unknown,
        };

    internal static SpaVideoTransferFunction ToSpa(VideoTransferFunction transfer) =>
        transfer switch
        {
            VideoTransferFunction.Gamma22 => SpaVideoTransferFunction.Gamma22,
            VideoTransferFunction.Bt709 => SpaVideoTransferFunction.Bt709,
            VideoTransferFunction.Srgb => SpaVideoTransferFunction.Srgb,
            VideoTransferFunction.Bt2020_12 => SpaVideoTransferFunction.Bt2020_12,
            VideoTransferFunction.Bt601 => SpaVideoTransferFunction.Bt601,
            VideoTransferFunction.Pq => SpaVideoTransferFunction.Smpte2084,
            VideoTransferFunction.Hlg => SpaVideoTransferFunction.AribStdB67,
            VideoTransferFunction.Linear => SpaVideoTransferFunction.Gamma10,
            _ => SpaVideoTransferFunction.Unknown,
        };

    internal static SpaVideoColorPrimaries ToSpa(VideoColorPrimaries primaries) =>
        primaries switch
        {
            VideoColorPrimaries.Bt709 => SpaVideoColorPrimaries.Bt709,
            VideoColorPrimaries.Bt2020 => SpaVideoColorPrimaries.Bt2020,
            VideoColorPrimaries.Bt601 => SpaVideoColorPrimaries.Smpte170M,
            _ => SpaVideoColorPrimaries.Unknown,
        };

    internal static AudioSampleFormat FromSpaAudioFormat(SpaAudioFormat spa) =>
        spa switch
        {
            SpaAudioFormat.U8 => AudioSampleFormat.U8,
            SpaAudioFormat.S16Le => AudioSampleFormat.S16Le,
            SpaAudioFormat.S24Le => AudioSampleFormat.S24Le,
            SpaAudioFormat.S32Le => AudioSampleFormat.S32Le,
            SpaAudioFormat.F32Le => AudioSampleFormat.F32Le,
            SpaAudioFormat.S24_32Le => AudioSampleFormat.S24_32Le,
            SpaAudioFormat.F64Le => AudioSampleFormat.F64Le,

            // Not F32Le. Claiming a format the producer did not negotiate makes the consumer read the
            // wrong number of bytes per sample and every channel after the first is offset: audio that
            // plays, sounds wrong, and blames the device.
            _ => AudioSampleFormat.Unknown,
        };
}
