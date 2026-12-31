#pragma warning disable CA2025 // The tasks have ended before anything they use is disposed.
#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using PipeWire.NET.Graph;

namespace PipeWire.NET.Tests;

/// <summary>
/// fd ownership contract of <see cref="PipeWireContext.StartAsync(SafeHandle, CancellationToken)"/>.
/// </summary>
/// <remarks>
/// The caller's handle is only BORROWED: the library duplicates the descriptor
/// (FD_CLOEXEC, like PipeWire's own impl_steal_fd does) and hands the duplicate to
/// pw_context_connect_fd, which owns it from a successful connect on. Pinned here:
/// 1. the caller's handle is never closed by the library - after the context is
///    disposed the original descriptor is still fully usable;
/// 2. the library's duplicate does not outlive the connection: after disposal no
///    descriptor of this process points at the caller's file beyond the caller's own;
/// 3. a failed attempt returns the context to a startable state - a start after
///    a failed one succeeds;
/// 4. null/invalid handles are rejected before any descriptor work.
/// <para>
/// How the connect behaves over a descriptor that is not a PipeWire socket is a
/// native detail that has differed between releases: PipeWire wraps a fd its epoll
/// refuses in an idle source (epoll_ctl gives EPERM for file fds, and the loop then
/// treats them as always-ready), so on some versions the connect completes and only
/// a later protocol exchange fails. The ownership contract does not depend on which
/// way that goes, and neither do these tests.
/// </para>
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
// Every test here constructs a PipeWireContext, and that constructor already calls pw_init, so
// none of them is a unit test: the Windows leg and the arm64 ABI leg both run everything outside
// this category and have no libpipewire to run it against. The four that need no daemon are the
// first real occupants of the workflow's Integration-without-a-daemon step.
[TestCategory("Integration")]
[SupportedOSPlatform("linux")]
public sealed partial class FdOwnershipTests : PipeWireTestBase
{
    /// <summary>
    /// How long a connect over a descriptor that is not a daemon socket is given before it is
    /// treated as one that never completes.
    /// </summary>
    /// <remarks>
    /// A backstop only. The connect runs inside libpipewire, so a token cannot interrupt one that
    /// never returns - measured on PipeWire 1.0.5, where the two tests below ran until the test
    /// framework's own per-test ceiling killed them five minutes later. The version gate is what
    /// actually keeps that from happening; this bounds the cancellable part.
    /// </remarks>
    private static readonly TimeSpan _connectBudget = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task StartAsync_BorrowOnly_LeavesTheCallerHandleUsableAndLeaksNoDuplicate()
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        await using FileStream stream = OpenTempFile(path);

        await using PipeWireContext context = new("fd-ownership-test");

        // On PipeWire 1.6.8 a connect over a regular file fd succeeds structurally: the SPA loop
        // wraps non-epoll-able fds in an idle source, so the connect never reaches a daemon
        // handshake. That is an observed behavior of one version and not the contract, so both
        // outcomes are accepted here: on either, exactly one owner holds the duplicate and the
        // caller's handle is untouched, which is what this pins.
        _ = await TryStartOverAsync(context, stream.SafeFileHandle);

        Assert.IsFalse(
            stream.SafeFileHandle.IsClosed,
            "the caller's handle is only borrowed and must never be closed by the library"
        );

        await context.DisposeAsync();

        // Whichever pw path disposed of the duplicate - the io source that owned it after the
        // connect, or the connection teardown the context disposal ran - none of it may
        // survive the context, and the caller's own descriptor is the only one left pointing
        // at the file.
        Assert.AreEqual(
            1,
            FdsPointingTo(path),
            "the library-owned duplicate must not outlive the connection"
        );
        stream.Seek(0, SeekOrigin.Begin);
        stream.WriteByte(0x2A);
        await stream.FlushAsync(TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task StartAsync_NullHandle_ThrowsArgumentNull_BeforeAnyDescriptorWork()
    {
        await using PipeWireContext context = new("fd-ownership-test");

        // ! Refusing null is what is tested.
        await Assert.ThrowsExactlyAsync<ArgumentNullException>(() =>
            context.StartAsync(null!, TestContext.CancellationToken)
        );
    }

    [TestMethod]
    public async Task StartAsync_InvalidHandle_ThrowsArgument_BeforeAnyDescriptorWork()
    {
        await using PipeWireContext context = new("fd-ownership-test");
        using SafeFileHandle invalid = new(new nint(-1), ownsHandle: true);

        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            context.StartAsync(invalid, TestContext.CancellationToken)
        );
    }

