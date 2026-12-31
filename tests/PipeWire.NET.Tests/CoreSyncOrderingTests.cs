using System.Collections.Immutable;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Interop;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// The ordering guarantee everything else in the library rests on.
/// </summary>
/// <remarks>
/// PipeWire processes a client's requests and the events they produce in order, so a round-trip is
/// a barrier: once its <c>done</c> arrives, every event caused by anything issued before it has
/// already been dispatched. That is what lets a caller do work and then read <see
/// cref="PipeWireRegistry.Current"/> instead of polling for the result to show up.
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class CoreSyncOrderingTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(60);

    [TestMethod]
    public async Task AfterARoundTrip_EveryObjectCreatedBeforeItIsInTheGraph()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-order-create",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        var created = new List<uint>();
        for (int i = 0; i < 12; i++)
        {
            PipeWireNode node = await registry.CreateVirtualSinkAsync(
                "Ordering",
                new() { Name = GraphSession.UniqueName("pwnet_order") },
                cts.Token
            );

            created.Add(node.Id);
        }

        // One barrier, no polling. Every creation happened before it, so every node has to be
        // visible the moment it returns.
        await registry.ReadyAsync(cts.Token);

        PipeWireGraphSnapshot graph = registry.Current;
        foreach (uint id in created)
        {
            Assert.IsNotNull(
                graph.GetNode(id),
                $"node {id} was created before the barrier but is absent after it"
            );
        }

        foreach (uint id in created)
        {
            await registry.DestroyAsync(id, cts.Token);
        }

        await registry.ReadyAsync(cts.Token);

        PipeWireGraphSnapshot after = registry.Current;
        foreach (uint id in created)
        {
            Assert.IsNull(
                after.GetNode(id),
                $"node {id} was removed before the barrier but is present after it"
            );
        }
    }

    [TestMethod]
    public async Task AfterARoundTrip_ALinkAndItsPortsAreAllVisibleTogether()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-order-link",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode source = await registry.CreateVirtualSinkAsync(
            "OrderSrc",
            new() { Name = GraphSession.UniqueName("pwnet_order_src") },
            cts.Token
        );
        PipeWireNode sink = await registry.CreateVirtualSinkAsync(
            "OrderSink",
            new() { Name = GraphSession.UniqueName("pwnet_order_sink") },
            cts.Token
        );

        ImmutableArray<PipeWirePort> outputs = await PortsAsync(
            registry,
            source.Id,
            SpaDirection.Output,
            cts.Token
        );
        ImmutableArray<PipeWirePort> inputs = await PortsAsync(
            registry,
            sink.Id,
            SpaDirection.Input,
            cts.Token
        );

        PipeWireLink link = await registry.CreateLinkAsync(
            outputs[0],
            inputs[0],
            cancellationToken: cts.Token
        );
        await registry.ReadyAsync(cts.Token);

        // The link and both endpoints were all caused before the barrier, so the graph must be
        // able to resolve the whole path - not the link alone.
        PipeWireGraphSnapshot graph = registry.Current;
        Assert.IsNotNull(graph.GetLink(link.Id));
        Assert.IsNotNull(graph.GetNode(link.OutputNodeId));
        Assert.IsNotNull(graph.GetNode(link.InputNodeId));
        Assert.IsTrue(
            graph.GetLinksForNode(source.Id).Any(l => l.Id == link.Id),
            "the link is not reachable from the node it starts at"
        );

        await registry.DestroyAsync(link.Id, cts.Token);
        await registry.DestroyAsync(source.Id, cts.Token);
        await registry.DestroyAsync(sink.Id, cts.Token);
    }

    [TestMethod]
    public async Task AMetadataWriteReachesASecondClient_ButNotBecauseOfABarrier()
    {
        // A round trip orders one connection against the daemon and nothing else. The default store
        // is served by the session manager, a third process, so a write travels
        // writer -> daemon -> session manager -> daemon -> reader, and neither client's barrier
        // creates a happens-before with the middle hop. What can be relied on is that the change
        // arrives, so that is what is waited for; the timeout is the assertion.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession aSession = await GraphSession.ConnectAsync(
            "pwnet-order-meta-a",
            cts.Token
        );
        PipeWireRegistry ra = aSession.Registry;
        await using GraphSession bSession = await GraphSession.ConnectAsync(
            "pwnet-order-meta-b",
            cts.Token
        );
        PipeWireRegistry rb = bSession.Registry;
        PipeWireMetadataProxy? writer = await ra.BindMetadataAsync("default", cts.Token);
        PipeWireMetadataProxy? reader = await rb.BindMetadataAsync("default", cts.Token);
        if (writer is null || reader is null)
        {
            Assert.Inconclusive("no session manager, so no default store.");
        }

        await using (writer)
        await using (reader)
        {
            string key = GraphSession.UniqueName("pwnet.order");
            try
            {
                string? seen = await MetadataRelay.AwaitRelayAsync(
                    reader,
                    key,
                    () => writer.SetAsync(key, "v", cancellationToken: cts.Token),
                    cts.Token
                );

                Assert.AreEqual(
                    "v",
                    seen,
                    "the reader was told about the write, with the wrong value"
                );
                Assert.AreEqual(
                    "v",
                    reader.Get(key),
                    "the change was raised but the store it came from does not hold it"
                );
            }
            finally
            {
                await writer.SetAsync(key, value: null, cancellationToken: CancellationToken.None);
            }
        }
    }

    [TestMethod]
    public async Task ARoundTrip_OrdersOnlyItsOwnConnection()
    {
        // The half of the contract that does hold: everything this connection sent before the
        // barrier has been processed by the daemon when the barrier completes. A global created
        // before it is therefore in our own registry by then, with no polling.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-order-own",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry registry = session.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "Barrier",
            new() { Name = GraphSession.UniqueName("pwnet_barrier") },
            cts.Token
        );

        await CoreSync.RoundTripAsync(ctx, cts.Token);

        Assert.IsNotNull(
            registry.Current.GetNode(node.Id),
            "a global created before the barrier is not in the graph after it"
        );

        await registry.DestroyAsync(node.Id, cts.Token);
    }

    private static async Task<ImmutableArray<PipeWirePort>> PortsAsync(
        PipeWireRegistry registry,
        uint nodeId,
        SpaDirection direction,
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await registry.ReadyAsync(cancellationToken);

            // Monitors included. A null-audio-sink has playback inputs and monitor outputs only, so
            // excluding monitors leaves the output side with nothing and waits for ever.
            ImmutableArray<PipeWirePort> ports =
            [
                .. registry.Current.GetPortsForNode(nodeId).Where(p => p.Direction == direction),
            ];

            if (ports.Length >= 1)
            {
                return ports;
            }
        }
    }
}
