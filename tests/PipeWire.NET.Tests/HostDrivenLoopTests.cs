#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;

namespace PipeWire.NET.Tests;

/// <summary>
/// Driving the loop from the application's own thread, the way upstream's <c>gmain</c> example
/// drives it from glib's main loop.
/// </summary>
/// <remarks>
/// <para>
/// The point is where callbacks run. By default this library owns a thread and events arrive on it,
/// so anything touching UI state has to marshal. A host that drives the loop itself gets the events
/// on its own thread instead - for a GTK application that is <c>g_unix_fd_add</c> over
/// <see cref="PipeWireHostLoop.Descriptor"/>, and the view model updates without a hop.
/// </para>
/// <para>
/// What makes it work rather than deadlock is that PipeWire's loop mutex is recursive: the driving
/// thread is also the callback thread, and every method in this library takes that lock, so a
/// callback re-entering the API would otherwise block on itself.
/// </para>
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed partial class HostDrivenLoopTests
{
    private const short PollIn = 0x001;

    /// <summary>
    /// A host that polls the loop descriptor and iterates gets the graph, on its own thread.
    /// </summary>
    /// <remarks>
    /// Everything here happens on the calling thread: no PipeWire thread is started at all. The
    /// registry filling up is the proof - those are daemon events, dispatched only because this
    /// thread pumped the loop, and the thread id check is what distinguishes that from a background
    /// thread having quietly done the work.
    /// </remarks>
    [TestMethod]
    public async Task AHostThatPumpsTheLoop_ReceivesEventsOnItsOwnThread()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45), TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-hostloop",
            ConsoleTestLoggerFactory.Instance
        )
        {
            DriveExternally = true,
        };

        await ctx.StartAsync(cts.Token);

        PipeWireHostLoop? loop = ctx.HostLoop;
        Assert.IsNotNull(loop);
        int fd = loop.Descriptor;
        Assert.IsGreaterThanOrEqualTo(0, fd, "the context exposed no loop descriptor to poll");

        loop.Enter();
        try
        {
            await using var reg = new PipeWireRegistry(ctx);

            int drivingThread = Environment.CurrentManagedThreadId;
            var callbackThreads = new HashSet<int>();
            reg.GraphChanged += (_, _) => callbackThreads.Add(Environment.CurrentManagedThreadId);

            // The host's loop: wait on the descriptor, dispatch what is ready. Nothing else is
            // running, so if this stops pumping, nothing arrives.
            int iterations = 0;
            PipeWireGraphSnapshot graph = reg.Current;

            unsafe
            {
                for (int i = 0; i < 600 && !graph.Nodes.Any(); i++)
                {
                    var pfd = new PollFd { Fd = fd, Events = PollIn };
                    if (Poll(ref pfd, 1, 50) > 0 && (pfd.Revents & PollIn) != 0)
                    {
                        loop.Dispatch();

                        iterations++;
                    }

                    graph = reg.Current;
                    cts.Token.ThrowIfCancellationRequested();
                }
            }

            Assert.IsGreaterThan(
                0,
                iterations,
                "the loop descriptor never signalled, so nothing was pumped"
            );

            Assert.IsTrue(
                graph.Nodes.Any(),
                "the graph never filled, so the host's pumping delivered no daemon events"
            );

            // The whole point: the events arrived on the thread that pumped, not a PipeWire one.
            Assert.IsNotEmpty(callbackThreads, "no graph change was observed at all");

            Assert.AreSequenceEqual(
                [drivingThread],
                [.. callbackThreads],
                Microsoft.VisualStudio.TestTools.UnitTesting.SequenceOrder.InAnyOrder,
                "events were dispatched on a thread other than the one driving the loop, so a UI "
                    + "host would still have to marshal"
            );
        }
        finally
        {
            loop.Leave();
        }
    }

    /// <summary>A context with its own thread offers no loop to drive: two threads on one loop would race.</summary>
    [TestMethod]
    public void AContextWithItsOwnThread_HasNoHostLoop()
    {
        using var ctx = new PipeWireContext(
            "pwnet-hostloop-none",
            ConsoleTestLoggerFactory.Instance
        );

        Assert.IsFalse(ctx.DriveExternally);
        Assert.IsNull(ctx.HostLoop);
    }

    /// <summary>A handler runs inside the dispatch, so disposing the context there would free the loop under it.</summary>
    [TestMethod]
    public async Task DisposingTheContext_InAHandlerOfADispatch_IsRefused()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45), TimeProvider.System);
        await using var ctx = new PipeWireContext(
            "pwnet-hostloop-dispose",
            ConsoleTestLoggerFactory.Instance
        )
        {
            DriveExternally = true,
        };
        await ctx.StartAsync(cts.Token);
        PipeWireHostLoop? loop = ctx.HostLoop;
        Assert.IsNotNull(loop);

        loop.Enter();
        try
        {
            await using var registry = new PipeWireRegistry(ctx);
            Exception? refused = null;
            registry.GraphChanged += (_, _) =>
            {
                try
                {
#pragma warning disable MA0045 // The handler is the loop's own call, which is what is tested.
                    ctx.Dispose();
#pragma warning restore MA0045
                }
                catch (InvalidOperationException ex)
                {
                    refused = ex;
                }
            };

            for (int i = 0; i < 100; i++)
            {
                loop.Dispatch(TimeSpan.FromMilliseconds(100));
                if (Volatile.Read(ref refused) is not null)
                {
                    break;
                }
            }

            Assert.IsNotNull(refused, "the context let itself be disposed by its own loop");
            Assert.IsFalse(ctx.IsDisposed);
        }
        finally
        {
            loop.Leave();
        }
    }

    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static unsafe partial int Poll(ref PollFd fds, nuint nfds, int timeout);

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }
}
