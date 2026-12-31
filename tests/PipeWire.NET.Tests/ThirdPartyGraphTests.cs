#pragma warning disable CA1031 // Whatever is thrown is what the test reports.
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// The core graph seen from outside: nodes and links this library creates must be visible to and
/// mutable by PipeWire's own tools, and changes those tools make must reach our snapshot.
/// </summary>
/// <remarks>
/// <c>pw-link</c>, <c>pw-cli</c> and <c>pw-loopback</c> are separate processes with their own
/// connections, so agreement has to be with PipeWire rather than with us. This is also the shape
/// a patchbay runs in: something else is always editing the same graph.
/// </remarks>
[TestClass]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class ThirdPartyGraphTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(40);

    // ---------------------------------------------------------------- we create, they see
    [TestMethod]
    public async Task NodesWeCreate_AreVisibleToPwLinkWithTheSameIds()
    {
        PwTools.Require();
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-tp-visible",
            cts.Token
        );
        PipeWireRegistry reg = session.Registry;
        PipeWireNode node = await reg.CreateVirtualSinkAsync(
            "Visible",
            new() { Name = "pwnet_tp_visible" },
            cts.Token
        );
        PipeWireGraphSnapshot graph = await WaitForPortsAsync(reg, node.Id, cts.Token);

        Dictionary<string, uint> outputs = await PwTools.ListPortsAsync(outputs: true, cts.Token);
        Dictionary<string, uint> inputs = await PwTools.ListPortsAsync(outputs: false, cts.Token);

        // Every port we report must exist for pw-link under the same id, or a user wiring by
        // hand and an app wiring by API are talking about different objects.
        foreach (PipeWirePort port in graph.GetPortsForNode(node.Id))
        {
            string full = $"pwnet_tp_visible:{port.Name}";
            Dictionary<string, uint> side = port.IsDataOutput ? outputs : inputs;

            Assert.IsTrue(
                side.TryGetValue(full, out uint theirId),
                $"pw-link cannot see {full}, which we report as port {port.Id}"
            );
            Assert.AreEqual(
                port.Id,
                theirId,
                $"{full}: we call it {port.Id}, pw-link calls it {theirId}"
            );
        }
    }

    [TestMethod]
    public async Task ALinkWeCreate_IsListedByPwLinkWithMatchingEndpoints()
    {
        PwTools.Require();
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-tp-ourlink",
            cts.Token
        );
        PipeWireRegistry reg = session.Registry;
        (PipeWireNode a, PipeWireNode b, PipeWireGraphSnapshot ready) = await TwoNodesAsync(
            reg,
            "pwnet_tp_la",
            "pwnet_tp_lb",
            cts.Token
        );

        PipeWirePort output = ready
            .GetPortsForNode(a.Id, SpaDirection.Output)
            .OrderBy(p => p.Id)
            .First();
        PipeWirePort input = ready
            .GetPortsForNode(b.Id, SpaDirection.Input)
            .OrderBy(p => p.Id)
            .First();

        PipeWireLink link = await reg.CreateLinkAsync(output, input, cancellationToken: cts.Token);

        List<(uint Link, uint Output, uint Input)> theirs = await PwTools.ListLinksAsync(cts.Token);
        (uint linkId, uint outputId, uint inputId) = theirs.FirstOrDefault(l => l.Link == link.Id);

        Assert.AreNotEqual(0u, linkId, "pw-link does not list the link we created");
        Assert.AreEqual(output.Id, outputId, "we disagree on which port the link leaves");
        Assert.AreEqual(input.Id, inputId, "we disagree on which port the link enters");
    }

    // ---------------------------------------------------------------- they create, we see
    [TestMethod]
    public async Task ALinkPwLinkCreates_ReachesOurSnapshotWithTheRightEndpoints()
    {
        PwTools.Require();
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-tp-theirlink",
            cts.Token
        );
        PipeWireRegistry reg = session.Registry;
        (PipeWireNode a, PipeWireNode b, PipeWireGraphSnapshot ready) = await TwoNodesAsync(
            reg,
            "pwnet_tp_ta",
            "pwnet_tp_tb",
            cts.Token
        );

        PipeWirePort output = ready
            .GetPortsForNode(a.Id, SpaDirection.Output)
            .OrderBy(p => p.Id)
            .First();
        PipeWirePort input = ready
            .GetPortsForNode(b.Id, SpaDirection.Input)
            .OrderBy(p => p.Id)
            .First();

        await PwTools.LinkAsync(
            $"pwnet_tp_ta:{output.Name}",
            $"pwnet_tp_tb:{input.Name}",
            cts.Token
        );

        PipeWireGraphSnapshot linked = await reg.WaitUntilAsync(
            g => g.GetOutputLinksForPort(output.Id).Length == 1,
            cts.Token
        );

        PipeWireLink link = linked.GetOutputLinksForPort(output.Id).Single();
        Assert.AreEqual(output.Id, link.OutputPortId);
        Assert.AreEqual(input.Id, link.InputPortId);
        Assert.AreEqual(a.Id, link.OutputNodeId);
        Assert.AreEqual(b.Id, link.InputNodeId);
        Assert.HasCount(
            1,
            linked.GetInputLinksForPort(input.Id),
            "the link must be indexed from the input side too"
        );
    }

    [TestMethod]
    public async Task ALinkPwLinkRemoves_LeavesOurSnapshot()
    {
        PwTools.Require();
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-tp-unlink",
            cts.Token
        );
        PipeWireRegistry reg = session.Registry;
        (PipeWireNode a, PipeWireNode b, PipeWireGraphSnapshot ready) = await TwoNodesAsync(
            reg,
            "pwnet_tp_ua",
            "pwnet_tp_ub",
            cts.Token
        );

        PipeWirePort output = ready
            .GetPortsForNode(a.Id, SpaDirection.Output)
            .OrderBy(p => p.Id)
            .First();
        PipeWirePort input = ready
            .GetPortsForNode(b.Id, SpaDirection.Input)
            .OrderBy(p => p.Id)
            .First();

        // The patchbay case.
        PipeWireLink link = await reg.CreateLinkAsync(output, input, cancellationToken: cts.Token);
        await PwTools.DisconnectAsync(link.Id, cts.Token);

        PipeWireGraphSnapshot after = await reg.WaitUntilAsync(
            g => g.GetLink(link.Id) is null,
            cts.Token
        );

        Assert.IsEmpty(after.GetOutputLinksForPort(output.Id));
        Assert.IsEmpty(after.GetInputLinksForPort(input.Id));
    }

    [TestMethod]
    public async Task ANodePwCliDestroys_LeavesOurSnapshotWithItsPorts()
    {
        PwTools.Require();
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-tp-destroy",
            cts.Token
        );
        PipeWireRegistry reg = session.Registry;
        PipeWireNode node = await reg.CreateVirtualSinkAsync(
            "Doomed",
            new() { Name = "pwnet_tp_doomed", Lingers = true },
            cts.Token
        );
        PipeWireGraphSnapshot ready = await WaitForPortsAsync(reg, node.Id, cts.Token);
        uint[] portIds = [.. ready.GetPortsForNode(node.Id).Select(p => p.Id)];

        await PwTools.DestroyAsync(node.Id, cts.Token);

        PipeWireGraphSnapshot after = await reg.WaitUntilAsync(
            g => g.GetNode(node.Id) is null,
            cts.Token
        );

        Assert.IsEmpty(after.GetPortsForNode(node.Id));
        foreach (uint portId in portIds)
        {
            Assert.IsNull(
                after.GetPort(portId),
                $"port {portId} outlived the node a third party destroyed"
            );
        }
    }

    // ---------------------------------------------------------------- third-party nodes
    [TestMethod]
    public async Task AMidiNode_ReportsNoChannelMap()
    {
        // A node that carries no audio has no channel map: its Props either lack the key or it
        // has no Props at all, and both spell the same empty answer rather than a failure.
        //
        // The MIDI node is made here rather than looked for. A session without a MIDI device - a
        // private one, a CI runner - has none, and a test that skipped there proved nothing on the
        // machines it runs on most. A filter with one MIDI port is how upstream's midi examples make
        // a MIDI node, and from the registry's side it is one like any other.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-tp-midimap",
            cts.Token
        );
        PipeWireContext ctx = ctxSession.Context;
        PipeWireRegistry reg = ctxSession.Registry;
        await using var filter = new PipeWireFilter(
            ctx,
            "pwnet_tp_midi",
            new Dictionary<string, string> { [PipeWireKeys.MediaClass] = "Midi/Sink" }
        );
        filter.AddEventPort(SpaDirection.Input, "midi_in", PipeWireEventFormat.Midi);
        uint filterNode = await filter.ConnectAsync(cancellationToken: cts.Token);

        PipeWireGraphSnapshot seen = await reg.WaitUntilAsync(
            g => g.GetNode(filterNode) is not null,
            cts.Token
        );
        // ! The graph held it when this was reached; without it the test fails here.
        PipeWireNode midi = seen.GetNode(filterNode)!;
        Assert.AreEqual("Midi/Sink", midi.MediaClass, "the filter did not publish as a MIDI node");

        await using PipeWireNodeProxy control = await reg.BindAsync(midi, cts.Token);
        Assert.IsEmpty(
            await control.GetChannelMapAsync(cts.Token),
            $"MIDI node {midi.Name} should not report audio channels"
        );
    }

    [TestMethod]
    [TestCategory("RequiresAudioRoute")]
    public async Task AThirdPartyNodeAppearsAndWeCanLinkToIt()
    {
        PwTools.Require();
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-tp-loopback",
            cts.Token
        );
        PipeWireRegistry reg = session.Registry;
        await SessionGates.RequireAudioRouteAsync(reg, cts.Token).ConfigureAwait(false);

        await using PwTools.Loopback loop = await PwTools.StartLoopbackAsync(
            "pwnet_tp_loop",
            cts.Token
        );

        // pw-loopback publishes a pair: input.NAME (Stream/Input/Audio) and output.NAME
        // (Stream/Output/Audio).
        PipeWireGraphSnapshot graph = await reg.WaitUntilAsync( // Both directions, not just "has any port". A loopback's input node publishes its
            // inputs first and its monitors a moment later, so wait for both directions,
            // not just any port.
            g =>
                g.Nodes.Any(n =>
                    n.Name == "input.pwnet_tp_loop"
                    && g.GetPortsForNode(n.Id, SpaDirection.Input).Any()
                    && g.GetPortsForNode(n.Id, SpaDirection.Output).Any()
                ) && g.Nodes.Any(n => n.Name == "output.pwnet_tp_loop"),
            cts.Token
        );

        PipeWireNode theirs = graph.Nodes.First(n => n.Name == "input.pwnet_tp_loop");
        PipeWireNode theirOutputSide = graph.Nodes.First(n => n.Name == "output.pwnet_tp_loop");

        // Identity parsed from a media.class we did not invent, on a node we did not create.
        Assert.AreEqual(PipeWireMediaKind.Audio, theirs.Media);
        Assert.AreEqual(
            PipeWireMediaFlow.Sink,
            theirs.Flow,
            "Stream/Input/Audio is the graph writing into it"
        );
        Assert.AreEqual(
            PipeWireMediaFlow.Source,
            theirOutputSide.Flow,
            "Stream/Output/Audio is the graph reading from it"
        );

        // Capability comes from ports, and the loopback input node has both: inputs to feed it
        // and monitors to read back from.
        Assert.IsTrue(graph.CanSendTo(theirs), "the loopback input must accept audio");
        Assert.IsTrue(graph.CanCaptureFrom(theirs), "and expose monitors to read it back");

        PipeWirePort theirInput = graph
            .GetPortsForNode(theirs.Id, SpaDirection.Input)
            .OrderBy(p => p.Id)
            .First();

        PipeWireNode ours = await reg.CreateVirtualSinkAsync(
            "Feeder",
            new() { Name = "pwnet_tp_feeder" },
            cts.Token
        );
        PipeWireGraphSnapshot ready = await WaitForPortsAsync(reg, ours.Id, cts.Token);
        PipeWirePort ourOutput = ready
            .GetPortsForNode(ours.Id, SpaDirection.Output)
            .OrderBy(p => p.Id)
            .First();

        PipeWireLink link = await reg.CreateLinkAsync(
            ourOutput,
            theirInput,
            cancellationToken: cts.Token
        );

        Assert.IsNotNull(reg.Current.GetLink(link.Id));
        // ! The graph held it when this was reached; without it the test fails here.
        Assert.AreEqual(
            theirs.Id,
            reg.Current.GetLink(link.Id)!.InputNodeId,
            "the link must land on the third-party node we targeted"
        );
    }

    [TestMethod]
    [TestCategory("RequiresAudioRoute")]
    public async Task AThirdPartyNodeDisappearing_TakesItsPortsAndLinksWithIt()
    {
        PwTools.Require();
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-tp-vanish",
            cts.Token
        );
        PipeWireRegistry reg = session.Registry;
        await SessionGates.RequireAudioRouteAsync(reg, cts.Token).ConfigureAwait(false);

        uint theirNode;
        {
            await using PwTools.Loopback loop = await PwTools.StartLoopbackAsync(
                "pwnet_tp_vanish",
                cts.Token
            );

            PipeWireGraphSnapshot graph = await reg.WaitUntilAsync(
                g =>
                    g.Nodes.Any(n =>
                        n.Name == "input.pwnet_tp_vanish" && g.GetPortsForNode(n.Id).Length > 0
                    ),
                cts.Token
            );

            theirNode = graph.Nodes.First(n => n.Name == "input.pwnet_tp_vanish").Id;
            Assert.IsNotEmpty(
                graph.GetPortsForNode(theirNode),
                "the node must have ports before we can prove they leave with it"
            );
        } // the loopback process is killed here

        PipeWireGraphSnapshot after = await reg.WaitUntilAsync(
            g => g.GetNode(theirNode) is null,
            cts.Token
        );

        Assert.IsEmpty(
            after.GetPortsForNode(theirNode),
            "a third party going away must not leave its ports in our graph"
        );
    }

    // ---------------------------------------------------------------- concurrent editing
    [TestMethod]
    public async Task AThirdPartyChurningLinks_KeepsOurSnapshotConsistent()
    {
        PwTools.Require();
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-tp-churn",
            cts.Token
        );
        PipeWireRegistry reg = session.Registry;
        (PipeWireNode a, PipeWireNode b, PipeWireGraphSnapshot ready) = await TwoNodesAsync(
            reg,
            "pwnet_tp_ca",
            "pwnet_tp_cb",
            cts.Token
        );

        PipeWirePort output = ready
            .GetPortsForNode(a.Id, SpaDirection.Output)
            .OrderBy(p => p.Id)
            .First();
        PipeWirePort input = ready
            .GetPortsForNode(b.Id, SpaDirection.Input)
            .OrderBy(p => p.Id)
            .First();

        using var stop = new CancellationTokenSource();
        Exception? torn = null;
        long reads = 0;

        // A dedicated thread rather than a pool work item: the loop never awaits, so on the
        // pool it holds a worker for the whole test and the awaits below queue behind the
        // pool's thread injection.
        Task reader = Task.Factory.StartNew(
            () =>
            {
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        PipeWireGraphSnapshot g = reg.Current;
                        foreach (PipeWireLink link in g.Links)
                        {
                            if (!g.GetOutputLinksForPort(link.OutputPortId).Contains(link))
                            {
                                throw new InvalidOperationException(
                                    $"link {link.Id} missing from its own index"
                                );
                            }

                            if (!g.GetInputLinksForPort(link.InputPortId).Contains(link))
                            {
                                throw new InvalidOperationException(
                                    $"link {link.Id} missing from the input index"
                                );
                            }
                        }

                        Interlocked.Increment(ref reads);
                        Thread.Yield();
                    }
                }
                catch (Exception ex)
                {
                    torn ??= ex;
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );

        for (int i = 0; i < 6; i++)
        {
            await PwTools.LinkAsync(
                $"pwnet_tp_ca:{output.Name}",
                $"pwnet_tp_cb:{input.Name}",
                cts.Token
            );
            PipeWireGraphSnapshot on = await reg.WaitUntilAsync(
                g => g.GetOutputLinksForPort(output.Id).Length == 1,
                cts.Token
            );

            await PwTools.DisconnectAsync(
                on.GetOutputLinksForPort(output.Id).Single().Id,
                cts.Token
            );
            await reg.WaitUntilAsync(
                g => g.GetOutputLinksForPort(output.Id).Length == 0,
                cts.Token
            );
        }

        await stop.CancelAsync();
        await reader;

        Assert.IsNull(
            torn,
            $"a reader saw an inconsistent graph while a third party edited it: {torn}"
        );
        Assert.IsGreaterThan(
            50,
            Volatile.Read(ref reads),
            string.Create(CultureInfo.InvariantCulture, $"the reader barely ran ({reads} reads)")
        );
    }

    [TestMethod]
    public async Task OurViewOfLinks_MatchesPwLinkExactlyAfterChurn()
    {
        PwTools.Require();
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-tp-agree",
            cts.Token
        );
        PipeWireRegistry reg = session.Registry;
        (PipeWireNode a, PipeWireNode b, PipeWireGraphSnapshot ready) = await TwoNodesAsync(
            reg,
            "pwnet_tp_aa",
            "pwnet_tp_ab",
            cts.Token
        );

        PipeWirePort[] outputs =
        [
            .. ready.GetPortsForNode(a.Id, SpaDirection.Output).OrderBy(p => p.Id),
        ];
        PipeWirePort[] inputs =
        [
            .. ready.GetPortsForNode(b.Id, SpaDirection.Input).OrderBy(p => p.Id),
        ];

        // Wire both channels, one by each side, then compare the whole picture.
        PipeWireLink ourLink = await reg.CreateLinkAsync(
            outputs[0],
            inputs[0],
            cancellationToken: cts.Token
        );
        await PwTools.LinkAsync(
            $"pwnet_tp_aa:{outputs[1].Name}",
            $"pwnet_tp_ab:{inputs[1].Name}",
            cts.Token
        );

        PipeWireGraphSnapshot graph = await reg.WaitUntilAsync(
            g =>
                g.GetOutputLinksForPort(outputs[0].Id).Length == 1
                && g.GetOutputLinksForPort(outputs[1].Id).Length == 1,
            cts.Token
        );

        List<(uint Link, uint Output, uint Input)> theirs = await PwTools.ListLinksAsync(cts.Token);

        foreach (PipeWirePort port in outputs)
        {
            PipeWireLink mine = graph.GetOutputLinksForPort(port.Id).Single();
            (uint linkId, uint outputId, uint inputId) = theirs.FirstOrDefault(l =>
                l.Link == mine.Id
            );

            Assert.AreNotEqual(0u, linkId, $"pw-link does not know link {mine.Id}");
            Assert.AreEqual(mine.OutputPortId, outputId);
            Assert.AreEqual(mine.InputPortId, inputId);
        }

        Assert.IsNotNull(
            graph.GetLink(ourLink.Id),
            "our own link must still be there among theirs"
        );
    }

    private static Task<PipeWireGraphSnapshot> WaitForPortsAsync(
        PipeWireRegistry r,
        uint nodeId,
        CancellationToken ct
    ) => r.WaitUntilAsync(g => g.GetPortsForNode(nodeId).Length == 4, ct);

    // ---------------------------------------------------------------- helper
    private static async Task<(
        PipeWireNode A,
        PipeWireNode B,
        PipeWireGraphSnapshot Ready
    )> TwoNodesAsync(PipeWireRegistry reg, string nameA, string nameB, CancellationToken ct)
    {
        PipeWireNode a = await reg.CreateVirtualSinkAsync(nameA, new() { Name = nameA }, ct);
        PipeWireNode b = await reg.CreateVirtualSinkAsync(nameB, new() { Name = nameB }, ct);

        PipeWireGraphSnapshot ready = await reg.WaitUntilAsync(
            g => g.GetPortsForNode(a.Id).Length == 4 && g.GetPortsForNode(b.Id).Length == 4,
            ct
        );

        return (a, b, ready);
    }
}
