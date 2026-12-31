namespace PipeWire.NET.Media;

/// <summary>Memory to write a frame into, valid until the callback returns.</summary>
public readonly ref struct VideoBuffer
{
    internal VideoBuffer(Span<byte> pixels, int stride, int width, int height, PixelFormat format)
    {
        Pixels = pixels;
        Stride = stride;
        Width = width;
        Height = height;
        Format = format;
    }

    /// <summary>Gets the picture. The planes of a planar format follow one another.</summary>
    public Span<byte> Pixels { get; }

    /// <summary>Gets the bytes per row of the first plane; the others have the stride their width scales it to.</summary>
    public int Stride { get; }

    /// <summary>Gets the width in pixels.</summary>
    public int Width { get; }

    /// <summary>Gets the height in pixels.</summary>
    public int Height { get; }

    /// <summary>Gets the pixel format the consumer chose.</summary>
    public PixelFormat Format { get; }
}
