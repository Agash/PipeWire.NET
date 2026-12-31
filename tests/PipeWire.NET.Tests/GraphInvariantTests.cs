using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// What a published snapshot promises about itself, checked while the graph is changing.
/// </summary>
/// <remarks>
/// A snapshot is built from a stream of independent global events, and PipeWire removes a node
/// before the ports and links that referred to it. Any window where a snapshot has a port whose
/// node is gone is a window where a consumer resolving that reference gets null - so rather than
/// asserting one shape at rest, these check every snapshot published during churn.
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class GraphInvariantTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(60);

    [TestMethod]
    public async Task TheRegistryReportsEachGlobalOnce_EvenWhileTheObjectChanges()
    {
        // Why there is no registry-wide NodeChanged. pw_registry_events has exactly two entries,
        // global and global_remove, and the header describes global as notifying of a NEW object.
        // Property and info changes travel on a bound proxy's info event instead, so an aggregate
        // "something changed" event would mean holding a proxy for every object in the graph. A
        // patchbay watching a few hundred nodes would pay a proxy each to learn about the one it
        // cares about, so change notification is opt-in per object through BindNode and
        // InfoChanged. This pins the assumption that costs.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-global-once",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        var seen = new System.Collections.Concurrent.ConcurrentDictionary<uint, int>();
        void OnAdded(object? sender, PipeWireNode n) =>
            seen.AddOrUpdate(n.Id, 1, static (_, c) => c + 1);

        registry.NodeAdded += OnAdded;
        try
        {
            PipeWireNode source = await registry.CreateVirtualSinkAsync(
                "GlobalOnce",
                new()
                {
                    Name = string.Create(
                        CultureInfo.InvariantCulture,
                        $"pwnet_once_src_{Environment.ProcessId}_{Random.Shared.Next():x}"
                    ),
                },
                cts.Token
            );
            PipeWireNode sink = await registry.CreateVirtualSinkAsync(
                "GlobalOnce",
                new()
                {
                    Name = string.Create(
                        CultureInfo.InvariantCulture,
                        $"pwnet_once_sink_{Environment.ProcessId}_{Random.Shared.Next():x}"
                    ),
                },
                cts.Token
            );

            // Things that change a node without creating or destroying it: linking it, which
            // moves it out of idle, and writing a param, which the daemon applies to it.
            await using (PipeWireNodeProxy control = await registry.BindAsync(source, cts.Token))
            {
                await control.SetVolumeAsync(0.4f, cts.Token);
            }

            PipeWirePort[] outs = await PortsAsync(source.Id, SpaDirection.Output);
            PipeWirePort[] ins = await PortsAsync(sink.Id, SpaDirection.Input);

            async Task<PipeWirePort[]> PortsAsync(uint nodeId, SpaDirection direction)
            {
                while (true)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    await registry.ReadyAsync(cts.Token);

                    PipeWirePort[] found =
                    [
                        .. registry
                            .Current.GetPortsForNode(nodeId)
                            .Where(p => p.Direction == direction),
                    ];
                    if (found.Length > 0)
                    {
                        return found;
                    }
                }
            }

            PipeWireLink link = await registry.CreateLinkAsync(
                outs[0],
                ins[0],
                cancellationToken: cts.Token
            );

            await registry.ReadyAsync(cts.Token);

            Assert.AreEqual(
                1,
                seen.GetValueOrDefault(source.Id),
                "the registry announced a node more than once, so it does carry updates and "
                    + "the graph could raise a change event without binding anything"
            );

            await registry.DestroyAsync(link.Id, cts.Token);
            await registry.DestroyAsync(source.Id, cts.Token);
            await registry.DestroyAsync(sink.Id, cts.Token);
        }
        finally
        {
            registry.NodeAdded -= OnAdded;
        }
    }

    [TestMethod]
    public async Task DanglingReferencesSeenDuringChurn_DoNotSurviveIt()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-invariant",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;

        var observed = new ConcurrentQueue<(long Version, List<string> Broken)>();
        int snapshots = 0;

        void OnChanged(object? sender, PipeWireGraphSnapshot g)
        {
            Interlocked.Increment(ref snapshots);
            List<string> broken = DanglingReferences(g);
            if (broken.Count > 0)
            {
                observed.Enqueue((g.Version, broken));
            }
        }

        registry.GraphChanged += OnChanged;
        try
        {
            for (int round = 0; round < 25; round++)
            {
                PipeWireNode node = await registry.CreateVirtualSinkAsync(
                    "Invariant",
                    new()
                    {
                        Name = string.Create(
                            CultureInfo.InvariantCulture,
                            $"pwnet_inv_{Environment.ProcessId}_{round}_{Random.Shared.Next():x}"
                        ),
                    },
                    cts.Token
                );

                await registry.DestroyAsync(node.Id, cts.Token);
            }

            await registry.ReadyAsync(cts.Token);
        }
        finally
        {
            registry.GraphChanged -= OnChanged;
        }

        Assert.IsGreaterThan(
            0,
            Volatile.Read(ref snapshots),
            "the churn published no snapshots to check"
        );

        // Not asserted per snapshot: a node and its ports are removed by separate global_remove
        // events, so a snapshot published between them legitimately shows ports whose node is
        // already gone. What must hold is that none of it survives the churn. The mid-churn
        // observations are carried into the failure message, because "the settled graph has a
        // dangling port" is only diagnosable alongside when that reference first appeared.
        List<string> settled = DanglingReferences(registry.Current);
        Assert.IsEmpty(
            settled,
            $"the settled graph has dangling references: {string.Join("; ", settled)}. "
                + string.Create(
                    CultureInfo.InvariantCulture,
                    $"{observed.Count} of {Volatile.Read(ref snapshots)} snapshots dangled mid-churn"
                )
                + (
                    observed.TryPeek(out (long Version, List<string> Broken) first)
                        ? string.Create(
                            CultureInfo.InvariantCulture,
                            $", first at version {first.Version}: {string.Join("; ", first.Broken)}"
                        )
                        : string.Empty
                )
        );
    }

    [TestMethod]
    public async Task ASnapshotHeldAcrossChurn_KeepsEveryReferenceItCouldResolveWhenTaken()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-invariant-held",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;

        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "Held",
            new()
            {
                Name = string.Create(
                    CultureInfo.InvariantCulture,
                    $"pwnet_held_{Environment.ProcessId}_{Random.Shared.Next():x}"
                ),
            },
            cts.Token
        );

        // Wait for the node's ports, so the snapshot has references worth resolving.
        while (registry.Current.GetPortsForNode(node.Id).Length < 4)
        {
            cts.Token.ThrowIfCancellationRequested();
            await registry.ReadyAsync(cts.Token);
        }

        PipeWireGraphSnapshot held = registry.Current;
        ImmutableArray<PipeWirePort> ports = held.GetPortsForNode(node.Id);
        Assert.IsGreaterThanOrEqualTo(4, ports.Length);

        // The object it described goes away underneath it. A snapshot is immutable, so everything
        // it could answer before must still answer the same afterwards.
        await registry.DestroyAsync(node.Id, cts.Token);
        await registry.ReadyAsync(cts.Token);

        Assert.IsNotNull(held.GetNode(node.Id), "a held snapshot lost a node it had");
        Assert.HasCount(
            ports.Length,
            held.GetPortsForNode(node.Id),
            "a held snapshot lost ports it had"
        );
        Assert.IsEmpty(
            DanglingReferences(held),
            "a held snapshot developed dangling references after the graph moved on"
        );
    }

    /// <summary>Every dangling reference in one snapshot, as readable text.</summary>
    private static List<string> DanglingReferences(PipeWireGraphSnapshot g)
    {
        var broken = new List<string>();

        foreach (PipeWirePort port in g.Ports)
        {
            if (g.GetNode(port.NodeId) is null)
            {
                broken.Add($"port {port.Id} refers to absent node {port.NodeId}");
            }
        }

        foreach (PipeWireLink link in g.Links)
        {
            if (g.GetNode(link.InputNodeId) is null)
            {
                broken.Add($"link {link.Id} refers to absent input node {link.InputNodeId}");
            }

            if (g.GetNode(link.OutputNodeId) is null)
            {
                broken.Add($"link {link.Id} refers to absent output node {link.OutputNodeId}");
            }
        }

        return broken;
    }
}
