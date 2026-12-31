using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// Graph discovery and mutation against a running daemon: creating a virtual sink, linking its
/// ports, removing the link, and the ordering between events and <see cref="PipeWireRegistry.Current"/>.
/// </summary>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class GraphIntegrationTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(15);

    [TestMethod]
    public async Task InitialEnumeration_ReportsTheGraphWithoutASettleDelay()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-graph-tests",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        // The sync barrier means the graph is already populated when the wait returns.
        Assert.IsNotEmpty(registry.Current.Nodes, "a running daemon always has nodes");
        Assert.IsGreaterThan(0, registry.Current.Version, "a snapshot should have been published");
    }

    [TestMethod]
    public async Task CreateVirtualNode_AppearsInTheGraphWithFourPorts()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-graph-tests",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "PipeWire.NET test sink",
            new() { Name = "pwnet_test_sink" },
            cts.Token
        );

        Assert.IsNotNull(
            registry.Current.GetNode(node.Id),
            "the node must be in the graph by the time the call returns"
        );

        PipeWireGraphSnapshot graph = await WaitForPortsAsync(registry, node.Id, cts.Token);

        Assert.HasCount(2, graph.GetPortsForNode(node.Id, SpaDirection.Input));
        Assert.HasCount(2, graph.GetPortsForNode(node.Id, SpaDirection.Output));
    }

    [TestMethod]
    public async Task CreateLink_ThenRemove_IsVisibleFromBothPorts()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-graph-tests",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode a = await registry.CreateVirtualSinkAsync(
            "A",
            new() { Name = "pwnet_link_a" },
            cts.Token
        );
        PipeWireNode b = await registry.CreateVirtualSinkAsync(
            "B",
            new() { Name = "pwnet_link_b" },
            cts.Token
        );

        PipeWireGraphSnapshot ready = await registry.WaitUntilAsync(
            g => g.GetPortsForNode(a.Id).Length == 4 && g.GetPortsForNode(b.Id).Length == 4,
            cts.Token
        );

        PipeWirePort output = ready.GetPortsForNode(a.Id, SpaDirection.Output).First();
        PipeWirePort input = ready.GetPortsForNode(b.Id, SpaDirection.Input).First();

        PipeWireLink link = await registry.CreateLinkAsync(
            output,
            input,
            cancellationToken: cts.Token
        );

        PipeWireGraphSnapshot linked = registry.Current;
        Assert.IsNotNull(linked.GetLink(link.Id));
        Assert.HasCount(
            1,
            linked.GetOutputLinksForPort(output.Id),
            "the link must be reachable from the output port"
        );
        Assert.HasCount(1, linked.GetInputLinksForPort(input.Id), "and from the input port");
        Assert.IsEmpty(
            linked.GetInputLinksForPort(output.Id),
            "but not as an input of the output port"
        );

        await registry.DestroyAsync(link, cts.Token);
        await registry.WaitUntilAsync(g => g.GetLink(link.Id) is null, cts.Token);
    }

    [TestMethod]
    public async Task CreateLink_RejectsPortsFacingTheWrongWay()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-graph-tests",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "R",
            new() { Name = "pwnet_reject" },
            cts.Token
        );
        PipeWireGraphSnapshot graph = await WaitForPortsAsync(registry, node.Id, cts.Token);

        PipeWirePort output = graph.GetPortsForNode(node.Id, SpaDirection.Output).First();
        PipeWirePort input = graph.GetPortsForNode(node.Id, SpaDirection.Input).First();

        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            registry.CreateLinkAsync(input, output, cancellationToken: cts.Token)
        );
    }

    [TestMethod]
    public async Task GranularEvents_NeverPrecedeTheSnapshotTheyDescribe()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-graph-tests",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        var violations = new List<string>();
        registry.PortAdded += (_, p) =>
        {
            if (registry.Current.GetPort(p.Id) is null)
            {
                violations.Add($"port {p.Id}");
            }
        };
        registry.NodeAdded += (_, n) =>
        {
            if (registry.Current.GetNode(n.Id) is null)
            {
                violations.Add($"node {n.Id}");
            }
        };

        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "O",
            new() { Name = "pwnet_order" },
            cts.Token
        );
        await WaitForPortsAsync(registry, node.Id, cts.Token);

        Assert.AreSequenceEqual(
            [],
            violations,
            "Current must already contain whatever an event announces"
        );
    }

    [TestMethod]
    public async Task CreateVirtualNode_HonoursCancellation()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-graph-tests",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            registry.CreateVirtualSinkAsync("C", new() { Name = "pwnet_cancel" }, cancelled.Token)
        );
    }

    [TestMethod]
    public async Task PublishedSnapshots_DoNotChangeUnderTheirHolder()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-graph-tests",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireGraphSnapshot before = registry.Current;
        int nodesBefore = before.Nodes.Length;

        await registry.CreateVirtualSinkAsync("I", new() { Name = "pwnet_immutable" }, cts.Token);

        Assert.HasCount(nodesBefore, before.Nodes, "an already-published snapshot must not change");
        Assert.IsGreaterThan(
            before.Version,
            registry.Current.Version,
            "a new snapshot must have been published"
        );
    }

    private static Task<PipeWireGraphSnapshot> WaitForPortsAsync(
        PipeWireRegistry registry,
        uint nodeId,
        CancellationToken cancellationToken
    ) => registry.WaitUntilAsync(g => g.GetPortsForNode(nodeId).Length == 4, cancellationToken);
}
