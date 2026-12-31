#pragma warning disable CA1031 // Whatever is thrown is what the test reports.
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;

namespace PipeWire.NET.Tests;

/// <summary>
/// Threading behaviour around the single <c>pw_thread_loop</c>: re-entrancy from callbacks, readers
/// racing the writer, and teardown from the wrong thread.
/// </summary>
/// <remarks>
/// Callbacks run on the loop thread while it holds the loop lock. Anything a consumer is allowed to
/// do from a handler therefore has to be safe to do while that lock is held, and these tests pin
/// which operations those are rather than leaving it to be discovered in an application.
/// </remarks>
[ExpectsLibraryError("handler threw")]
[ExpectsLibraryError("stream error")]
[ExpectsLibraryError("ParameterChanged handler")]
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class GraphThreadingTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task ReadingTheGraphFromInsideAHandler_DoesNotDeadlock()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-reentrant",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        // The handler runs on the loop thread with the loop lock held. Reading Current is the
        // single most likely thing a consumer does here, so it must not need the lock at all.
        int readsFromHandler = 0;
        Exception? faulted = null;

        registry.GraphChanged += (_, snapshot) =>
        {
            try
            {
                int nodes = snapshot.Nodes.Length;
                int ports = registry.Current.Ports.Length;
                int forNode = registry.Current.GetPortsForNode(1).Length;
                if (nodes < 0 || ports < 0 || forNode < 0)
                {
                    throw new InvalidOperationException("impossible");
                }

                Interlocked.Increment(ref readsFromHandler);
            }
            catch (Exception ex)
            {
                faulted ??= ex;
            }
        };

        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "RE",
            new() { Name = "pwnet_reentrant" },
            cts.Token
        );
        await registry.WaitUntilAsync(g => g.GetPortsForNode(node.Id).Length == 4, cts.Token);

        Assert.IsNull(faulted, $"reading the graph from a handler threw: {faulted}");
        Assert.IsGreaterThan(0, Volatile.Read(ref readsFromHandler), "no handler ever ran");
    }

    [TestMethod]
    public async Task HandlersRunOnTheLoopThread_NotTheCallersThread()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-threadid",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        int callerThread = Environment.CurrentManagedThreadId;
        var handlerThreads = new ConcurrentBag<int>();

        registry.PortAdded += (_, _) => handlerThreads.Add(Environment.CurrentManagedThreadId);

        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "TI",
            new() { Name = "pwnet_threadid" },
            cts.Token
        );
        await registry.WaitUntilAsync(g => g.GetPortsForNode(node.Id).Length == 4, cts.Token);

        Assert.IsFalse(handlerThreads.IsEmpty, "no PortAdded handler ran");
        Assert.DoesNotContain(
            callerThread,
            handlerThreads,
            "handlers must not run on the caller's thread; consumers marshal off the loop themselves"
        );
        Assert.HasCount(
            1,
            handlerThreads.Distinct(),
            "every callback must arrive on the one loop thread"
        );
    }

    [TestMethod]
    public async Task AThrowingHandler_DoesNotKillTheLoopOrLoseLaterEvents()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-throwing",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        // An exception escaping a reverse P/Invoke aborts the process, so the registry has to
        // swallow it at the boundary. Surviving is necessary but not sufficient: the loop must
        // still deliver everything afterwards.
        int seen = 0;
        registry.PortAdded += (_, _) =>
        {
            Interlocked.Increment(ref seen);
            throw new InvalidOperationException("boom");
        };

        PipeWireNode first = await registry.CreateVirtualSinkAsync(
            "T1",
            new() { Name = "pwnet_throw_1" },
            cts.Token
        );
        await registry.WaitUntilAsync(g => g.GetPortsForNode(first.Id).Length == 4, cts.Token);

        PipeWireNode second = await registry.CreateVirtualSinkAsync(
            "T2",
            new() { Name = "pwnet_throw_2" },
            cts.Token
        );
        PipeWireGraphSnapshot after = await registry.WaitUntilAsync(
            g => g.GetPortsForNode(second.Id).Length == 4,
            cts.Token
        );

        Assert.HasCount(
            4,
            after.GetPortsForNode(second.Id),
            "events after a throwing handler must still be delivered"
        );
        Assert.IsGreaterThanOrEqualTo(
            8,
            Volatile.Read(ref seen),
            string.Create(
                CultureInfo.InvariantCulture,
                $"expected at least 8 port events, saw {seen}"
            )
        );
    }

    [TestMethod]
    public async Task ManyReadersRacingTheWriter_NeverSeeATornGraph()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync("pwnet-race", cts.Token);
        PipeWireRegistry registry = session.Registry;
        using var stop = new CancellationTokenSource();
        Exception? faulted = null;
        long reads = 0;

        // Eight threads walking the graph while the loop thread republishes it underneath them.
        // Dedicated threads, not pool work items: these loops never await, so eight of them on
        // the pool hold every worker and the awaits below then wait out the pool's one-per-second
        // thread injection instead of the daemon. On a four-core runner that alone spends the
        // whole budget. Yielding each pass keeps the loop thread schedulable against the
        // oversubscription that is the point of the test.
        Task[] readers =
        [
            .. Enumerable
                .Range(0, 8)
                .Select(_ =>
                    Task.Factory.StartNew(
                        () =>
                        {
                            try
                            {
                                while (!stop.IsCancellationRequested)
                                {
                                    PipeWireGraphSnapshot g = registry.Current;

                                    // Every index must agree with the arrays inside one snapshot, whatever the
                                    // writer is doing concurrently.
                                    foreach (PipeWirePort port in g.Ports)
                                    {
                                        if (g.GetPort(port.Id) is null)
                                        {
                                            throw new InvalidOperationException(
                                                $"port {port.Id} missing from its own index"
                                            );
                                        }
                                    }

                                    foreach (PipeWireLink link in g.Links)
                                    {
                                        if (
                                            !g.GetOutputLinksForPort(link.OutputPortId)
                                                .Contains(link)
                                        )
                                        {
                                            throw new InvalidOperationException(
                                                $"link {link.Id} missing from its own index"
                                            );
                                        }
                                    }

                                    Interlocked.Increment(ref reads);
                                    Thread.Yield();
                                }
                            }
                            catch (Exception ex)
                            {
                                faulted ??= ex;
                            }
                        },
                        CancellationToken.None,
                        TaskCreationOptions.LongRunning,
                        TaskScheduler.Default
                    )
                ),
        ];

        for (int i = 0; i < 20; i++)
        {
            PipeWireNode n = await registry.CreateVirtualSinkAsync(
                string.Create(CultureInfo.InvariantCulture, $"R{i}"),
                new() { Name = string.Create(CultureInfo.InvariantCulture, $"pwnet_race_{i}") },
                cts.Token
            );
            await registry.DestroyAsync(n.Id, cts.Token);
        }

        await stop.CancelAsync();
        await Task.WhenAll(readers);

        Assert.IsNull(faulted, $"a reader saw an inconsistent graph: {faulted}");
        Assert.IsGreaterThan(
            100,
            Volatile.Read(ref reads),
            string.Create(
                CultureInfo.InvariantCulture,
                $"readers barely ran ({reads} reads); the race was not exercised"
            )
        );
    }

    [TestMethod]
    [TestCategory("RequiresPipeWire168")]
    public async Task CreatingFromInsideAHandler_CompletesRatherThanDeadlocking()
    {
        // Destroying from inside the handler races the same way the hostile creation tests do,
        // and 1.0.5 answers with a hang followed by a dead daemon.
        SessionGates.RequireDaemonAtLeast(1, 6, 8);
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-nested",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        // Issuing a request from a handler means taking the loop lock while already holding it.
        // pw_thread_loop uses a recursive mutex, so this is legal; awaiting the *result* from
        // the loop thread would not be, which is why the handler fires and forgets.
        var issued = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int once = 0;

        registry.NodeAdded += (_, node) =>
        {
            if (node.Name != "pwnet_nested_trigger")
            {
                return;
            }

            if (Interlocked.Exchange(ref once, 1) != 0)
            {
                return;
            }

            try
            {
                _ = registry.DestroyAsync(node.Id, CancellationToken.None);
                issued.TrySetResult(true);
            }
            catch (Exception ex)
            {
                issued.TrySetException(ex);
            }
        };

        PipeWireNode trigger = await registry.CreateVirtualSinkAsync(
            "Nested",
            new() { Name = "pwnet_nested_trigger" },
            cts.Token
        );

        Assert.IsTrue(
            await issued.Task.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, cts.Token),
            "the handler never issued its request"
        );

        await registry.WaitUntilAsync(g => g.GetNode(trigger.Id) is null, cts.Token);
    }

    [TestMethod]
    public async Task ConcurrentWatchersAndMutators_AllMakeProgress()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-multiwatch",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        using var stop = new CancellationTokenSource();
        int[] counts = new int[6];

        Task[] watchers =
        [
            .. Enumerable
                .Range(0, 6)
                .Select(i =>
                    Task.Run(
                        async () =>
                        {
                            try
                            {
                                await foreach (
                                    PipeWireGraphSnapshot _ in registry.WatchAsync(stop.Token)
                                )
                                {
                                    Interlocked.Increment(ref counts[i]);
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                // The expected end: `stop` was cancelled. Any other exception fails the task,
                                // and Task.WhenAll below surfaces it.
                            }
                        },
                        CancellationToken.None
                    )
                ),
        ];

        for (int i = 0; i < 10; i++)
        {
            PipeWireNode n = await registry.CreateVirtualSinkAsync(
                string.Create(CultureInfo.InvariantCulture, $"MW{i}"),
                new() { Name = string.Create(CultureInfo.InvariantCulture, $"pwnet_mw_{i}") },
                cts.Token
            );
            await registry.DestroyAsync(n.Id, cts.Token);
        }

        await stop.CancelAsync();
        await Task.WhenAll(watchers);

        for (int i = 0; i < counts.Length; i++)
        {
            Assert.IsGreaterThan(
                0,
                counts[i],
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"watcher {i} received nothing; a slow consumer starved it"
                )
            );
        }
    }

    [TestMethod]
    public async Task DisposingFromAThreadPoolThreadWhileEventsFlow_IsClean()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-dispose-race",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        // Keep the graph changing, then tear down from a different thread than the one that
        // built it. Disposal takes the loop lock, so this is where an ordering bug shows up.
        // Count what the churn achieved. Without this the test passes even if the very first
        // iteration threw, which would mean the disposal never raced anything.
        var churned = new Tally();
        Exception? churnEnded = null;
        var churn = Task.Run(
            async () =>
            {
                try
                {
                    for (int i = 0; i < 30; i++)
                    {
                        PipeWireNode n = await registry.CreateVirtualSinkAsync(
                            string.Create(CultureInfo.InvariantCulture, $"DR{i}"),
                            new()
                            {
                                Name = string.Create(CultureInfo.InvariantCulture, $"pwnet_dr_{i}"),
                            },
                            cts.Token
                        );
                        await registry.DestroyAsync(n.Id, cts.Token);
                        churned.Increment();
                    }
                }
                catch (Exception ex)
                    when (ex is ObjectDisposedException or OperationCanceledException)
                {
                    churnEnded = ex; // the expected way for disposal to stop the loop
                }
            },
            CancellationToken.None
        );

        // Disposed mid-churn: once the loop is under way.
        _ = await churned.AtLeast(2).Within(TimeSpan.FromSeconds(5), cts.Token);
        await Task.Run(async () => await registry.DisposeAsync(), CancellationToken.None);
        await churn;

        Assert.IsGreaterThan(
            0,
            churned.Value,
            "the churn loop never completed an iteration, so disposal raced nothing"
        );
        Assert.IsTrue(
            churnEnded is not null || churned.Value == 30,
            $"the churn stopped after {churned} iterations without a disposal-related exception"
        );

        // Reaching here without an abort is the point, but assert the registry is actually shut
        // so a disposal that silently did nothing cannot pass.
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() =>
            registry.DestroyAsync(1, CancellationToken.None)
        );
    }
}
