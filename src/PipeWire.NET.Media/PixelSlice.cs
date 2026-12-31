using System.Runtime.InteropServices;

namespace PipeWire.NET.Media;

/// <summary>Where a plane of a kept frame is.</summary>
/// <param name="Block">The block of the buffer; 0 in a copy, which has one.</param>
/// <param name="Offset">Where the plane starts in it.</param>
/// <param name="Length">How many bytes it has; 0 for no plane.</param>
/// <param name="Stride">The bytes per row.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct PixelSlice(int Block, int Offset, int Length, int Stride);
