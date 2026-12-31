namespace PipeWire.NET.Media;

/// <summary>The pointer of a screencast, which comes beside the picture.</summary>
/// <remarks>
/// It moves more often than the screen changes. Its own picture comes only when it changes, so keep the last one for each
/// <see cref="Id"/>.
/// </remarks>
public readonly ref struct VideoCursor
{
    internal VideoCursor(scoped in VideoCursorInfo info, ReadOnlySpan<byte> pixels)
    {
        Info = info;
        Pixels = pixels;
    }

    /// <summary>Gets which picture the pointer has.</summary>
    public uint Id => Info.Id;

    /// <summary>Gets where the pointer is, in pixels from the left.</summary>
    public int X => Info.X;

    /// <summary>Gets where the pointer is, in pixels from the top.</summary>
    public int Y => Info.Y;

    /// <summary>Gets the point of the picture that is at the position, from the left.</summary>
    public int HotspotX => Info.HotspotX;

    /// <summary>Gets the point of the picture that is at the position, from the top.</summary>
    public int HotspotY => Info.HotspotY;

    /// <summary>Gets the pixel format of the picture, <see cref="PixelFormat.Unknown"/> when none came.</summary>
    public PixelFormat Format => Info.Format;

    /// <summary>Gets the width of the picture in pixels.</summary>
    public int Width => Info.Width;

    /// <summary>Gets the height of the picture in pixels.</summary>
    public int Height => Info.Height;

    /// <summary>Gets the bytes per row of the picture.</summary>
    public int Stride => Info.Stride;

    /// <summary>Gets the pixels of the picture, empty when no new one came. Valid as long as the frame.</summary>
    public ReadOnlySpan<byte> Pixels { get; }

    internal VideoCursorInfo Info { get; }
}
