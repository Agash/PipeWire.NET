using System.Runtime.InteropServices;

namespace PipeWire.NET.Media;

/// <summary>What a frame is, apart from its memory. The same for a frame in its handler and for one that is kept.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct VideoFrameInfo
{
    internal int Width { get; init; }

    internal int Height { get; init; }

    internal PixelFormat Format { get; init; }

    internal ulong SequenceNumber { get; init; }

    internal PipeWireBufferType BufferType { get; init; }

    internal ulong Modifier { get; init; }

    internal VideoColorInfo Color { get; init; }

    internal FrameTiming Timing { get; init; }

    internal VideoRegion? Crop { get; init; }

    internal VideoTransform Transform { get; init; }

    internal VideoSyncTimeline? SyncTimeline { get; init; }
}
