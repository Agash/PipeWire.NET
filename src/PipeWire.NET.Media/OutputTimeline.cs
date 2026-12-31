using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>One of the two timelines of a shared buffer: the library's own, or one the application lends.</summary>
[SupportedOSPlatform("linux")]
internal sealed class OutputTimeline : IDisposable
{
    // The DRM syncobj; 0 for an eventfd, which upstream's video-src-sync uses in its place.
    private uint _handle;

    private OutputTimeline(int descriptor, uint handle, bool isOwn)
    {
        Descriptor = descriptor;
        _handle = handle;
        IsOwn = isOwn;
    }

    /// <summary>Gets the descriptor the consumer gets.</summary>
    internal int Descriptor { get; }

    /// <summary>Gets a value indicating whether the library made it. Only then may the library signal it.</summary>
    internal bool IsOwn { get; }

    /// <summary>Lets go of the timeline. A lent descriptor stays open.</summary>
    public void Dispose()
    {
        uint handle = Interlocked.Exchange(ref _handle, 0);
        DrmSyncobj.Destroy(handle);
        if (IsOwn && handle != 0)
        {
            Descriptors.CloseDescriptor(Descriptor);
        }
    }

    /// <summary>Creates a timeline, or opens the application's.</summary>
    /// <param name="descriptor">The application's descriptor, or null for a new timeline.</param>
    /// <returns>
    /// The timeline, or null when none could be made, or the descriptor is neither a syncobj nor an eventfd: better found
    /// out here than in a wait that fails for every frame.
    /// </returns>
    internal static OutputTimeline? Open(int? descriptor)
    {
        if (descriptor is not { } lent)
        {
            (uint created, int exported) = DrmSyncobj.Create();
            return created == 0 ? null : new OutputTimeline(exported, created, isOwn: true);
        }

        return SyncTimeline.Classify(lent, out uint handle, out _) == SyncTimelineKind.Unknown
            ? null
            : new OutputTimeline(lent, handle, isOwn: false);
    }

    /// <summary>Signals a point.</summary>
    /// <param name="point">The point.</param>
    /// <returns>Whether it was signalled.</returns>
    internal bool Signal(ulong point) => DrmSyncobj.Signal(Volatile.Read(ref _handle), point);

    /// <summary>Waits for a point.</summary>
    /// <param name="point">The point.</param>
    /// <param name="timeout">How long.</param>
    /// <returns>How it went.</returns>
    internal SyncWait Wait(ulong point, TimeSpan timeout) =>
        Volatile.Read(ref _handle) is not 0 and var handle
            ? DrmSyncobj.Wait(handle, point, timeout)
            : Descriptors.WaitEventfd(Descriptor, timeout);
}
