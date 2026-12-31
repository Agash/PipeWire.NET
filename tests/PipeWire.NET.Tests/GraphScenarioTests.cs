using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// End-to-end scenarios taken from the three real consumers rather than from the API surface: a
/// patchbay that shows and rewires the graph, a transport agent that publishes a node and finds it
/// again by id, and a routing setup that has to survive the process that created it.
/// </summary>
/// <remarks>
/// These exist because the unit tests each prove one call works, which is not the same as the
/// sequence a consumer actually performs working. The risk is in the joins between calls, not the calls.
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class GraphScenarioTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(30);

    // ---------------------------------------------------------------- patchbay

    /// <summary>
    /// The Patchfeld shape: render every node with its ports, wire two of them together, redraw
    /// from the change notification, then unwire. A patchbay reads the graph far more often than it
    /// writes it, so the read path has to be complete on its own.
    /// </summary>
    [TestMethod]
    public async Task Patchbay_RendersRewiresAndRedrawsFromNotifications()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-patchbay",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode source = await registry.CreateVirtualSinkAsync(
            "Deck A",
            new() { Name = "pwnet_pb_a" },
            cts.Token
        );
        PipeWireNode sink = await registry.CreateVirtualSinkAsync(
            "Deck B",
            new() { Name = "pwnet_pb_b" },
            cts.Token
        );

        PipeWireGraphSnapshot ready = await registry.WaitUntilAsync(
            g => g.GetPortsForNode(source.Id).Length == 4 && g.GetPortsForNode(sink.Id).Length == 4,
            cts.Token
        );

        // 1. Draw. Everything the UI needs must come off one snapshot, with no second call that
        //    could observe a different graph half way through rendering.
        foreach (PipeWireNode node in ready.Nodes)
        {
            Assert.IsNotNull(ready.GetNode(node.Id));
            foreach (PipeWirePort port in ready.GetPortsForNode(node.Id))
            {
                Assert.AreEqual(
                    node.Id,
                    port.NodeId,
                    "a port must agree with the node it is filed under"
                );
                Assert.IsNotNull(ready.GetPort(port.Id));
            }
        }

        // 2. Redraw on change, which is how a patchbay stays live.
        int redraws = 0;
        registry.GraphChanged += (_, _) => Interlocked.Increment(ref redraws);

        PipeWirePort outLeft = ready
            .GetPortsForNode(source.Id, SpaDirection.Output)
            .OrderBy(p => p.Id)
            .First();
        PipeWirePort inLeft = ready
            .GetPortsForNode(sink.Id, SpaDirection.Input)
            .OrderBy(p => p.Id)
            .First();

        PipeWireLink link = await registry.CreateLinkAsync(
            outLeft,
            inLeft,
            cancellationToken: cts.Token
        );

        // 3. The cable is drawn from the link's own endpoints, which must resolve back to ports.
        PipeWireGraphSnapshot wired = registry.Current;
        (PipeWirePort? from, PipeWirePort? to) = wired.GetEndpoints(link);
        Assert.IsNotNull(from, "the link's output port must resolve for a cable to be drawn");
        Assert.IsNotNull(to, "the link's input port must resolve");
        // ! Asserted above.
        Assert.AreEqual(outLeft.Id, from!.Id);
        // ! Asserted above.
        Assert.AreEqual(inLeft.Id, to!.Id);
        // ! The graph held it when this was reached; without it the test fails here.
        Assert.AreEqual(source.Id, wired.GetNodeForPort(from)!.Id);

        // 4. Unwire, and confirm the cable disappears from both endpoints, not just one.
        await registry.DestroyAsync(link, cts.Token);
        PipeWireGraphSnapshot unwired = await registry.WaitUntilAsync(
            g => g.GetLink(link.Id) is null,
            cts.Token
        );

        Assert.IsEmpty(unwired.GetOutputLinksForPort(outLeft.Id));
        Assert.IsEmpty(unwired.GetInputLinksForPort(inLeft.Id));
        Assert.IsGreaterThan(
            0,
            Volatile.Read(ref redraws),
            "the patchbay was never told to redraw"
        );
    }

    /// <summary>
    /// Ids are unique among live objects only, and the daemon reissues them straight away. A
    /// patchbay that keys its view on an id must therefore treat a stale one as a different object,
    /// which is the trap this pins.
    /// </summary>
    [TestMethod]
    public async Task Patchbay_MustNotTrustAStaleIdAfterRemoval()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-staleid",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode first = await registry.CreateVirtualSinkAsync(
            "First",
            new() { Name = "pwnet_stale_1" },
            cts.Token
        );
        uint id = first.Id;

        await registry.DestroyAsync(id, cts.Token);
        await registry.WaitUntilAsync(g => g.GetNode(id) is null, cts.Token);

        PipeWireNode second = await registry.CreateVirtualSinkAsync(
            "Second",
            new() { Name = "pwnet_stale_2" },
            cts.Token
        );

        if (second.Id != id)
        {
            Assert.Inconclusive(
                "the daemon did not reuse the id this run; the hazard is unchanged"
            );
        }

        // Same id, different object. Nothing on the entity distinguishes them, so a consumer
        // has to compare against the snapshot it is currently rendering, not a remembered id.
        PipeWireNode? live = registry.Current.GetNode(id);
        Assert.IsNotNull(live);
        Assert.AreEqual(
            "pwnet_stale_2",
            live.Name,
            "the reused id now names a different node; holding the old reference is a bug"
        );
        Assert.AreNotEqual(first.Name, live.Name);
    }

    // ---------------------------------------------------------- transport agent

    /// <summary>
    /// The StreamTransport shape: publish a virtual node, then find it in the graph by name and
    /// confirm the id the stream reports is the id the registry filed it under. The agent captures
    /// by node id, so a disagreement here means it captures from the wrong node or from nothing.
    /// </summary>
    [TestMethod]
    public async Task TransportAgent_PublishedNodeIsDiscoverableByNameAndAgreesOnItsId()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-agent",
            cts.Token
        );
        PipeWireContext context = session.Context;
        PipeWireRegistry registry = session.Registry;
        const string NodeName = "pwnet_agent_publish";

        await using var publisher = new PipeWireVideoOutput(
            context,
            NodeName,
            320,
            240,
            [PixelFormat.Bgra]
        );
        publisher.Connect(cancellationToken: TestContext.CancellationToken);

        PipeWireGraphSnapshot graph = await registry.WaitUntilAsync(
            g => g.Nodes.Any(n => n.Name == NodeName),
            cts.Token
        );

        PipeWireNode published = graph.Nodes.First(n => n.Name == NodeName);

        Assert.IsNotNull(
            publisher.NodeId,
            "a connected stream must expose its node id, that is how a consumer targets it"
        );
        Assert.AreEqual(
            published.Id,
            await publisher.WaitForNodeIdAsync(cts.Token),
            "the stream and the registry must agree on which node this is"
        );

        // The agent then looks up ports to link or to inspect; they must be filed under that id.
        PipeWireGraphSnapshot withPorts = await registry.WaitUntilAsync(
            g => g.GetPortsForNode(published.Id).Length > 0,
            cts.Token
        );

        Assert.IsNotEmpty(withPorts.GetPortsForNode(published.Id));
        foreach (PipeWirePort port in withPorts.GetPortsForNode(published.Id))
        {
            Assert.AreEqual(published.Id, port.NodeId);
        }
    }

    /// <summary>
    /// A capture agent picks its target by media class. Control and notify ports must not be
    /// mistaken for data flow when it decides what it can pull from.
    /// </summary>
    [TestMethod]
    public async Task TransportAgent_SelectsTargetsByClassAndDataDirectionOnly()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-select",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode sink = await registry.CreateVirtualSinkAsync(
            "Target",
            new() { Name = "pwnet_select" },
            cts.Token
        );
        PipeWireGraphSnapshot graph = await WaitForPortsAsync(registry, sink.Id, cts.Token);

        // ! The graph held it when this was reached; without it the test fails here.
        PipeWireNode node = graph.GetNode(sink.Id)!;
        Assert.AreEqual("Audio/Sink", node.MediaClass);

        // Identity says what it is: audio, and a sink.
        Assert.AreEqual(PipeWireMediaKind.Audio, node.Media);
        Assert.AreEqual(PipeWireMediaFlow.Sink, node.Flow);

        // Capability says what you can do with it, and the two disagree on purpose: a sink is
        // still readable through its monitor ports.
        Assert.IsTrue(graph.CanCaptureFrom(node), "a sink is readable through its monitor ports");
        Assert.IsTrue(graph.CanSendTo(node), "and writable through its playback ports");

        // And it must not appear as video by either measure.
        Assert.AreNotEqual(PipeWireMediaKind.Video, node.Media);
        Assert.DoesNotContain(node, graph.GetVideoSources());
        Assert.Contains(
            node,
            graph.GetAudioSources(),
            "an audio sink with monitor ports is a legitimate audio source to capture from"
        );
        Assert.Contains(node, graph.GetAudioSinks(), "an audio sink is somewhere to play");

        foreach (PipeWirePort port in graph.GetPortsForNode(sink.Id))
        {
            // Exactly one of the three categories, never two.
            int categories =
                (port.IsDataInput ? 1 : 0) + (port.IsDataOutput ? 1 : 0) + (port.IsControl ? 1 : 0);
            Assert.AreEqual(1, categories, $"port {port.Id} classified as {categories} kinds");
        }

        // And the audio-source view must not invent nodes that are not in the graph.
        foreach (PipeWireNode candidate in graph.GetAudioSources())
        {
            Assert.IsNotNull(graph.GetNode(candidate.Id));
        }
    }

    // ------------------------------------------------------------- routing setup

    /// <summary>
    /// The streaming-application shape: a routing setup built by one process, still standing after that
    /// process exits, and then taken down deliberately by the next one. This is the whole reason
    /// <c>object.linger</c> exists, and it is the case a stream-shaped API gets wrong.
    /// </summary>
    [TestMethod]
    public async Task RoutingSetup_SurvivesTheProcessThatBuiltItAndIsRemovableLater()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession observerSession = await GraphSession.ConnectAsync(
            "pwnet-routing-observer",
            cts.Token
        );
        PipeWireRegistry observer = observerSession.Registry;
        uint sourceId,
            sinkId,
            linkId;

        // --- first "run of the app": build the routing and leave.
        {
            await using GraphSession builderSession = await GraphSession.ConnectAsync(
                "pwnet-routing-builder",
                cts.Token
            );
            PipeWireRegistry builder = builderSession.Registry;
            PipeWireNode a = await builder.CreateVirtualSinkAsync(
                "Routed A",
                new() { Name = "pwnet_route_a", Lingers = true },
                cts.Token
            );
            PipeWireNode b = await builder.CreateVirtualSinkAsync(
                "Routed B",
                new() { Name = "pwnet_route_b", Lingers = true },
                cts.Token
            );
            sourceId = a.Id;
            sinkId = b.Id;

            PipeWireGraphSnapshot ready = await builder.WaitUntilAsync(
                g =>
                    g.GetPortsForNode(sourceId).Length == 4
                    && g.GetPortsForNode(sinkId).Length == 4,
                cts.Token
            );

            PipeWireLink link = await builder.CreateLinkAsync(
                ready.GetPortsForNode(sourceId, SpaDirection.Output).OrderBy(p => p.Id).First(),
                ready.GetPortsForNode(sinkId, SpaDirection.Input).OrderBy(p => p.Id).First(),
                new() { Lingers = true },
                cts.Token
            );
            linkId = link.Id;

            await observer.WaitUntilAsync(g => g.GetLink(linkId) is not null, cts.Token);
            await builder.DisposeAsync();
        }

        // --- the app is gone. The routing must not be.
        PipeWireGraphSnapshot after = await observer.WaitUntilAsync(
            g => g.Nodes.All(n => n.Name != "pwnet-routing-builder"),
            cts.Token
        );
        // A beat after the creator left, to show nothing removes the lingering objects late.
        await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, cts.Token);
        after = observer.Current;

        Assert.IsNotNull(
            after.GetNode(sourceId),
            "a lingering source node must outlive its creator"
        );
        Assert.IsNotNull(after.GetNode(sinkId), "a lingering sink node must outlive its creator");
        Assert.IsNotNull(after.GetLink(linkId), "a lingering link must outlive its creator");
        // ! The graph held it when this was reached; without it the test fails here.
        Assert.HasCount(
            1,
            after.GetOutputLinksForPort(after.GetLink(linkId)!.OutputPortId),
            "the surviving link must still be wired to its ports"
        );

        // --- second "run": tear the setup down deliberately.
        await observer.DestroyAsync(linkId, cts.Token);
        await observer.WaitUntilAsync(g => g.GetLink(linkId) is null, cts.Token);
        await observer.DestroyAsync(sourceId, cts.Token);
        await observer.DestroyAsync(sinkId, cts.Token);

        PipeWireGraphSnapshot cleaned = await observer.WaitUntilAsync(
            g => g.GetNode(sourceId) is null && g.GetNode(sinkId) is null,
            cts.Token
        );

        Assert.IsEmpty(
            cleaned.GetPortsForNode(sourceId),
            "removed nodes must leave no ports behind"
        );
        Assert.IsEmpty(cleaned.GetPortsForNode(sinkId));
    }

    /// <summary>
    /// A routing setup is rebuilt on every start, so the full build/teardown cycle has to be
    /// repeatable without accumulating anything.
    /// </summary>
    [TestMethod]
    public async Task RoutingSetup_IsRebuildableWithoutAccumulating()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession contextSession = await GraphSession.ConnectAsync(
            "pwnet-rebuild",
            cts.Token
        );
        PipeWireRegistry registry = contextSession.Registry;
        // Counted by name, not graph-wide. The suite shares one session and other classes are
        // creating and destroying nodes throughout, so a total that has not returned to its
        // starting value says nothing about whether this test cleaned up after itself.
        const string Prefix = "pwnet_rb_";
        static int Ours(PipeWireGraphSnapshot graph) =>
            graph.Nodes.Count(n => n.Name?.StartsWith(Prefix, StringComparison.Ordinal) == true);

        int nodesAtStart = Ours(registry.Current);
        int linksAtStart = registry.Current.Links.Length;

        for (int cycle = 0; cycle < 5; cycle++)
        {
            PipeWireNode a = await registry.CreateVirtualSinkAsync(
                string.Create(CultureInfo.InvariantCulture, $"RB A{cycle}"),
                new() { Name = string.Create(CultureInfo.InvariantCulture, $"{Prefix}a{cycle}") },
                cts.Token
            );
            PipeWireNode b = await registry.CreateVirtualSinkAsync(
                string.Create(CultureInfo.InvariantCulture, $"RB B{cycle}"),
                new() { Name = string.Create(CultureInfo.InvariantCulture, $"{Prefix}b{cycle}") },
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

            await registry.WaitUntilAsync(
                g =>
                    g.GetNode(a.Id) is null
                    && g.GetNode(b.Id) is null
                    && g.GetLink(link.Id) is null,
                cts.Token
            );
        }

        PipeWireGraphSnapshot end = registry.Current;
        Assert.AreEqual(
            nodesAtStart,
            Ours(end),
            "this test's nodes accumulated across five build/teardown cycles: "
                + string.Create(CultureInfo.InvariantCulture, $"{nodesAtStart} -> {Ours(end)}")
        );

        // Links carry no name, so this one stays graph-wide and only has to not grow. The
        // cycles above each waited for their own link to disappear before the next began.
        Assert.IsLessThanOrEqualTo(
            linksAtStart + 1,
            end.Links.Length,
            string.Create(
                CultureInfo.InvariantCulture,
                $"links accumulated across five build/teardown cycles: {linksAtStart} -> {end.Links.Length}"
            )
        );
    }

    private static Task<PipeWireGraphSnapshot> WaitForPortsAsync(
        PipeWireRegistry registry,
        uint nodeId,
        CancellationToken cancellationToken
    ) => registry.WaitUntilAsync(g => g.GetPortsForNode(nodeId).Length == 4, cancellationToken);
}
