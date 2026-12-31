using System.Runtime.InteropServices;

namespace PipeWire.NET.Media;

/// <summary>When a frame is written and when it has been read, under explicit sync.</summary>
/// <remarks>
/// The capture waits for the first point before it delivers a frame, unless
/// <see cref="PipeWireVideoCapture.WaitAcquireOnGpu"/> is set, and signals the second one when the handler has returned or
/// the last <see cref="OwnedVideoFrame"/> of it is disposed.
/// </remarks>
/// <param name="AcquirePoint">The point on the acquire timeline at which the frame is written.</param>
/// <param name="ReleasePoint">The point on the release timeline at which the frame has been read.</param>
/// <param name="AcquireFd">
/// The acquire timeline, a DRM syncobj that lives as long as the frame, for a GPU to wait on; null when the capture has
/// waited already.
/// </param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct VideoSyncTimeline(
    ulong AcquirePoint,
    ulong ReleasePoint,
    int? AcquireFd = null
);
