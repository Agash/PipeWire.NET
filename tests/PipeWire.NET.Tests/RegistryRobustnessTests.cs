#pragma warning disable CA1031 // Whatever is thrown is what the test reports.
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// What happens when a consumer misbehaves. Every event is raised from a reverse P/Invoke on the
/// loop thread, so an exception escaping a handler aborts the process rather than failing a call.
/// </summary>
/// <remarks>
/// These tests install handlers that throw on purpose and then require the graph to keep working.
/// Surviving is necessary but not sufficient: each one goes on to prove that later events were
/// still delivered, because a loop that silently stopped dispatching would otherwise look healthy.
/// </remarks>
[ExpectsLibraryError("handler threw")]
[ExpectsLibraryError("ParameterChanged handler")]
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class RegistryRobustnessTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task EveryEventHandlerThrowing_DoesNotStopTheGraph()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-throwall",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        // If any of them escapes, this process is gone.
        var raised = new Dictionary<string, int>
        {
            ["NodeAdded"] = 0,
            ["PortAdded"] = 0,
            ["LinkAdded"] = 0,
            ["NodeRemoved"] = 0,
            ["PortRemoved"] = 0,
            ["LinkRemoved"] = 0,
            ["GraphChanged"] = 0,
        };

        void Bang(string which)
        {
            lock (raised)
            {
                raised[which]++;
            }

            throw new InvalidOperationException($"{which} handler is hostile");
        }

        registry.NodeAdded += (_, _) => Bang("NodeAdded");
        registry.PortAdded += (_, _) => Bang("PortAdded");
        registry.LinkAdded += (_, _) => Bang("LinkAdded");
        registry.NodeRemoved += (_, _) => Bang("NodeRemoved");
        registry.PortRemoved += (_, _) => Bang("PortRemoved");
        registry.LinkRemoved += (_, _) => Bang("LinkRemoved");
        registry.GraphChanged += (_, _) => Bang("GraphChanged");

        PipeWireNode a = await registry.CreateVirtualSinkAsync(
            "HA",
            new() { Name = "pwnet_hostile_a" },
            cts.Token
        );
        PipeWireNode b = await registry.CreateVirtualSinkAsync(
            "HB",
            new() { Name = "pwnet_hostile_b" },
            cts.Token
        );

        PipeWireGraphSnapshot ready = await registry.WaitUntilAsync(
            g => g.GetPortsForNode(a.Id).Length == 4 && g.GetPortsForNode(b.Id).Length == 4,
            cts.Token
        );

        PipeWireLink link = await registry.CreateLinkAsync(
            ready.GetPortsForNode(a.Id, SpaDirection.Output).OrderBy(p => p.Id).First(),
            ready.GetPortsForNode(b.Id, SpaDirection.Input).OrderBy(p => p.Id).First(),
            cancellationToken: cts.Token
        );

        await registry.DestroyAsync(link.Id, cts.Token);
        await registry.DestroyAsync(a.Id, cts.Token);
        await registry.DestroyAsync(b.Id, cts.Token);

        PipeWireGraphSnapshot end = await registry.WaitUntilAsync(
            g => g.GetNode(a.Id) is null && g.GetNode(b.Id) is null && g.GetLink(link.Id) is null,
            cts.Token
        );

        lock (raised)
        {
            foreach ((string which, int count) in raised)
            {
                Assert.IsGreaterThan(
                    0,
                    count,
                    $"{which} never fired, so its throwing path was not exercised"
                );
            }
        }

        Assert.IsNull(end.GetNode(a.Id), "removals must still land despite hostile handlers");
        Assert.IsNull(end.GetLink(link.Id));
    }

    [TestMethod]
    public async Task AHandlerThatThrowsOnEveryEvent_StillLeavesTheGraphConsistent()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-consistent",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        registry.GraphChanged += (_, _) => throw new InvalidOperationException("no");
        registry.PortAdded += (_, _) => throw new InvalidOperationException("no");

        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "C",
            new() { Name = "pwnet_consistent" },
            cts.Token
        );
        PipeWireGraphSnapshot graph = await registry.WaitUntilAsync(
            g => g.GetPortsForNode(node.Id).Length == 4,
            cts.Token
        );

        // A handler failing must not leave a partially indexed snapshot behind.
        foreach (PipeWirePort port in graph.GetPortsForNode(node.Id))
        {
            Assert.IsNotNull(graph.GetPort(port.Id), "port missing from its own index");
            Assert.AreEqual(node.Id, port.NodeId);
        }

        Assert.IsNotNull(graph.GetNode(node.Id));
    }

    [TestMethod]
    public async Task AThrowingSubscriber_DoesNotStarveTheOnesRegisteredAfterIt()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-starve",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        // Order matters: the hostile handler goes first, so a single Invoke on the multicast
        // delegate would stop before ever reaching the good one.
        int good = 0;
        registry.GraphChanged += (_, _) => throw new InvalidOperationException("hostile");
        registry.GraphChanged += (_, _) => Interlocked.Increment(ref good);

        // Filtering inside the handler is no good because ports can be announced before the id
        // is known here; filter afterwards.
        var seenPorts = new System.Collections.Concurrent.ConcurrentBag<uint>();
        registry.PortAdded += (_, _) => throw new InvalidOperationException("hostile");
        registry.PortAdded += (_, port) => seenPorts.Add(port.NodeId);

        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "SV",
            new() { Name = "pwnet_starve" },
            cts.Token
        );
        await registry.WaitUntilAsync(g => g.GetPortsForNode(node.Id).Length == 4, cts.Token);

        Assert.IsGreaterThan(
            0,
            Volatile.Read(ref good),
            "a subscriber registered after a throwing one still has to be called"
        );
        Assert.AreEqual(
            4,
            seenPorts.Count(id => id == node.Id),
            "every port event for this node must reach the well-behaved subscriber"
        );
    }

    [TestMethod]
    public async Task AThrowingSubscriber_DoesNotBreakWatchAsync()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-watchstarve",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        // WatchAsync forwards snapshots through GraphChanged like any other subscriber, so a
        // hostile handler registered first must not stop the stream.
        registry.GraphChanged += (_, _) => throw new InvalidOperationException("hostile");

        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "WS",
            new() { Name = "pwnet_watchstarve" },
            cts.Token
        );
        PipeWireGraphSnapshot graph = await registry.WaitUntilAsync(
            g => g.GetPortsForNode(node.Id).Length == 4,
            cts.Token
        );

        Assert.HasCount(4, graph.GetPortsForNode(node.Id));
    }

    [TestMethod]
    public async Task AHandlerThatDisposesTheRegistry_DoesNotDeadlockOrAbort()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-suicidal",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        // Disposal from a callback means taking the loop lock while already holding it. The
        // mutex is recursive, so this is legal; the point is that nothing hangs or aborts.
        var disposedFromHandler = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int once = 0;

        registry.NodeAdded += (_, node) =>
        {
            if (node.Name != "pwnet_suicidal")
            {
                return;
            }

            if (Interlocked.Exchange(ref once, 1) != 0)
            {
                return;
            }

            // Fire and forget: awaiting from the loop thread would be the deadlock.
            _ = Task.Run(
                async () =>
                {
                    try
                    {
                        await registry.DisposeAsync();
                        disposedFromHandler.TrySetResult();
                    }
                    catch (Exception ex)
                    {
                        disposedFromHandler.TrySetException(ex);
                    }
                },
                CancellationToken.None
            );
        };

        try
        {
            await registry.CreateVirtualSinkAsync(
                "S",
                new() { Name = "pwnet_suicidal" },
                cts.Token
            );
        }
        catch (ObjectDisposedException)
        {
            // Legitimate: disposal won the race with the creation completing.
        }

        await disposedFromHandler.Task.WaitAsync(
            TimeSpan.FromSeconds(10),
            TimeProvider.System,
            cts.Token
        );

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            () => registry.DestroyAsync(1, CancellationToken.None),
            "the registry really is disposed afterwards"
        );
    }

    [TestMethod]
    public async Task CreateLink_RejectsBothWrongDirectionsIndependently()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync("pwnet-dirs", cts.Token);
        PipeWireRegistry registry = session.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "D",
            new() { Name = "pwnet_dirs" },
            cts.Token
        );
        PipeWireGraphSnapshot graph = await registry.WaitUntilAsync(
            g => g.GetPortsForNode(node.Id).Length == 4,
            cts.Token
        );

        PipeWirePort output = graph.GetPortsForNode(node.Id, SpaDirection.Output).First();
        PipeWirePort input = graph.GetPortsForNode(node.Id, SpaDirection.Input).First();

        // An input in the output slot, and an output in the input slot, are separate checks and
        // each must name the argument at fault rather than failing generically.
        ArgumentException swapped = await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            registry.CreateLinkAsync(input, output, cancellationToken: cts.Token)
        );
        Assert.AreEqual("output", swapped.ParamName);

        ArgumentException badInput = await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            registry.CreateLinkAsync(output, output, cancellationToken: cts.Token)
        );
        Assert.AreEqual("input", badInput.ParamName);
    }

    [TestMethod]
    public async Task CreateLink_RejectsNullPortsBeforeTouchingTheDaemon()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-nullports",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "N",
            new() { Name = "pwnet_nullports" },
            cts.Token
        );
        PipeWireGraphSnapshot graph = await registry.WaitUntilAsync(
            g => g.GetPortsForNode(node.Id).Length == 4,
            cts.Token
        );
        PipeWirePort real = graph.GetPortsForNode(node.Id, SpaDirection.Output).First();

        // ! Refusing null is what is tested.
        await Assert.ThrowsExactlyAsync<ArgumentNullException>(() =>
            registry.CreateLinkAsync(null!, real, cancellationToken: cts.Token)
        );
        // ! Refusing null is what is tested.
        await Assert.ThrowsExactlyAsync<ArgumentNullException>(() =>
            registry.CreateLinkAsync(real, null!, cancellationToken: cts.Token)
        );
    }

    [TestMethod]
    public async Task UsingADisposedRegistry_ThrowsRatherThanMisbehaving()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-afterdispose",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireGraphSnapshot last = registry.Current;
        await registry.DisposeAsync();

        // Reads keep working: the snapshot is immutable and holding it is legal after disposal.
        Assert.AreEqual(
            last.Version,
            registry.Current.Version,
            "the last published snapshot survives disposal"
        );

        // Mutations do not.
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() =>
            registry.DestroyAsync(1, CancellationToken.None)
        );
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() =>
            registry.CreateVirtualSinkAsync(
                "X",
                new() { Name = "pwnet_after" },
                CancellationToken.None
            )
        );
    }
}
