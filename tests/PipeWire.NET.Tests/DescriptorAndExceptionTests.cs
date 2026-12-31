#pragma warning disable CA2025 // The tasks have ended before anything they use is disposed.
#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
#pragma warning disable RS0030 // Every exception type is constructed the way a caller may, whichever types there are.
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using PipeWire.NET.Interop;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>
/// The descriptor plumbing and the exception taxonomy: what a caller catches, and what a
/// duplicated descriptor is.
/// </summary>
[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed partial class DescriptorAndExceptionTests : PipeWireTestBase
{
    private const int FGetFd = 1;
    private const int FdCloexec = 1;

    /// <summary>
    /// The duplicate must not survive an exec. Checked against the kernel rather than against the
    /// flag we passed, because the flag being wrong is the failure.
    /// </summary>
    [TestMethod]
    public void ADuplicatedPlaneDescriptor_CarriesCloseOnExec()
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        File.WriteAllText(path, "x");
        try
        {
            using SafeFileHandle file = File.OpenHandle(path);
            var plane = new VideoPlane(
                (int)file.DangerousGetHandle(),
                Offset: 0,
                Stride: 4,
                Size: 1
            );

            using SafeFileHandle copy = plane.DuplicateFd();

            unsafe
            {
                int flags = Fcntl((int)copy.DangerousGetHandle(), FGetFd);
                Assert.IsGreaterThanOrEqualTo(0, flags, "F_GETFD failed on the duplicate");
                Assert.AreEqual(
                    FdCloexec,
                    flags & FdCloexec,
                    "the duplicate would be inherited across exec"
                );
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void EveryExceptionInTheTaxonomy_IsCaughtAsThePipeWireBase()
    {
        PipeWireException[] all =
        [
            new PipeWireConnectFailedException("pw_context_connect", -2),
            new PipeWireConnectionClosedException("request", -32, 0, "connection error"),
            new PipeWireRequestRefusedException("create", -13, 7, "refused"),
            new PipeWireInteropException("pw_core_sync", -12),
        ];

        foreach (PipeWireException e in all)
        {
            Assert.IsInstanceOfType<PipeWireException>(
                e,
                $"{e.GetType().Name} is outside the hierarchy"
            );
        }

        Assert.IsInstanceOfType<PipeWireConnectionException>(all[0]);
        Assert.IsInstanceOfType<PipeWireConnectionException>(all[1]);
        Assert.IsNotInstanceOfType<PipeWireConnectionException>(
            all[2],
            "a refusal is not a connection failure"
        );
        Assert.IsNotInstanceOfType<PipeWireConnectionException>(
            all[3],
            "a local call is not a connection failure"
        );
    }

    [TestMethod]
    public void EachExceptionKind_CarriesTheOperationCodeObjectAndMessage()
    {
        var refused = new PipeWireRequestRefusedException("create", -13, 7, "no permission");

        Assert.AreEqual("create", refused.Operation);
        Assert.AreEqual(-13, refused.Result);
        Assert.AreEqual(7u, refused.ObjectId);
        Assert.AreEqual("no permission", refused.DaemonMessage);
        Assert.IsTrue(refused.IsPermissionDenied);
        Assert.Contains("EACCES", refused.Message);
        Assert.Contains("object 7", refused.Message);
        Assert.Contains("no permission", refused.Message);

        var closed = new PipeWireConnectionClosedException("request", -32, 0, "connection error");
        Assert.IsTrue(closed.IsDisconnected);
        Assert.IsFalse(closed.IsPermissionDenied);

        var local = new PipeWireInteropException("pw_context_new", -12);
        Assert.AreEqual(-12, local.Result);
        Assert.IsNull(local.ObjectId);
        Assert.IsNull(local.DaemonMessage);
        Assert.Contains("ENOMEM", local.Message);
    }

    /// <summary>
    /// Every type carries the standard shapes, so a caller can rethrow or wrap one the way it
    /// would any other exception.
    /// </summary>
    [TestMethod]
    public void EveryExceptionKind_OffersTheStandardConstructors()
    {
        var inner = new InvalidOperationException("inner");

        foreach (
            Type type in (Type[])
                [
                    typeof(PipeWireException),
                    typeof(PipeWireConnectionException),
                    typeof(PipeWireConnectFailedException),
                    typeof(PipeWireConnectionClosedException),
                    typeof(PipeWireRequestRefusedException),
                    typeof(PipeWireInteropException),
                ]
        )
        {
            // ! Only Nullable<T> gives null.
            var bare = (PipeWireException)Activator.CreateInstance(type)!;
            Assert.AreEqual("unknown", bare.Operation, type.Name);

            // ! Only Nullable<T> gives null.
            var described = (PipeWireException)Activator.CreateInstance(type, "boom")!;
            Assert.AreEqual("boom", described.Message, type.Name);
            Assert.AreEqual("unknown", described.Operation, type.Name);

            // ! Only Nullable<T> gives null.
            var wrapped = (PipeWireException)Activator.CreateInstance(type, "boom", inner)!;
            Assert.AreSame(inner, wrapped.InnerException, type.Name);
        }
    }

    /// <summary>A borrowed handle is held for the whole call, not just until the first await.</summary>
    [TestMethod]
    public async Task BorrowAsync_HoldsTheHandleUntilTheWorkCompletes()
    {
        using var listening = new Socket(
            AddressFamily.Unix,
            SocketType.Stream,
            ProtocolType.Unspecified
        );
        SafeHandle handle = listening.SafeHandle;

        var released = new TaskCompletionSource();
        bool openDuringAwait = false;

        Task borrow = FdInterop.BorrowAsync(handle, handle, async (first, second) =>
        {
            Assert.AreEqual(first, second);
            await released.Task.ConfigureAwait(false);
            unsafe
            {
                openDuringAwait = Fcntl(first, FGetFd) >= 0;
            }
        });

        released.SetResult();
        await borrow;

        Assert.IsTrue(openDuringAwait, "the descriptor was not open for the whole borrow");
    }

    [TestMethod]
    public void Borrow_ReturnsWhatTheWorkProducedAndReleasesAfterwards()
    {
        using var socket = new Socket(
            AddressFamily.Unix,
            SocketType.Stream,
            ProtocolType.Unspecified
        );

        int seen = FdInterop.Borrow(socket.SafeHandle, fd => fd);

        Assert.AreEqual((int)socket.SafeHandle.DangerousGetHandle(), seen);
        Assert.IsFalse(socket.SafeHandle.IsClosed, "the borrow must not close what it borrowed");
    }

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static unsafe partial int Fcntl(int fd, int cmd);
}
