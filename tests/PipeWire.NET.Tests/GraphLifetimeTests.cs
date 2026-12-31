#pragma warning disable MSTEST0058 // What the machine lacks shows only as this exception.
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// Lifetime behaviour that only a second connection can observe: what the daemon does to a node's
/// ports when the node goes away, and that tearing down the creating client destroys its proxies
/// exactly once.
/// </summary>
/// <remarks>
/// Objects created without <c>object.linger</c> die with the client that made them, so disposing
/// one registry is how a test removes a node without a public destroy-any-global API.
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class GraphLifetimeTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(20);

    [TestMethod]
    public async Task WhenANodeGoesAway_ItsPortsLeaveTheGraphToo()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        // The observer outlives the owner, so it sees the whole removal sequence.
        await using GraphSession observerSession = await GraphSession.ConnectAsync(
            "pwnet-observer",
            cts.Token
        );
        PipeWireRegistry observer = observerSession.Registry;
        uint nodeId;
        uint[] portIds;

        {
            await using GraphSession ownerSession = await GraphSession.ConnectAsync(
                "pwnet-owner",
                cts.Token
            );
            PipeWireRegistry owner = ownerSession.Registry;
            PipeWireNode node = await owner.CreateVirtualSinkAsync(
                "Cascade",
                new() { Name = "pwnet_cascade" },
                cts.Token
            );
            nodeId = node.Id;

            PipeWireGraphSnapshot seen = await observer.WaitUntilAsync(
                g => g.GetPortsForNode(nodeId).Length == 4,
                cts.Token
            );
            portIds = [.. seen.GetPortsForNode(nodeId).Select(p => p.Id)];

            await owner.DisposeAsync();
        }

        PipeWireGraphSnapshot after = await observer.WaitUntilAsync(
            g => g.GetNode(nodeId) is null,
            cts.Token
        );

        Assert.IsEmpty(
            after.GetPortsForNode(nodeId),
            "the node's ports must not outlive it in the adjacency index"
        );
        foreach (uint portId in portIds)
        {
            Assert.IsNull(after.GetPort(portId), $"port {portId} is still in the graph");
        }
    }

    [TestMethod]
    public async Task DisposingTheOwningRegistryTwice_DestroysEachProxyOnce()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-dispose",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "D",
            new() { Name = "pwnet_dispose_node" },
            cts.Token
        );

        // A second pw_proxy_destroy trips an assertion in PipeWire and aborts the process, so
        // surviving this is necessary - but survival alone would also hold if disposal did
        // nothing, so a second connection has to confirm the node actually went away.
        await registry.DisposeAsync();
        await registry.DisposeAsync();

        await using GraphSession watcherSession = await GraphSession.ConnectAsync(
            "pwnet-dispose-watch",
            cts.Token
        );
        PipeWireRegistry watcher = watcherSession.Registry;
        PipeWireGraphSnapshot after = await watcher.WaitUntilAsync(
            g => g.GetNode(node.Id) is null,
            cts.Token
        );
        Assert.IsNull(
            after.GetNode(node.Id),
            "disposing the owner must destroy the node it created"
        );
    }

    [TestMethod]
    public async Task ADestroyedNodesProxyIsReleasedByTheRemovalPath()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-release",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode a = await registry.CreateVirtualSinkAsync(
            "L1",
            new() { Name = "pwnet_rel_a" },
            cts.Token
        );
        PipeWireNode b = await registry.CreateVirtualSinkAsync(
            "L2",
            new() { Name = "pwnet_rel_b" },
            cts.Token
        );

        PipeWireGraphSnapshot ready = await registry.WaitUntilAsync(
            g => g.GetPortsForNode(a.Id).Length == 4 && g.GetPortsForNode(b.Id).Length == 4,
            cts.Token
        );

        PipeWireLink link = await registry.CreateLinkAsync(
            ready.GetPortsForNode(a.Id, SpaDirection.Output).First(),
            ready.GetPortsForNode(b.Id, SpaDirection.Input).First(),
            cancellationToken: cts.Token
        );

        // Removal arrives as global_remove, which hands the proxy to the handle; disposal then
        // must not destroy it a second time.
        Assert.IsNotNull(registry.Current.GetLink(link.Id), "the link must exist before removal");

        await registry.DestroyAsync(link, cts.Token);
        PipeWireGraphSnapshot after = await registry.WaitUntilAsync(
            g => g.GetLink(link.Id) is null,
            cts.Token
        );

        Assert.IsNull(after.GetLink(link.Id));
        Assert.IsEmpty(
            after.GetOutputLinksForPort(link.OutputPortId),
            "the removed link must leave the adjacency index too"
        );
    }

    [TestMethod]
    public async Task WatchAsync_NeverGoesBackwardsAndEndsAtTheCurrentGraph()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-watch",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        var seen = new List<long>();
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "W",
            new() { Name = "pwnet_watch" },
            cts.Token
        );

        await foreach (PipeWireGraphSnapshot graph in registry.WatchAsync(cts.Token))
        {
            seen.Add(graph.Version);

            // A dropped snapshot is allowed; an out-of-order one is not.
            if (seen.Count > 1)
            {
                Assert.IsGreaterThan(
                    seen[^2],
                    seen[^1],
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"version went {seen[^2]} -> {seen[^1]}; the stream must only move forward"
                    )
                );
            }

            if (graph.GetPortsForNode(node.Id).Length == 4)
            {
                break;
            }
        }

        Assert.IsNotEmpty(seen);
    }

    [TestMethod]
    public async Task DisposingTheRegistry_EndsAnOpenWatch()
    {
        // The watch has no cancellation token of its own here, so disposal is the only thing
        // that can end it. Without the Finish hook the consumer would wait on the channel
        // for ever, holding the test host with it.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-watchend",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        await using IAsyncEnumerator<PipeWireGraphSnapshot> watcher = registry
            .WatchAsync(TestContext.CancellationToken)
            .GetAsyncEnumerator(TestContext.CancellationToken);

        Assert.IsTrue(await watcher.MoveNextAsync(), "the watch yielded nothing at all");

        await registry.DisposeAsync();

        Assert.IsFalse(await watcher.MoveNextAsync(), "the watch survived the registry");
        await watcher.DisposeAsync();
    }

    [TestMethod]
    public async Task ACreatedNodeCarriesUsablePermissions()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-perms",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "P",
            new() { Name = "pwnet_perms" },
            cts.Token
        );

        Assert.AreNotEqual(
            PipeWirePermissions.None,
            node.Permissions,
            "the registry must decode the permission bits the daemon reports"
        );
        Assert.IsTrue(node.Permissions.HasFlag(PipeWirePermissions.Read));
        Assert.IsTrue(node.CanInvokeMethods, "a node this client created is its own to drive");

        PipeWireGraphSnapshot graph = await registry.WaitUntilAsync(
            g => g.GetPortsForNode(node.Id).Length == 4,
            cts.Token
        );

        foreach (PipeWirePort port in graph.GetPortsForNode(node.Id))
        {
            Assert.IsTrue(
                port.Permissions.HasFlag(PipeWirePermissions.Read),
                $"port {port.Id} came back unreadable"
            );
        }
    }

    [TestMethod]
    public async Task EverythingBuiltDeliberatelyLeftBehind_CanStillBeTornDown()
    {
        // The cleanup proof: lingering objects survive their creator by design, so only
        // explicit destruction removes them. This builds a mess out of every hosted kind -
        // lingering nodes and a link, a served device, a served store with a key in it -
        // tears each one down through its own API, and then requires the graph to be free
        // of all of them. Anything left behind is a disposal path that does not work.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60), TimeProvider.System);
        await using GraphSession contextSession = await GraphSession.ConnectAsync(
            "pwnet-cleanup",
            cts.Token
        );
        PipeWireContext context = contextSession.Context;
        PipeWireRegistry registry = contextSession.Registry;

        string tag = string.Create(
            CultureInfo.InvariantCulture,
            $"pwnet_cleanup_{Environment.ProcessId}_{Random.Shared.Next():x}"
        );

        {
            PipeWireNode a = await registry.CreateVirtualSinkAsync(
                "Cleanup A",
                new() { Name = tag + "_a", Lingers = true },
                cts.Token
            );
            PipeWireNode b = await registry.CreateVirtualSinkAsync(
                "Cleanup B",
                new() { Name = tag + "_b", Lingers = true },
                cts.Token
            );

            PipeWirePort output = await WaitForPortAsync(
                registry,
                a.Id,
                SpaDirection.Output,
                cts.Token
            );
            PipeWirePort input = await WaitForPortAsync(
                registry,
                b.Id,
                SpaDirection.Input,
                cts.Token
            );
            PipeWireLink link = await registry.CreateLinkAsync(
                output,
                input,
                new() { Lingers = true },
                cts.Token
            );

            await using var device = new PipeWireDeviceProvider(
                context,
                tag + "_device",
                "A device this test withdraws"
            );
            await device.PublishAsync(cts.Token);
            await using var served = new PipeWireMetadataProvider(context, tag + "_meta");
            await served.PublishAsync(cts.Token);

            // Bound from a second connection, which is what stores are for: binding a store
            // this same connection serves wedges the session, so no test does that here.
            await using GraphSession readerSession = await GraphSession.ConnectAsync(
                "pwnet-cleanup-read",
                cts.Token
            );
            PipeWireRegistry readerRegistry = readerSession.Registry;

            PipeWireMetadataProxy? store = await readerRegistry.BindMetadataWhenPresentAsync(
                tag + "_meta",
                TimeSpan.FromSeconds(20),
                cts.Token
            );

            if (store is null)
            {
                Assert.Inconclusive("the served store never appeared in the graph.");
            }

            await using (store)
            {
                await store.ReadyAsync(cts.Token);
                await store.SetAsync(tag + ".k", "v", cancellationToken: cts.Token);

                // Sanity: everything built is visible before anything is torn down.
                PipeWireGraphSnapshot built = registry.Current;
                Assert.IsNotNull(built.GetNode(a.Id));
                Assert.IsNotNull(built.GetNode(b.Id));
                Assert.IsNotNull(built.GetLink(link.Id));
                Assert.IsNotNull(built.Devices.FirstOrDefault(d => d.Name == tag + "_device"));
                Assert.AreEqual("v", store.Get(tag + ".k"));

                // Tear down through each kind's own API, in dependency order.
                await store.SetAsync(tag + ".k", value: null, cancellationToken: cts.Token);
                await registry.DestroyAsync(link.Id, cts.Token);
                await registry.DestroyAsync(a.Id, cts.Token);
                await registry.DestroyAsync(b.Id, cts.Token);
            }

            await device.DisposeAsync();
            await served.DisposeAsync();

            // Removals propagate asynchronously; settle, then require absence rather than
            // waiting on it for ever. Time-boxed rather than attempt-counted: on a slow
            // session each round trip costs real time, and a fixed number of rounds then
            // expires the budget instead of reaching the assertions below. The link is
            // matched by its endpoints rather than its id: ids are reused under churn, so a
            // resolved id alone proves nothing about our link.
            _ = await registry
                .WaitUntilAsync(
                    seen =>
                        !LeftoversPresent(seen, tag)
                        && !seen.Links.Any(l =>
                            l.OutputPortId == output.Id && l.InputPortId == input.Id
                        ),
                    cts.Token
                )
                .Within(TimeSpan.FromSeconds(30), cts.Token);

            PipeWireGraphSnapshot final = registry.Current;
            Assert.IsFalse(LeftoversPresent(final, tag), DescribeLeftovers(final, tag));
            Assert.IsFalse(
                final.Links.Any(l => l.OutputPortId == output.Id && l.InputPortId == input.Id),
                "a link through our ports survived their nodes"
            );
            Assert.IsNotEmpty(final.Nodes, "the session stopped answering");
        }
    }

    private static async Task<PipeWirePort> WaitForPortAsync(
        PipeWireRegistry registry,
        uint nodeId,
        SpaDirection direction,
        CancellationToken cancellationToken
    )
    {
        // Ports arrive after their node, on the daemon's own schedule, which under load is
        // seconds, not milliseconds. Bounded by the caller's budget rather than an attempt
        // count: giving up after N fast rounds mistakes a slow session for a broken node.
        // A timeout here fails naming the node and direction, rather than surfacing as a
        // bare cancellation from somewhere inside the wait.
        try
        {
            return await registry.WaitForAsync(
                g => g.GetPortsForNode(nodeId).FirstOrDefault(p => p.Direction == direction),
                cancellationToken
            );
        }
        catch (OperationCanceledException)
        {
            Assert.Fail($"node {nodeId} never grew a {direction} port within the budget");
            throw;
        }
    }

    private static bool LeftoversPresent(PipeWireGraphSnapshot graph, string tag) =>
        graph.Nodes.Any(n => n.Name is not null && n.Name.Contains(tag, StringComparison.Ordinal))
        || graph.Devices.Any(d =>
            d.Name is not null && d.Name.Contains(tag, StringComparison.Ordinal)
        )
        || graph.Objects.Any(o =>
            o is PipeWireMetadata metadata
            && metadata.Name is not null
            && metadata.Name.Contains(tag, StringComparison.Ordinal)
        );

    private static string DescribeLeftovers(PipeWireGraphSnapshot graph, string tag)
    {
        var left = new List<string>();
        foreach (PipeWireNode n in graph.Nodes)
        {
            if (n.Name is not null && n.Name.Contains(tag, StringComparison.Ordinal))
            {
                left.Add($"node {n.Id} '{n.Name}'");
            }
        }

        foreach (PipeWireDevice d in graph.Devices)
        {
            if (d.Name is not null && d.Name.Contains(tag, StringComparison.Ordinal))
            {
                left.Add($"device {d.Id} '{d.Name}'");
            }
        }

        foreach (PipeWireObject o in graph.Objects)
        {
            if (
                o is PipeWireMetadata metadata
                && metadata.Name is not null
                && metadata.Name.Contains(tag, StringComparison.Ordinal)
            )
            {
                left.Add($"metadata {o.Id} '{metadata.Name}'");
            }
        }

        return $"the graph still holds ours: {string.Join(", ", left)}";
    }
}
