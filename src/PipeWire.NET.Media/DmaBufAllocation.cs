using System.Collections.Immutable;

namespace PipeWire.NET.Media;

/// <summary>The memory behind one buffer of a pool.</summary>
/// <remarks>
/// The descriptors stay the application's. They have to be open until <see cref="IDmaBufAllocator.Release"/> is called for
/// the buffer.
/// </remarks>
/// <param name="Planes">The planes, as many as the pixel format has.</param>
public sealed record DmaBufAllocation(ImmutableArray<VideoPlane> Planes)
{
    /// <summary>
    /// Gets or initializes the timeline that says when a frame is written, under explicit sync: a DRM syncobj or an eventfd. The application
    /// signals it, at the point it gave with <see cref="PipeWireVideoOutput.StampSyncPoints"/>. Null lets the library
    /// create one and signal it as soon as the frame is published.
    /// </summary>
    public int? AcquireTimeline { get; init; }

    /// <summary>
    /// Gets or initializes the timeline on which the consumer says that it has read a frame, under explicit sync: a DRM syncobj or an eventfd.
    /// Null lets the library create one.
    /// </summary>
    public int? ReleaseTimeline { get; init; }
}
