using System.Runtime.InteropServices;

namespace PipeWire.NET.Media;

/// <summary>The points of one frame on the two timelines of its buffer.</summary>
/// <param name="Acquire">Reached when the frame is written.</param>
/// <param name="Release">Reached when the consumer has read it.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct SyncPoints(ulong Acquire, ulong Release);