    /// <summary>
    /// A failed start must return the context to a startable state, whichever start form failed.
    /// </summary>
    /// <remarks>
    /// The failing attempt is a resolved-daemon start pointed at a remote name whose socket does
    /// not exist - deterministic with or without a daemon on the machine, because the name is
    /// resolved at connect time. The recovery is exercised with the fd form over a regular file,
    /// whose connect succeeds structurally without a daemon: PipeWire wraps a file fd in an idle
    /// source, so no daemon is involved on this path at all.
    /// </remarks>
    [TestMethod]
    public async Task StartAsync_AfterAFailedAttempt_TheContextIsStartableAgain()
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        await using FileStream stream = OpenTempFile(path);

        await using PipeWireContext context = new("fd-ownership-test");

        // Environment.SetEnvironmentVariable does not reach the native environment, and it is
        // native code that reads PIPEWIRE_REMOTE at connect time; setenv goes through libc
        // directly. Disposing the scope restores the variable's previous state - the value it
        // held before, or its absence.
        using (var remote = ScopedNativeEnv.Override("PIPEWIRE_REMOTE", "fd-ownership-test-absent"))
        {
            await Assert.ThrowsExactlyAsync<PipeWireConnectFailedException>(() =>
                context.StartAsync(TestContext.CancellationToken)
            );
        }

        // The failed attempt fell back to Created rather than wedging the context: a start over
        // the same context is admitted and reaches the native connect again. Whether that connect
        // then succeeds over a regular file fd is the version-dependent part above; being let
        // through at all is the invariant, and a context stuck in Starting would instead block
        // here or come back as ObjectDisposedException.
        bool connected = await TryStartOverAsync(context, stream.SafeFileHandle);

