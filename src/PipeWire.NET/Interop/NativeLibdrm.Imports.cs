#pragma warning disable SA1300 // The C functions keep their own names.
#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
// Hand-maintained half of the generated `NativeLibdrm` partial class: the DRM syncobj timeline
// calls from libdrm that back explicit sync.
//
// Hand-written for the reason NativeLibc.Imports.cs gives, which applies here unchanged: errno is
// load-bearing (a timeline wait that returns -1 with ETIME timed out; any other errno is a real
// failure worth naming), and under DisableRuntimeMarshalling [LibraryImport] is the only form that
// captures errno. ClangSharp cannot emit it, and a P/Invoke's attributes live on its one declaration,
// so the hand-written half owns the whole declaration. The flag values these calls take
// (DRM_SYNCOBJ_*, DRM_CAP_SYNCOBJ_TIMELINE) and the errno values they are read against (ETIME, EINTR)
// are generated, by the generator's libdrm pass, into the other half of this class.
//
// Signatures are libdrm's xf86drm.h, verbatim in meaning: int fd is the DRM device, handles are
// uint32_t, points uint64_t, and timeout_nsec is an absolute CLOCK_MONOTONIC deadline.
//
// Resolved to libdrm.so.2 (then libdrm.so) by the soname-first resolver in AssemblyInfo.cs.
#pragma warning disable CA1707 // Identifiers should not contain underscores (matches generated style)

using System.Runtime.InteropServices;

namespace PipeWire.NET.Interop;

internal static partial class NativeLibdrm
{
    /// <summary><c>drmGetCap</c>: asks a device's driver whether it has a capability, such as
    /// <c>DRM_CAP_SYNCOBJ_TIMELINE</c>.</summary>
    /// <safety><paramref name="value"/> can be written.</safety>
    [LibraryImport("libdrm", EntryPoint = "drmGetCap", SetLastError = true)]
    internal static unsafe partial int drmGetCap(int fd, ulong capability, ulong* value);

    /// <summary><c>drmSyncobjCreate</c>: a new timeline on <paramref name="fd"/>.</summary>
    /// <safety><paramref name="handle"/> can be written.</safety>
    [LibraryImport("libdrm", EntryPoint = "drmSyncobjCreate", SetLastError = true)]
    internal static unsafe partial int drmSyncobjCreate(int fd, uint flags, uint* handle);

    /// <summary><c>drmSyncobjDestroy</c>. No <c>SetLastError</c>: a teardown path, where the errno is
    /// not actionable, for the same reason <c>close</c> has none.</summary>
    /// <safety>The caller owns the handle and does not use it again.</safety>
    [LibraryImport("libdrm", EntryPoint = "drmSyncobjDestroy")]
    internal static unsafe partial int drmSyncobjDestroy(int fd, uint handle);

    /// <summary><c>drmSyncobjHandleToFD</c>: exports a handle as a descriptor for another process.</summary>
    /// <safety><paramref name="objFd"/> can be written; the caller owns the descriptor it gets.</safety>
    [LibraryImport("libdrm", EntryPoint = "drmSyncobjHandleToFD", SetLastError = true)]
    internal static unsafe partial int drmSyncobjHandleToFD(int fd, uint handle, int* objFd);

    /// <summary><c>drmSyncobjFDToHandle</c>: imports a syncobj descriptor as a handle on <paramref name="fd"/>.</summary>
    /// <safety><paramref name="handle"/> can be written; the descriptor stays the caller's.</safety>
    [LibraryImport("libdrm", EntryPoint = "drmSyncobjFDToHandle", SetLastError = true)]
    internal static unsafe partial int drmSyncobjFDToHandle(int fd, int objFd, uint* handle);

    /// <summary><c>drmSyncobjTimelineSignal</c>: signals points on timelines from the CPU.</summary>
    /// <safety><paramref name="handles"/> and <paramref name="points"/> have <paramref name="handleCount"/> entries each.</safety>
    [LibraryImport("libdrm", EntryPoint = "drmSyncobjTimelineSignal", SetLastError = true)]
    internal static unsafe partial int drmSyncobjTimelineSignal(
        int fd,
        uint* handles,
        ulong* points,
        uint handleCount
    );

    /// <summary><c>drmSyncobjTimelineWait</c>: waits for points, up to an absolute deadline.</summary>
    /// <safety><paramref name="handles"/> and <paramref name="points"/> have <paramref name="numHandles"/> entries each, and <paramref name="firstSignaled"/> is null or can be written.</safety>
    [LibraryImport("libdrm", EntryPoint = "drmSyncobjTimelineWait", SetLastError = true)]
    internal static unsafe partial int drmSyncobjTimelineWait(
        int fd,
        uint* handles,
        ulong* points,
        uint numHandles,
        long timeoutNsec,
        uint flags,
        uint* firstSignaled
    );
}
