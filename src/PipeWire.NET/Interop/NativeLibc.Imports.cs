#pragma warning disable SA1300 // The C functions keep their own names.
#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
// Hand-maintained half of the generated `NativeLibc` partial class: the C library entry points
// this library calls directly.
//
// generate/Generate.cs wipes generated/ on every run, so anything hand-written lives here. The
// class is the same one the generator's libc pass emits, so a caller sees these alongside the generated
// errno values and the generated PosixPollFd without knowing which half declared what.
//
// Why these are not generated (the EINTR they retry on is, from asm-generic/errno-base.h): this
// assembly sets DisableRuntimeMarshalling, and errno is load-bearing - Descriptors.SignalEventfd
// and WaitEventfd retry on EINTR by reading Marshal.GetLastPInvokeError() straight after the call.
// ClangSharp can spell that two ways and both are wrong here:
//   - SetLastError = true on a DllImport is CA1420: it requires runtime marshalling.
//   - --generate setslastsystemerror-attribute emits ClangSharp's own internal
//     [SetsLastSystemError], which is [Conditional("DEBUG")] - a marker with no runtime effect -
//     and it suppresses SetLastError, so errno would never be captured at all.
// It cannot emit [LibraryImport], which is the only form that both works under
// DisableRuntimeMarshalling and captures errno. A P/Invoke declaration also carries its
// attributes on the single method declaration, so this cannot be a generated signature that a
// partial decorates afterwards - the hand-written half has to own the whole declaration.
#pragma warning disable CA1707 // Identifiers should not contain underscores (matches generated style)

using System.Runtime.InteropServices;

namespace PipeWire.NET.Interop;

internal static partial class NativeLibc
{
    /// <summary><c>fcntl(2)</c>. Used with <c>F_DUPFD_CLOEXEC</c> to duplicate a descriptor.</summary>
    /// <safety>The command is one whose argument is a number, never a pointer.</safety>
    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    internal static unsafe partial int fcntl(int fd, int cmd, int arg);

    /// <summary><c>getsockopt(2)</c>, for asking whether a descriptor is a listening socket.</summary>
    /// <safety><paramref name="optval"/> has room for the size in <paramref name="optlen"/>, and both can be written.</safety>
    [LibraryImport("libc", EntryPoint = "getsockopt", SetLastError = true)]
    internal static unsafe partial int getsockopt(
        int fd,
        int level,
        int optname,
        int* optval,
        int* optlen
    );

    /// <summary><c>eventfd(2)</c>, the counter behind an explicit-sync timeline.</summary>
    /// <safety>Takes numbers only; the caller owns the descriptor it gets.</safety>
    [LibraryImport("libc", EntryPoint = "eventfd", SetLastError = true)]
    internal static unsafe partial int eventfd(uint initval, int flags);

    /// <summary>
    /// <c>poll(2)</c>, so an eventfd timeline can be waited on with a deadline, like a syncobj one.
    /// <paramref name="nfds"/> is <c>nfds_t</c>, an unsigned long.
    /// </summary>
    /// <safety><paramref name="fds"/> points to <paramref name="nfds"/> entries that can be written.</safety>
    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    internal static unsafe partial int poll(PosixPollFd* fds, nuint nfds, int timeout);

    /// <summary><c>read(2)</c>. Returns a negative value on failure, with errno set.</summary>
    /// <safety><paramref name="buf"/> has room for <paramref name="count"/> bytes.</safety>
    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    internal static unsafe partial nint read(int fd, void* buf, nuint count);

    /// <summary><c>write(2)</c>. Returns a negative value on failure, with errno set.</summary>
    /// <safety><paramref name="buf"/> has <paramref name="count"/> bytes to read.</safety>
    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    internal static unsafe partial nint write(int fd, void* buf, nuint count);

    /// <summary>
    /// <c>close(2)</c>. No <c>SetLastError</c>: every caller here closes on a teardown path where
    /// the errno is not actionable, and retrying a failed close is itself a bug.
    /// </summary>
    /// <safety>The caller owns the descriptor and does not use it again: its number goes to the next file that is opened.</safety>
    [LibraryImport("libc", EntryPoint = "close")]
    internal static unsafe partial int close(int fd);

    /// <summary><c>memfd_create(2)</c>: anonymous memory with a descriptor another process can map.</summary>
    /// <safety>Takes a copy of the name; the caller owns the descriptor it gets.</safety>
    [LibraryImport(
        "libc",
        EntryPoint = "memfd_create",
        StringMarshalling = StringMarshalling.Utf8,
        SetLastError = true
    )]
    internal static unsafe partial int memfd_create(string name, uint flags);

    /// <summary><c>ftruncate(2)</c>.</summary>
    /// <safety>Nothing reads a mapping of the file beyond the new length.</safety>
    [LibraryImport("libc", EntryPoint = "ftruncate", SetLastError = true)]
    internal static unsafe partial int ftruncate(int fd, long length);

    /// <summary><c>mmap(2)</c>.</summary>
    /// <safety>The caller keeps within the length it asked for, and unmaps it once.</safety>
    [LibraryImport("libc", EntryPoint = "mmap", SetLastError = true)]
    internal static unsafe partial void* mmap(
        void* address,
        nuint length,
        int protection,
        int flags,
        int fd,
        long offset
    );

    /// <summary><c>munmap(2)</c>.</summary>
    /// <safety>The range came from <see cref="mmap"/>, and nothing points into it any more.</safety>
    [LibraryImport("libc", EntryPoint = "munmap", SetLastError = true)]
    internal static unsafe partial int munmap(void* address, nuint length);
}
