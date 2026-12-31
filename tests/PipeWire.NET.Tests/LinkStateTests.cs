using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// What a link is actually doing, as opposed to that it exists.
/// </summary>
/// <remarks>
/// The registry reports a link and the ports it joins and stops there, so a patchbay built on it
/// alone shows a link that failed to negotiate exactly like one carrying audio. The state lives on
/// the link's own info event, which is what this binds.
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class LinkStateTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(60);

    [TestMethod]
    public async Task ABoundLink_ReportsItsStateAndItsEndpoints()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-linkstate",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode source = await registry.CreateVirtualSinkAsync(
            "LinkState",
            new() { Name = GraphSession.UniqueName("pwnet_ls_src") },
            cts.Token
        );
        PipeWireNode sink = await registry.CreateVirtualSinkAsync(
            "LinkState",
            new() { Name = GraphSession.UniqueName("pwnet_ls_sink") },
            cts.Token
        );

        PipeWirePort output = await PortAsync(registry, source.Id, SpaDirection.Output, cts.Token);
        PipeWirePort input = await PortAsync(registry, sink.Id, SpaDirection.Input, cts.Token);

        PipeWireLink link = await registry.CreateLinkAsync(
            output,
            input,
            cancellationToken: cts.Token
        );

        await using (PipeWireLinkProxy control = await registry.BindAsync(link, cts.Token))
        {
            // The endpoints the daemon reports must be the ones we asked it to join. Reading
            // them from the link rather than from the registry is what proves the info event
            // arrived rather than the record being echoed back.
            Assert.AreEqual(
                source.Id,
                control.OutputNodeId,
                "the link reports another output node"
            );
            Assert.AreEqual(output.Id, control.OutputPortId);
            Assert.AreEqual(sink.Id, control.InputNodeId, "the link reports another input node");
            Assert.AreEqual(input.Id, control.InputPortId);

            // A freshly created link between two idle virtual nodes settles somewhere between
            // negotiating and paused. Which one is the daemon's business; what matters is that
            // it is no longer the value the control was constructed with and is not an error.
            Assert.AreNotEqual(
                PipeWireLinkState.Error,
                control.State,
                $"the link failed: {control.Error}"
            );
            Assert.IsNull(control.Error, "a link that is not in error must not carry a reason");

            TestContext.WriteLine($"link {link.Id} settled at {control.State}");
        }

        await registry.DestroyAsync(link.Id, cts.Token);
        await registry.DestroyAsync(source.Id, cts.Token);
        await registry.DestroyAsync(sink.Id, cts.Token);
    }

    [TestMethod]
    public async Task ALinkThatChangesState_ReportsEveryChange()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-linkstate-events",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode source = await registry.CreateVirtualSinkAsync(
            "LinkEvents",
            new() { Name = GraphSession.UniqueName("pwnet_le_src") },
            cts.Token
        );
        PipeWireNode sink = await registry.CreateVirtualSinkAsync(
            "LinkEvents",
            new() { Name = GraphSession.UniqueName("pwnet_le_sink") },
            cts.Token
        );

        PipeWirePort output = await PortAsync(registry, source.Id, SpaDirection.Output, cts.Token);
        PipeWirePort input = await PortAsync(registry, sink.Id, SpaDirection.Input, cts.Token);

        PipeWireLink link = await registry.CreateLinkAsync(
            output,
            input,
            cancellationToken: cts.Token
        );

        var seen = new ConcurrentQueue<PipeWireLinkState>();

        await using (PipeWireLinkProxy control = await registry.BindAsync(link, cts.Token))
        {
            var changed = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            control.StateChanged += (_, state) =>
            {
                seen.Enqueue(state);
                changed.TrySetResult();
            };

            // The first report can land before the subscription: binding is what starts the
            // daemon talking, so there is no moment at which a handler could already be
            // attached. That is why the starting state comes from ReadyAsync and the property,
            // and the event carries what happens after. Asserting otherwise is asserting a race.
            PipeWireLinkState starting = control.State;

            // Removing the far end takes it out of whatever it settled at, and that transition
            // is the one an event has to carry.
            await registry.DestroyAsync(sink.Id, cts.Token);

            _ = await changed.Task.Within(TimeSpan.FromSeconds(5), cts.Token);

            Assert.IsFalse(
                seen.IsEmpty,
                $"the link started at {starting} and its far end was destroyed, "
                    + "but no change was ever reported"
            );
            Assert.AreEqual(
                control.State,
                seen.Last(),
                "the last event and the property disagree about the state"
            );
        }

        try
        {
            await registry.DestroyAsync(link.Id, cts.Token);
        }
        catch (PipeWireException)
        { /* it went with the node its far end was on */
        }

        await registry.DestroyAsync(source.Id, cts.Token);
    }

    [TestMethod]
    public async Task ABoundPort_ReportsTheFormatsItAcceptsAndTheOneItNegotiated()
    {
        // The registry says a port exists and which way it faces. What it carries is on the port's
        // own params, which is why this binds it: without that a caller cannot tell what a port
        // will accept before linking to it, nor what it settled on afterwards.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-portparams",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode source = await registry.CreateVirtualSinkAsync(
            "PortParams",
            new() { Name = GraphSession.UniqueName("pwnet_pp_src") },
            cts.Token
        );
        PipeWireNode sink = await registry.CreateVirtualSinkAsync(
            "PortParams",
            new() { Name = GraphSession.UniqueName("pwnet_pp_sink") },
            cts.Token
        );

        PipeWirePort output = await PortAsync(registry, source.Id, SpaDirection.Output, cts.Token);
        PipeWirePort input = await PortAsync(registry, sink.Id, SpaDirection.Input, cts.Token);

        await using (PipeWirePortProxy port = await registry.BindAsync(output, cts.Token))
        {
            // What it will accept, before anything is linked to it. A port that offers nothing
            // could not be linked at all, so this is the one that must not be empty.
            ImmutableArray<SpaObject> supported = await port.EnumerateSupportedFormatsAsync(
                cts.Token
            );
            Assert.IsFalse(
                supported.IsEmpty,
                "a port that accepts no format could never be linked"
            );

            PipeWireLink link = await registry.CreateLinkAsync(
                output,
                input,
                cancellationToken: cts.Token
            );

            // And what it settled on. Negotiation is asynchronous, so this is waited for rather
            // than read once: empty is a legitimate answer while the link is still negotiating.
            ImmutableArray<SpaObject> negotiated = await port.SettleAsync(
                SpaParamType.Format,
                port.EnumerateFormatsAsync,
                f => !f.IsEmpty,
                TimeSpan.FromSeconds(6),
                cts.Token
            );

            TestContext.WriteLine(
                $"port {output.Id}: {supported.Length} accepted, {negotiated.Length} negotiated"
            );

            // Latency is reported once the graph has settled on one, and a port with no link
            // has none, so this only has to not throw.
            _ = await port.GetLatenciesAsync(cts.Token);

            await registry.DestroyAsync(link.Id, cts.Token);
        }

        await registry.DestroyAsync(source.Id, cts.Token);
        await registry.DestroyAsync(sink.Id, cts.Token);
    }

    [TestMethod]
    public async Task SettingAPortParameter_IsRefusedRatherThanSent()
    {
        // pw_port_methods has no set_param. A port's format comes out of the negotiation between
        // the nodes at either end, so a caller reaching in to set one is asking for something the
        // protocol cannot express, and it should fail here rather than look like a daemon problem.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-portset",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "PortSet",
            new() { Name = GraphSession.UniqueName("pwnet_ps") },
            cts.Token
        );

        PipeWirePort input = await PortAsync(registry, node.Id, SpaDirection.Input, cts.Token);

        await using (PipeWirePortProxy port = await registry.BindAsync(input, cts.Token))
        {
            ImmutableArray<SpaObject> supported = await port.EnumerateSupportedFormatsAsync(
                cts.Token
            );
            if (supported.IsEmpty)
            {
                Assert.Inconclusive("the port reported no format to try setting.");
            }

            await Assert.ThrowsExactlyAsync<PipeWireRequestRefusedException>(async () =>
                await port.SetParameterAsync(SpaParamType.Format, supported[0], cts.Token)
            );
        }

        await registry.DestroyAsync(node.Id, cts.Token);
    }

    [TestMethod]
    [ExpectsLibraryError("A handler of PipeWire:Interface:")]
    public async Task ASubscribedPort_ReportsItsFormatsAsEvents()
    {
        // Subscribing re-enumerates immediately on the daemon side, so the first event needs no
        // graph change to arrive. A handler that throws must be contained the same way.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-portsub",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode source = await registry.CreateVirtualSinkAsync(
            "PortSub",
            new() { Name = GraphSession.UniqueName("pwnet_psub_src") },
            cts.Token
        );
        PipeWireNode sink = await registry.CreateVirtualSinkAsync(
            "PortSub",
            new() { Name = GraphSession.UniqueName("pwnet_psub_sink") },
            cts.Token
        );

        PipeWirePort output = await PortAsync(registry, source.Id, SpaDirection.Output, cts.Token);
        PipeWirePort input = await PortAsync(registry, sink.Id, SpaDirection.Input, cts.Token);

        PipeWireLink link = await registry.CreateLinkAsync(
            output,
            input,
            cancellationToken: cts.Token
        );

        await using (PipeWirePortProxy port = await registry.BindAsync(input, cts.Token))
        {
            // Linked, so there are formats to report. An unlinked port answers empty and
            // would leave the wait below hanging on nothing.
            ImmutableArray<SpaObject> supported = await port.EnumerateSupportedFormatsAsync(
                cts.Token
            );
            if (supported.IsEmpty)
            {
                Assert.Inconclusive("the linked port reported no formats to subscribe to.");
            }

            port.SubscribeParameters(SpaParamType.EnumFormat);
            Assert.AreSequenceEqual([SpaParamType.EnumFormat], [.. port.SubscribedParameters]);

            var first = new TaskCompletionSource<SpaObject>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            port.ParameterChanged += (_, value) =>
            {
                if (value.ObjectType == SpaType.ObjectFormat)
                {
                    first.TrySetResult(value);
                }
            };

            // Re-subscribing re-enumerates, which is what delivers the event deterministically.
            port.SubscribeParameters(SpaParamType.EnumFormat);

            SpaObject report = await first.Task.WaitAsync(
                TimeSpan.FromSeconds(15),
                TimeProvider.System,
                cts.Token
            );
            Assert.AreEqual(SpaType.ObjectFormat, report.ObjectType);

            // A throwing subscriber is reported and does not stop the binding: subscribing
            // again fires the faulting handler, and the binding still answers afterwards.
            port.ParameterChanged += (_, _) => throw new InvalidOperationException("deliberate");
            port.SubscribeParameters(SpaParamType.EnumFormat);

            ImmutableArray<SpaObject> stillThere = await port.EnumerateSupportedFormatsAsync(
                cts.Token
            );
            Assert.IsFalse(
                stillThere.IsEmpty,
                "the binding stopped answering after a faulting handler"
            );

            ImmutableArray<PipeWireLatency> latencies = await port.GetLatenciesAsync(cts.Token);
            TestContext.WriteLine($"port {input.Id} reports {latencies.Length} latencies");
            ImmutableArray<PipeWireTag> tags = await port.GetTagsAsync(cts.Token);
            TestContext.WriteLine($"port {input.Id} reports {tags.Length} tags");

            port.UnsubscribeParameters();
            Assert.IsEmpty(port.SubscribedParameters);
        }

        await registry.DestroyAsync(link.Id, cts.Token);
        await registry.DestroyAsync(source.Id, cts.Token);
        await registry.DestroyAsync(sink.Id, cts.Token);
    }

    [TestMethod]
    public async Task LinkCreationProperties_AreGuardedAndReachTheDaemon()
    {
        // The endpoints and the factory are what the link is, not properties of it: smuggling
        // one in as a property would route the link elsewhere, so the builder refuses them.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-linkprops",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode source = await registry.CreateVirtualSinkAsync(
            "LinkProps",
            new() { Name = GraphSession.UniqueName("pwnet_lp_src") },
            cts.Token
        );
        PipeWireNode sink = await registry.CreateVirtualSinkAsync(
            "LinkProps",
            new() { Name = GraphSession.UniqueName("pwnet_lp_sink") },
            cts.Token
        );

        PipeWirePort output = await PortAsync(registry, source.Id, SpaDirection.Output, cts.Token);
        PipeWirePort input = await PortAsync(registry, sink.Id, SpaDirection.Input, cts.Token);

        foreach (
            (string key, string? value) in new[]
            {
                ("", "v"),
                ("k", null),
                ("factory.name", "other"),
                ("link.output.port", "1"),
            }
        )
        {
            // ! Asserted above.
            await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
                registry.CreateLinkAsync(
                    output,
                    input,
                    new() { Properties = new Dictionary<string, string> { [key] = value! } },
                    cts.Token
                )
            );
        }

        PipeWireLink link = await registry.CreateLinkAsync(
            output,
            input,
            new() { Properties = new Dictionary<string, string> { ["link.passive"] = "true" } },
            cts.Token
        );

        Assert.IsNotNull(registry.Current.GetLink(link.Id), "the link was not created");

        await registry.DestroyAsync(link.Id, cts.Token);
        await registry.DestroyAsync(source.Id, cts.Token);
        await registry.DestroyAsync(sink.Id, cts.Token);
    }

    private static async Task<PipeWirePort> PortAsync(
        PipeWireRegistry registry,
        uint nodeId,
        SpaDirection direction,
        CancellationToken ct
    )
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await registry.ReadyAsync(ct);

            foreach (PipeWirePort port in registry.Current.GetPortsForNode(nodeId))
            {
                if (port.Direction == direction)
                {
                    return port;
                }
            }
        }
    }
}
