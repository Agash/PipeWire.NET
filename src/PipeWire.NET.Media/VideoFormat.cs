using System.Runtime.InteropServices;

namespace PipeWire.NET.Media;

/// <summary>The format the two ends of a video stream agreed on.</summary>
/// <param name="PixelFormat">The pixel format.</param>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct VideoFormat(PixelFormat PixelFormat, int Width, int Height)
{
    /// <summary>Gets or initializes the frame rate; null when the producer did not say.</summary>
    public VideoFrameRate? FrameRate { get; init; }

    /// <summary>Gets or initializes the most frames per second a producer with a variable rate gives, null when it did not say.</summary>
    public VideoFrameRate? MaxFrameRate { get; init; }

    /// <summary>Gets or initializes what the colours mean.</summary>
    public VideoColorInfo Color { get; init; }

    /// <summary>Gets or initializes how DMA-BUFs are laid out; <see cref="DrmFormatModifier.Invalid"/> for memory.</summary>
    public ulong Modifier { get; init; }

    internal static VideoFormat? From(in VideoFormatInfo format) =>
        format is { Format: not PixelFormat.Unknown, Width: > 0, Height: > 0 }
            ? new VideoFormat(format.Format, format.Width, format.Height)
            {
                FrameRate = format.FrameRate,
                MaxFrameRate = format.MaxFrameRate,
                Color = format.Color,
                Modifier = format.Modifier,
            }
            : null;
}
