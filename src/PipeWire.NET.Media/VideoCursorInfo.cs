using System.Runtime.InteropServices;

namespace PipeWire.NET.Media;

/// <summary>A pointer without its picture.</summary>
/// <param name="Id">Which picture it has; 0 for no pointer.</param>
/// <param name="X">Where it is, from the left.</param>
/// <param name="Y">Where it is, from the top.</param>
/// <param name="HotspotX">The point of the picture that is at the position, from the left.</param>
/// <param name="HotspotY">The same from the top.</param>
/// <param name="Format">The pixel format of the picture.</param>
/// <param name="Width">Its width in pixels.</param>
/// <param name="Height">Its height in pixels.</param>
/// <param name="Stride">Its bytes per row.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct VideoCursorInfo(
    uint Id,
    int X,
    int Y,
    int HotspotX,
    int HotspotY,
    PixelFormat Format = PixelFormat.Unknown,
    int Width = 0,
    int Height = 0,
    int Stride = 0
);