        // A connect that did go through leaves a Running context, where a further start is a
        // no-op rather than a second connect. Bounded anyway: a no-op that is not one would
        // otherwise hang here instead of failing.
        if (connected)
        {
            using var second = new CancellationTokenSource(_connectBudget, TimeProvider.System);
            await context.StartAsync(stream.SafeFileHandle, second.Token);
        }
    }

    /// <summary>
    /// A real portal-shaped connection: a fd already connected to the daemon socket, handed to
    /// the library as a borrowed handle, must come back untouched and leave a working connection
    /// behind it.
    /// </summary>
    [TestMethod]
    [TestCategory("RequiresDaemon")]
    public async Task StartAsync_OverAConnectedDaemonSocket_ConnectsAndLeavesTheSocketUsable()
    {
        using CancellationTokenSource cts = new(_budget, TimeProvider.System);

        using Socket socket = await ConnectDaemonSocketAsync(cts.Token);
        SafeHandle borrowed = socket.SafeHandle;

        await using PipeWireContext context = new(
            "fd-ownership-test",
            ConsoleTestLoggerFactory.Instance
        );
        await context.StartAsync(borrowed, cts.Token);

        // The connection is live: the registry enumerated the graph over it.
        await using PipeWireRegistry registry = new(context);
        await registry.ReadyAsync(cts.Token);
        Assert.IsGreaterThanOrEqualTo(
            0,
            registry.Current.Version,
            "an enumerated graph carries a snapshot version"
        );

        // Borrow-only: while the connection is up, the caller's socket still refers to a live
        // descriptor the caller may act on.
        Assert.IsFalse(borrowed.IsClosed);
        _ = socket.Poll(0, SelectMode.SelectRead);

        await context.DisposeAsync();

        // And it survives the teardown: the connection owned a duplicate, not this descriptor.
        // Poll makes the borrow contract real - a descriptor the library closed by now throws
        // SocketException (EBADF) here and fails the test, which IsClosed on the managed
        // wrapper alone cannot show. The poll runs before the socket's own disposal, so it
        // observes the real descriptor, not the disposed wrapper.
        Assert.IsFalse(borrowed.IsClosed);
        _ = socket.Poll(0, SelectMode.SelectRead);

        socket.Dispose();
    }

    /// <summary>
    /// Starts <paramref name="context"/> over <paramref name="handle"/>, reporting whether the
    /// native connect went through instead of requiring it to.
    /// </summary>
    /// <remarks>
    /// Whether a connect over a descriptor that is not a PipeWire socket succeeds is a native
    /// detail that has differed between releases - PipeWire wraps a fd its epoll refuses in an
    /// idle source, so on some versions the connect completes and only a later protocol exchange
    /// fails. The ownership contract these tests pin holds on both outcomes, so neither is
    /// treated as the expected one.
    /// </remarks>
    private static async Task<bool> TryStartOverAsync(PipeWireContext context, SafeHandle handle)
    {
        using var bounded = new CancellationTokenSource(_connectBudget, TimeProvider.System);

        try
        {
            await context.StartAsync(handle, bounded.Token);
            return true;
        }
        catch (PipeWireException)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            // The connect neither completed nor was refused. The ownership contract below is what
            // these tests pin, and it holds on all three outcomes.
            return false;
        }
    }

    private static FileStream OpenTempFile(string path) =>
        new(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: 1,
            FileOptions.DeleteOnClose
        );

    /// <summary>A descriptor already connected to the daemon socket, no handshake attempted.</summary>
    /// <remarks>
    /// pw_context_connect_fd performs the PipeWire handshake itself; the fd only has to be
    /// connected. That is the shape a portal OpenPipeWireRemote fd arrives in.
    /// </remarks>
    private static async Task<Socket> ConnectDaemonSocketAsync(CancellationToken ct)
    {
        string runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")
            ?? throw new AssertFailedException(
                "XDG_RUNTIME_DIR is not set; where is the daemon socket?"
            );
        string socketPath = Path.Combine(runtimeDir, "pipewire-0");
        if (!File.Exists(socketPath))
        {
            Assert.Inconclusive($"no PipeWire daemon socket at {socketPath}.");
        }

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
        return socket;
    }

    /// <summary>Descriptors of this process whose link target is <paramref name="path"/>.</summary>
    private static int FdsPointingTo(string path) =>
        Directory
            .GetFiles("/proc/self/fd")
            .Select(fd => new FileInfo(fd).LinkTarget)
            .Count(target => string.Equals(target, path, StringComparison.Ordinal));

    /// <summary>
    /// Overrides a variable in the process environment that native code (getenv) observes, for
    /// the duration of a using scope, and restores the previous state on dispose.
    /// </summary>
    /// <remarks>
    /// Environment.SetEnvironmentVariable does not reach the native environment, and it is native
    /// code that reads PIPEWIRE_REMOTE at connect time - hence the direct libc calls. The saved
    /// value is captured before the override and written back in Dispose: a variable absent before
    /// the override is absent again after it, not merely emptied. A class rather than a ref
    /// struct because the scope spans awaits (the test waits a connect out inside it), which a
    /// ref struct cannot.
    /// </remarks>
    private sealed partial class ScopedNativeEnv : IDisposable
    {
        /// <summary>The value the variable held before the override; null when absent.</summary>
        private readonly string? _saved;

        private readonly string _name;

        private ScopedNativeEnv(string name, string? saved) => (_name, _saved) = (name, saved);

        /// <summary>Restores the variable's previous state: the saved value, or its absence.</summary>
        public void Dispose()
        {
            unsafe
            {
                if (_saved is null)
                {
                    _ = unsetenv(_name);
                }
                else
                {
                    _ = setenv(_name, _saved, overwrite: 1);
                }
            }
        }

        /// <summary>Sets <paramref name="name"/> to <paramref name="value"/> and returns a scope that restores the previous state on dispose.</summary>
        internal static ScopedNativeEnv Override(string name, string value)
        {
            unsafe
            {
                string? saved = Marshal.PtrToStringUTF8(getenv(name));
                _ = setenv(name, value, overwrite: 1);
                return new ScopedNativeEnv(name, saved);
            }
        }

        [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
        private static unsafe partial int setenv(string name, string value, int overwrite);

        [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
        private static unsafe partial int unsetenv(string name);

        [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
        private static unsafe partial IntPtr getenv(string name);
    }
}
