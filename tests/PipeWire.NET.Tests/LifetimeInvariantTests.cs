using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// The invariants the ownership chain and the publish pipeline are supposed to guarantee, tested as
/// contracts rather than assumed from the design.
/// </summary>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class LifetimeInvariantTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(20);

    /// <summary>
    /// A context takes its nodes out of the graph even when the application forgot to dispose a stream. Left there, they
    /// belong to a client that never answers again, and the session manager waits for it.
    /// </summary>
    [TestMethod]
    public async Task DisposingAContext_WithAStreamStillOpen_TakesItsNodeOutOfTheGraph()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using var watcher = new PipeWireContext(
            "pwnet-hangup-watch",
            ConsoleTestLoggerFactory.Instance
        );
        await watcher.StartAsync(cts.Token);
        await using var registry = new PipeWireRegistry(watcher);

        var ctx = new PipeWireContext("pwnet-hangup", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(cts.Token);
        var forgotten = new PipeWireAudioCapture(ctx, "pwnet-hangup-node");
        forgotten.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );
        uint node = await forgotten.WaitForNodeIdAsync(cts.Token);
        _ = await registry.WaitUntilAsync(g => g.GetNode(node) is not null, cts.Token);

        await ctx.DisposeAsync();

        _ = await registry.WaitUntilAsync(g => g.GetNode(node) is null, cts.Token);

        // The stream still disposes cleanly after its connection.
        await forgotten.DisposeAsync();
    }

    [TestMethod]
    public async Task TheSnapshotVersionNeverGoesBackwards_AcrossEveryEventPath()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-monotonic",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);
        await using var registry = new PipeWireRegistry(ctx);

        long highest = 0;
        var faults = new List<string>();

        // Every handler runs on the loop thread, so this observes the versions in publish order.
        registry.GraphChanged += (_, snapshot) =>
        {
            if (snapshot.Version <= highest)
            {
                faults.Add(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"version went {highest} -> {snapshot.Version}"
                    )
                );
            }

            highest = snapshot.Version;

            // The invariant that makes publish-before-notify worth having: a handler must never see
            // an event describing a graph that Current does not yet contain.
            if (registry.Current.Version < snapshot.Version)
            {
                faults.Add(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Current is behind the event: {registry.Current.Version} < {snapshot.Version}"
                    )
                );
            }
        };

        await registry.ReadyAsync(cts.Token);

        PipeWireNode sink = await registry.CreateVirtualSinkAsync(
            "Monotonic",
            new() { Name = "pwnet_monotonic_sink" },
            cts.Token
        );
        PipeWireNode source = await registry.CreateVirtualSinkAsync(
            "MonotonicSrc",
            new() { Name = "pwnet_monotonic_src" },
            cts.Token
        );

        await registry.DestroyAsync(source.Id, cts.Token);
        await registry.DestroyAsync(sink.Id, cts.Token);

        Assert.IsEmpty(faults, string.Join("; ", faults));
        Assert.IsGreaterThan(0, highest, "nothing was published, so nothing was actually checked");
    }

    [TestMethod]
    public async Task ACreationWaiterCannotMissItsGlobal_HoweverTheEventsInterleave()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        // The race is between the bound event registering a waiter and OnGlobal completing it. It
        // has no deterministic trigger from outside, so it is provoked by creating repeatedly and
        // concurrently: a miss shows up as a creation that never returns, which the budget catches.
        await using var ctx = new PipeWireContext(
            "pwnet-waiter",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);
        await using var registry = new PipeWireRegistry(ctx);

        for (int round = 0; round < 3; round++)
        {
            Task<PipeWireNode>[] creations =
            [
                .. Enumerable
                    .Range(0, 6)
                    .Select(i =>
                        registry.CreateVirtualSinkAsync(
                            string.Create(CultureInfo.InvariantCulture, $"Waiter{round}_{i}"),
                            new()
                            {
                                Name = string.Create(
                                    CultureInfo.InvariantCulture,
                                    $"pwnet_waiter_{round}_{i}"
                                ),
                            },
                            cts.Token
                        )
                    ),
            ];

            PipeWireNode[] created = await Task.WhenAll(creations);

            foreach (PipeWireNode node in created)
            {
                Assert.IsNotNull(
                    registry.Current.GetNode(node.Id),
                    $"node {node.Id} was reported created but is not in the graph"
                );
                await registry.DestroyAsync(node.Id, cts.Token);
            }
        }
    }

    [TestMethod]
    public async Task DisposingTheContextFirst_LeavesBoundControlsSafeToDispose()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        var ctx = new PipeWireContext("pwnet-order", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(cts.Token);
        var registry = new PipeWireRegistry(ctx);
        await registry.ReadyAsync(cts.Token);

        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "Order",
            new() { Name = "pwnet_order_sink" },
            cts.Token
        );

        PipeWireNodeProxy control = await registry.BindAsync(node, cts.Token);

        // Deliberately the wrong order. The handle chain is what makes this survive: the bound proxy
        // holds the core, which holds the context, which holds the loop, so none of them can have
        // been freed while the control is still alive.
        await ctx.DisposeAsync();
        await control.DisposeAsync();
        await registry.DisposeAsync();
    }

    [TestMethod]
    public async Task DisposingTheContextConcurrentlyWithTeardown_DoesNotThrowOutOfDispose()
    {
        // Its own budget: eight rounds need more than 20s.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60), TimeProvider.System);

        // The window this targets: a teardown path checks the context is alive, then takes the loop
        // lock, and disposing between the two must not throw out of a Dispose.
        for (int round = 0; round < 8; round++)
        {
            // Per-round token: a cancellation from a torn-down context propagates as an
            // ObjectDisposedException once the in-flight creation hooks the shutdown token.
            using var roundCts = new CancellationTokenSource(
                TimeSpan.FromSeconds(10),
                TimeProvider.System
            );
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                cts.Token,
                roundCts.Token
            );

            var ctx = new PipeWireContext(
                string.Create(CultureInfo.InvariantCulture, $"pwnet-teardown-{round}"),
                ConsoleTestLoggerFactory.Instance
            );
            await ctx.StartAsync(linkedCts.Token);
            var registry = new PipeWireRegistry(ctx);

            var creating = Task.Run(
                async () =>
                {
                    try
                    {
                        PipeWireNode node = await registry.CreateVirtualSinkAsync(
                            string.Create(CultureInfo.InvariantCulture, $"Teardown{round}"),
                            new()
                            {
                                Name = string.Create(
                                    CultureInfo.InvariantCulture,
                                    $"pwnet_teardown_{round}"
                                ),
                            },
                            linkedCts.Token
                        );
                        await registry.DestroyAsync(node.Id, linkedCts.Token);
                    }
                    catch (ObjectDisposedException) { }
                    catch (Exception e) when (e is InvalidOperationException or PipeWireException)
                    { }
                    catch (OperationCanceledException) { }
                },
                linkedCts.Token
            );

            var disposing = Task.Run(async () => await ctx.DisposeAsync(), linkedCts.Token);

            await Task.WhenAll(creating, disposing);
            await registry.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task DisposingTheContextWithACreationInFlight_FailsTheCreationFast()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        var ctx = new PipeWireContext(
            "pwnet-disposing-inflight",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);
        var registry = new PipeWireRegistry(ctx);
        await registry.ReadyAsync(cts.Token);

        // No delay: the creation needs a full daemon round trip while disposal only needs to
        // signal, so disposal wins and the shutdown hook surfaces ObjectDisposedException to the
        // in-flight wait instead of leaving it parked on a stopped loop.
        Task<PipeWireNode> creation = Task.Run(() =>
            registry.CreateVirtualSinkAsync(
                "Disposing",
                new() { Name = "pwnet_disposing_inflight" },
                cts.Token
            )
        );
        await ctx.DisposeAsync();

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () => await creation);
        await registry.DisposeAsync();
    }

    [TestMethod]
    public async Task StartingADisposedContext_IsRefused()
    {
        // Disposal wins over a start that never happened: there is no loop thread to start and
        // no connection to make, so the call fails at the gate rather than halfway through
        // native setup.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        var ctx = new PipeWireContext("pwnet-deadstart", ConsoleTestLoggerFactory.Instance);
        await ctx.DisposeAsync();

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () =>
            await ctx.StartAsync(cts.Token)
        );
    }

    [TestMethod]
    public async Task AControlLeftToTheFinalizer_ReleasesWithoutAborting()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-finalize",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;

        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "Finalize",
            new() { Name = "pwnet_finalize_sink" },
            cts.Token
        );

        // Bound and dropped without disposing, which is what an application will eventually do by
        // accident. The SafeHandle chain has to hold everything alive until the finalizer runs.
        await BindAndAbandonAsync(registry, node.Id, cts.Token);

        Garbage.CollectAndFinalize();

        // Still usable afterwards: the finalizer must not have taken anything shared with it.
        Assert.IsNotNull(registry.Current.GetNode(node.Id));
        await registry.DestroyAsync(node.Id, cts.Token);
    }

    [TestMethod]
    public async Task DisposingAFilterWhileItsCallbackIsRunning_DoesNotFreeWhatTheCallbackIsUsing()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60), TimeProvider.System);

        // Callback state is freed by the handle after the native object is destroyed, and the loop
        // lock serialises destruction against dispatch.
        for (int round = 0; round < 8; round++)
        {
            await using GraphSession session = await GraphSession.ConnectAsync(
                string.Create(CultureInfo.InvariantCulture, $"pwnet-cb-{round}"),
                cts.Token
            );
            PipeWireContext ctx = session.Context;
            PipeWireRegistry registry = session.Registry;

            long entered = 0;
            long inside = 0;

            var filter = new PipeWireFilter(
                ctx,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"pwnet_cb_{Environment.ProcessId}_{round}"
                )
            )
            {
                ProcessCallback = (f, cycle) =>
                {
                    Interlocked.Increment(ref inside);
                    Interlocked.Increment(ref entered);

                    // Touch state the disposal would free, for as long as the callback is on the stack.
                    foreach (PipeWireFilterPort port in f.Ports)
                    {
                        GC.KeepAlive(((PipeWireAudioPort)port).GetSamples(cycle).Length);
                    }

                    Interlocked.Decrement(ref inside);
                },
            };

            filter.AddAudioPort(SpaDirection.Input, "in");
            filter.AddAudioPort(SpaDirection.Output, "out");
            await filter.ConnectAsync(cancellationToken: cts.Token);

            // Dispose without waiting for quiet: the point is to overlap.
            await filter.DisposeAsync();

            Assert.AreEqual(
                0,
                Interlocked.Read(ref inside),
                "a callback was still running after DisposeAsync returned"
            );

            // And the graph is still usable, which a corrupted listener list would not leave it.
            await registry.ReadyAsync(cts.Token);
            Assert.IsGreaterThan(0, registry.Current.Version);
        }
    }

    /// <summary>
    /// A stream whose node another client destroys reports it, and everything done to it afterwards
    /// is safe: no throw from the calls, no touch of what the daemon took away.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The ordering the stream core's lifetime argument depends on. <c>pw_stream</c>'s own
    /// <c>destroy</c> event only fires from <c>pw_stream_destroy</c>, which this library calls; what
    /// the daemon can do first is destroy the stream's node, which removes the client-node proxy
    /// under a <c>pw_stream</c> that is still alive here. The core does not listen for
    /// <c>destroy</c> because the stream pointer is read through the owner that disposal clears,
    /// and upstream's <c>pw_stream_destroy</c> cleans the hook list itself. This drives exactly that
    /// case and then every call a caller could still make.
    /// </para>
    /// <para>
    /// The context must survive it too: another stream created on it afterwards has to stream.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task AStreamWhoseNodeTheDaemonDestroys_ReportsItAndStaysSafeToUse()
    {
        using var cts = new CancellationTokenSource(_budget * 2, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-destroyed-stream",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);
        await using GraphSession otherSession = await GraphSession.ConnectAsync(
            "pwnet-destroyer",
            cts.Token
        );
        PipeWireRegistry registry = otherSession.Registry;

        var states = new List<PipeWireStreamState>();
        var output = new PipeWireAudioOutput(
            ctx,
            "pwnet-destroyed-stream-src",
            48000,
            1,
            AudioSampleFormat.F32Le
        )
        {
            FillSamples = buffer =>
            {
                buffer.Samples.Clear();
                return buffer.Samples.Length;
            },
        };
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        output.StateChanged += (_, now) =>
        {
            lock (states)
            {
                states.Add(now.Current);
            }

            if (now.Current is PipeWireStreamState.Error or PipeWireStreamState.Unconnected)
            {
                ended.TrySetResult();
            }
        };

        // A sink of our own to play into, rather than whatever the session happens to route to.
        // Auto-connect needs the session manager to find a target, and a headless session has
        // none - the stream is then refused with "no target node available" before it can reach
        // the state this test is about.
        PipeWireNode sink = await registry.CreateVirtualSinkAsync(
            "pwnet destroyed stream sink",
            cancellationToken: cts.Token
        );

        output.Connect(
            PipeWireTarget.Id(sink.Id),
            cancellationToken: TestContext.CancellationToken
        );

        uint nodeId = await output.WaitForNodeIdAsync(cts.Token);
        await output.WaitForStreamingAsync(cts.Token);

        await registry.DestroyAsync(nodeId, cts.Token);

        bool reported = await ended.Task.Within(TimeSpan.FromSeconds(5), cts.Token);

        Assert.IsTrue(reported, "the stream never reported that its node was destroyed");

        // Everything a caller could still do. None of it may throw for the daemon's reason, and
        // none of it may reach the proxy the daemon removed.
        _ = output.UpdateProperties(new Dictionary<string, string> { ["media.name"] = "after" });
        _ = output.TrySetRate(1.0, TestContext.CancellationToken);
        output.DriveInterval = TimeSpan.FromMilliseconds(10);
        _ = output.Queue;
        _ = output.GraphClock;
        await output.DisposeAsync();
        await output.DisposeAsync();

        // And the context it lived on is still usable.
        await using var next = new PipeWireAudioOutput(
            ctx,
            "pwnet-destroyed-stream-next",
            48000,
            1,
            AudioSampleFormat.F32Le
        );
        next.FillSamples = buffer =>
        {
            buffer.Samples.Clear();
            return buffer.Samples.Length;
        };
        // The same explicit target as the first stream: this one is proving the context still
        // works, not that the session manager can find somewhere to route to.
        next.Connect(PipeWireTarget.Id(sink.Id), cancellationToken: TestContext.CancellationToken);
        await next.WaitForStreamingAsync(cts.Token);

        await next.DisposeAsync();
        await registry.DestroyAsync(sink.Id, cts.Token);
    }

    private static async Task BindAndAbandonAsync(
        PipeWireRegistry registry,
        uint nodeId,
        CancellationToken cancellationToken
    )
    {
        // ! The graph held it when this was reached; without it the test fails here.
        PipeWireNodeProxy control = await registry.BindAsync(
            registry.Current.GetNode(nodeId)!,
            cancellationToken
        );
        GC.KeepAlive(control.Id);
    }
}
