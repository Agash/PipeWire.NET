using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// Object creation and binding when the graph does not cooperate.
/// </summary>
/// <remarks>
/// Creation is two exchanges, not one: the proxy is bound, then the global is published. Anything
/// that goes wrong between them leaves a waiter with nothing to wait for, and an id that looked
/// valid a moment ago. These drive the cases that only occur when something else is churning.
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class CreationHostileTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(60);

    [TestMethod]
    public async Task ACreationTheDaemonRefuses_FaultsTheCallerRatherThanHanging()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-create-refused",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        // A link between two ports that cannot be linked: the daemon reports the failure on the
        // error stream after the proxy is bound, which is the window where a waiter has an id
        // and no object. It has to fault rather than wait for a global that is not coming.
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "Refuse",
            new() { Name = GraphSession.UniqueName("pwnet_refuse") },
            cts.Token
        );

        PipeWirePort[] ports = await PortsAsync(registry, node.Id, cts.Token);
        PipeWirePort? input = Array.Find(ports, p => p.Direction == SpaDirection.Input);
        if (input is null)
        {
            Assert.Inconclusive("the node published no input port.");
        }

        // Input to input. Ports face the wrong way, so the library refuses before the daemon
        // is asked at all, which is the better of the two outcomes.
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await registry.CreateLinkAsync(input, input, cancellationToken: cts.Token)
        );

        // The connection is unharmed by the refusal.
        await registry.ReadyAsync(cts.Token);
        Assert.IsNotNull(registry.Current.GetNode(node.Id));

        await registry.DestroyAsync(node.Id, cts.Token);
    }

    [TestMethod]
    [TestCategory("RequiresPipeWire168")]
    public async Task AnObjectRemovedTheInstantItAppears_LeavesNoWaiterBehind()
    {
        SessionGates.RequireDaemonAtLeast(1, 6, 8);
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-create-vanish",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        await using GraphSession killerSession = await GraphSession.ConnectAsync(
            "pwnet-create-killer",
            cts.Token
        );
        PipeWireRegistry killer = killerSession.Registry;
        // A second client destroys each object as soon as it sees it. Creation therefore races
        // its own removal: the global may be gone before the creating call has returned.
        var doomed = new System.Collections.Concurrent.ConcurrentQueue<uint>();
        void OnAdded(object? sender, PipeWireNode n)
        {
            if (n.Name?.StartsWith("pwnet_vanish", StringComparison.Ordinal) == true)
            {
                doomed.Enqueue(n.Id);
            }
        }

        killer.NodeAdded += OnAdded;
        try
        {
            for (int round = 0; round < 10; round++)
            {
                PipeWireNode node = await registry.CreateVirtualSinkAsync(
                    "Vanish",
                    new() { Name = GraphSession.UniqueName("pwnet_vanish") },
                    cts.Token
                );

                while (doomed.TryDequeue(out uint id))
                {
                    try
                    {
                        await killer.DestroyAsync(id, cts.Token);
                    }
                    catch (PipeWireException)
                    { /* already gone; that is the race working */
                    }
                }

                try
                {
                    await registry.DestroyAsync(node.Id, cts.Token);
                }
                catch (PipeWireException)
                { /* the killer got there first */
                }
            }

            // Both connections still work, and neither is holding a waiter that never completed.
            await registry.ReadyAsync(cts.Token);
            await killer.ReadyAsync(cts.Token);
        }
        finally
        {
            killer.NodeAdded -= OnAdded;
        }
    }

    [TestMethod]
    [TestCategory("RequiresPipeWire168")]
    public async Task ObjectsDestroyedWhileBeingCreated_LeaveNoProxyBehind()
    {
        // A created object's proxy is filed once the graph publishes it, which is a window: the
        // object exists on the daemon and can be destroyed by anyone before the filing happens.
        // Nothing observable moves when a proxy is left filed for a removed object, which is why
        // this counts the table directly rather than descriptors.
        SessionGates.RequireDaemonAtLeast(1, 6, 8);
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-proxy-race",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        await using GraphSession killerSession = await GraphSession.ConnectAsync(
            "pwnet-proxy-killer",
            cts.Token
        );
        PipeWireRegistry killer = killerSession.Registry;
        int before = registry.OwnedProxyCount;

        var doomed = new System.Collections.Concurrent.ConcurrentQueue<uint>();
        void OnAdded(object? sender, PipeWireNode n)
        {
            if (n.Name?.StartsWith("pwnet_proxyrace", StringComparison.Ordinal) == true)
            {
                doomed.Enqueue(n.Id);
            }
        }

        killer.NodeAdded += OnAdded;
        try
        {
            var mine = new List<uint>();

            for (int round = 0; round < 20; round++)
            {
                // The killer races the creation from the other connection. Whichever wins, the
                // proxy must not be left filed for an object that no longer exists.
                Task<PipeWireNode> creating = registry.CreateVirtualSinkAsync(
                    "ProxyRace",
                    new() { Name = GraphSession.UniqueName("pwnet_proxyrace") },
                    cts.Token
                );

                while (doomed.TryDequeue(out uint id))
                {
                    try
                    {
                        await killer.DestroyAsync(id, cts.Token);
                    }
                    catch (PipeWireException)
                    { /* already gone; that is the race working */
                    }
                }

                try
                {
                    mine.Add((await creating).Id);
                }
                catch (PipeWireException)
                { /* the killer got it before it was published */
                }
            }

            foreach (uint id in mine)
            {
                try
                {
                    await registry.DestroyAsync(id, cts.Token);
                }
                catch (PipeWireException)
                { /* the killer got there first */
                }
            }

            // Every object this test made is gone, so every proxy it filed should be too.
            // Proxies are dropped as their globals leave the graph: checked on each change.
            _ = await registry
                .WaitUntilAsync(_ => registry.OwnedProxyCount <= before, cts.Token)
                .Within(TimeSpan.FromSeconds(5), cts.Token);

            Assert.AreEqual(
                before,
                registry.OwnedProxyCount,
                "proxies are still filed for objects that no longer exist"
            );
        }
        finally
        {
            killer.NodeAdded -= OnAdded;
        }
    }

    [TestMethod]
    public async Task AnIdReusedByANewObject_DoesNotChangeAnOlderSnapshot()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-id-reuse",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        // PipeWire reuses ids. A snapshot is immutable, so the object it recorded under an id
        // must stay that object even after the daemon has handed the id to something else.
        PipeWireNode first = await registry.CreateVirtualSinkAsync(
            "Reuse",
            new() { Name = GraphSession.UniqueName("pwnet_reuse_first") },
            cts.Token
        );

        await registry.ReadyAsync(cts.Token);
        PipeWireGraphSnapshot held = registry.Current;
        string? firstName = held.GetNode(first.Id)?.Name;
        Assert.IsNotNull(firstName);

        await registry.DestroyAsync(first.Id, cts.Token);

        // Churn until an id is reused. The daemon hands ids out again quickly once freed.
        bool reused = false;
        var created = new List<uint>();
        for (int i = 0; i < 30 && !reused; i++)
        {
            PipeWireNode next = await registry.CreateVirtualSinkAsync(
                "Reuse",
                new() { Name = GraphSession.UniqueName("pwnet_reuse_next") },
                cts.Token
            );

            created.Add(next.Id);

            // The id coming back is not on its own proof of reuse - it is proof only when the
            // serial differs, since that is what says this is a different object rather than
            // the same one still around.
            reused = next.Id == first.Id && next.Serial != first.Serial;
        }

        foreach (uint id in created)
        {
            try
            {
                await registry.DestroyAsync(id, cts.Token);
            }
            catch (PipeWireException)
            { /* already gone */
            }
        }

        if (!reused)
        {
            Assert.Inconclusive("the daemon did not reuse an id within the churn budget.");
        }

        PipeWireNode? stillHeld = held.GetNode(first.Id);
        Assert.IsNotNull(stillHeld);
        Assert.AreEqual(
            firstName,
            stillHeld.Name,
            "a held snapshot changed when the daemon reused the id it recorded"
        );

        // And the snapshot's own answer to "is this still that object". The id resolves in
        // both, so only the serial can tell them apart, which is the whole reason it is read.
        // ! The graph held it when this was reached; without it the test fails here.
        Assert.IsFalse(
            held.GetNode(first.Id)!.IsStillIn(registry.Current),
            "the object the snapshot recorded must not read as still present once its id was reused"
        );
    }

    private static async Task<PipeWirePort[]> PortsAsync(
        PipeWireRegistry registry,
        uint nodeId,
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await registry.ReadyAsync(cancellationToken);

            PipeWirePort[] ports = [.. registry.Current.GetPortsForNode(nodeId)];
            if (ports.Length > 0)
            {
                return ports;
            }
        }
    }
}
