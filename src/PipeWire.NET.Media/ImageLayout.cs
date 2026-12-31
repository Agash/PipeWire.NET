#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Globalization;

namespace PipeWire.NET.Media;

/// <summary>How the planes of an image lie in memory.</summary>
internal static class ImageLayout
{
    /// <summary>
    /// Size of the largest single data block for a format, which is what
    /// <c>SPA_PARAM_BUFFERS_size</c> describes when more than one block is declared.
    /// </summary>
    /// <remarks>
    /// The luma plane is the largest in every planar layout we support, so the block size is one
    /// full-height plane at the primary stride. Passing the whole-image size instead over-declares
    /// each block by roughly the chroma, which the daemon rejects.
    /// </remarks>
    internal static int VideoBlockSize(PixelFormat fmt, int width, int height) =>
        VideoPlaneCount(fmt) == 1
            ? VideoImageSize(fmt, width, height)
            : VideoStride(fmt, width) * height;

    /// <summary>Primary-plane stride (bytes per row) for the negotiated format.</summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The width is negative, or the row does not fit in <see cref="int"/> bytes.
    /// </exception>
    internal static int VideoStride(PixelFormat fmt, int width)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);

        long stride = (long)width * BytesPerPixel(fmt);
        if (stride > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(width),
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"a {width}px {fmt} row needs {stride} bytes, which does not fit in an int."
                )
            );
        }

        return (int)stride;
    }

    /// <summary>Total buffer size in bytes for the negotiated format (incl. planar chroma planes).</summary>
    /// <remarks>
    /// <para>
    /// Chroma planes are <c>ceil(w/2) x ceil(h/2)</c>, not <c>w*h/4</c>. The difference only shows on
    /// odd dimensions, where the rounded-down form under-allocates and the producer writes past the
    /// buffer: 5x7 I420 needs 59 bytes and <c>w*h*3/2</c> yields 52.
    /// </para>
    /// <para>
    /// Width and height arrive from a negotiated param, so they are not trusted. The arithmetic runs
    /// in 64-bit and a frame that cannot be addressed is rejected rather than wrapped - at 32768
    /// square, packed 32bpp is exactly 2^32 bytes and truncates to a zero-sized buffer.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// A dimension is negative, or the frame does not fit in <see cref="int"/> bytes.
    /// </exception>
    internal static int VideoImageSize(PixelFormat fmt, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);

        long w = width,
            h = height;
        long chroma = (w + 1) / 2 * ((h + 1) / 2);

        long size = fmt switch
        {
            PixelFormat.Yuv420 => (w * h) + (2 * chroma), // Y + U + V
            PixelFormat.Nv12 => (w * h) + (2 * chroma), // Y + interleaved UV
            PixelFormat.Yuyv => w * h * 2,

            // Packed formats only. Anything else has no layout this code knows, and assuming four
            // bytes per pixel for it sizes the buffer from a guess.
            PixelFormat.Rgba or PixelFormat.Bgra or PixelFormat.Rgbx or PixelFormat.Bgrx => w
                * h
                * 4,
            _ => throw new ArgumentOutOfRangeException(
                nameof(fmt),
                fmt,
                "no known image size for this format"
            ),
        };

        if (size > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(width),
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"a {width}x{height} {fmt} frame needs {size} bytes, which does not fit in an int."
                )
            );
        }

        return (int)size;
    }

    /// <summary>
    /// Number of memory blocks a buffer carries for the format: one block per plane. gst's pipewiresink
    /// (and PipeWire's convention) splits a planar format into one <c>spa_data</c> per plane for both
    /// host memory and DMA-BUF, so a consumer must declare a block per plane (I420=3, NV12=2). Packed
    /// formats are a single block.
    /// </summary>
    internal static int VideoPlaneCount(PixelFormat fmt) =>
        fmt switch
        {
            PixelFormat.Yuv420 => 3, // Y + U + V
            PixelFormat.Nv12 => 2, // Y + interleaved UV
            _ => 1, // packed
        };

    /// <summary>
    /// The stride and rows of a plane when the planes lie one after another in one block, each at
    /// the stride that follows from the first plane's: the layout GStreamer and this library's own
    /// output use for a single-block planar buffer.
    /// </summary>
    internal static (int Stride, int Rows) HostPlaneLayout(
        PixelFormat fmt,
        int plane,
        int stride,
        int height
    ) =>
        (fmt, plane) switch
        {
            (_, 0) => (stride, height),
            (PixelFormat.Nv12, _) => (stride, (height + 1) / 2),
            (PixelFormat.Yuv420, _) => ((stride + 1) / 2, (height + 1) / 2),
            _ => (0, 0),
        };

    /// <summary>Bytes per pixel in the primary plane (planar formats report the Y-plane stride unit).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The format is not one this version models.</exception>
    /// <remarks>
    /// No four-byte default. An unmodelled format is not necessarily packed 32bpp, and guessing that
    /// it is sizes every buffer and stride derived from it wrongly rather than reporting that the
    /// format is not understood.
    /// </remarks>
    internal static int BytesPerPixel(PixelFormat fmt) =>
        fmt switch
        {
            PixelFormat.Yuv420 => 1,
            PixelFormat.Nv12 => 1,
            PixelFormat.Yuyv => 2,
            PixelFormat.Rgba or PixelFormat.Bgra or PixelFormat.Rgbx or PixelFormat.Bgrx => 4,
            _ => throw new ArgumentOutOfRangeException(
                nameof(fmt),
                fmt,
                "no known bytes-per-pixel for this format"
            ),
        };
}
