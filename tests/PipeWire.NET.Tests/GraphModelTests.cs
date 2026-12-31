using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// The graph model has no native dependency once the property strings have been read, so the
/// parsing and every snapshot query run on any OS without a daemon.
/// </summary>
[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class GraphModelTests : PipeWireTestBase
{
    [TestMethod]
    public void GetPortsForNode_ReturnsOnlyThatNodesPorts()
    {
        PipeWireGraphSnapshot graph = Build(
            nodes: [Announced.Node(1, ("node.name", "a")), Announced.Node(2, ("node.name", "b"))],
            ports:
            [
                Announced.Port(10, 1, SpaDirection.Output),
                Announced.Port(11, 1, SpaDirection.Input),
                Announced.Port(20, 2, SpaDirection.Input),
            ]
        );

        Assert.AreSequenceEqual(
            new uint[] { 10, 11 },
            [.. graph.GetPortsForNode(1).Select(p => p.Id)],
            Microsoft.VisualStudio.TestTools.UnitTesting.SequenceOrder.InAnyOrder
        );
        Assert.AreSequenceEqual(
            new uint[] { 20 },
            [.. graph.GetPortsForNode(2).Select(p => p.Id)],
            Microsoft.VisualStudio.TestTools.UnitTesting.SequenceOrder.InAnyOrder
        );
        Assert.IsEmpty(graph.GetPortsForNode(99));
    }

    [TestMethod]
    public void InputAndOutputLinks_AreNotTheSameSet()
    {
        // OutputLinks must filter on the output port, so both sides are checked separately.
        PipeWireGraphSnapshot graph = Build(
            ports:
            [
                Announced.Port(10, 1, SpaDirection.Output),
                Announced.Port(20, 2, SpaDirection.Input),
            ],
            links: [Announced.Link(100, 1, 10, 2, 20)]
        );

        Assert.HasCount(1, graph.GetOutputLinksForPort(10));
        Assert.IsEmpty(graph.GetInputLinksForPort(10));
        Assert.HasCount(1, graph.GetInputLinksForPort(20));
        Assert.IsEmpty(graph.GetOutputLinksForPort(20));
    }

    [TestMethod]
    public void LinkToAnAbsentPort_IsStillReachable()
    {
        // Resolving through ids rather than port objects means a link survives its port not yet
        // having been announced.
        PipeWireGraphSnapshot graph = Build(links: [Announced.Link(100, 1, 10, 2, 20)]);
        Assert.HasCount(1, graph.GetOutputLinksForPort(10));
        Assert.IsNull(graph.GetPort(10));
    }

    [TestMethod]
    public void GetLinksForNode_CoversBothDirections()
    {
        PipeWireGraphSnapshot graph = Build(
            ports:
            [
                Announced.Port(10, 1, SpaDirection.Output),
                Announced.Port(11, 1, SpaDirection.Input),
            ],
            links: [Announced.Link(100, 1, 10, 2, 20), Announced.Link(101, 3, 30, 1, 11)]
        );

        Assert.AreSequenceEqual(
            new uint[] { 100, 101 },
            [.. graph.GetLinksForNode(1).Select(l => l.Id)],
            Microsoft.VisualStudio.TestTools.UnitTesting.SequenceOrder.InAnyOrder
        );
    }

    [TestMethod]
    public void GetLinksForNode_DoesNotReportAnIntraNodeLinkTwice()
    {
        // A link whose two ends belong to the same node - an internal loopback - is reachable from
        // that node's input port and from its output port. Walking both must still describe one
        // link, or a caller counting connections double-counts exactly the case a filter creates.
        PipeWireGraphSnapshot graph = Build(
            nodes: [Announced.Node(1, ("node.name", "loopback"))],
            ports:
            [
                Announced.Port(10, 1, SpaDirection.Output),
                Announced.Port(11, 1, SpaDirection.Input),
            ],
            links: [Announced.Link(100, 1, 10, 1, 11)]
        );

        PipeWireLink[] links = [.. graph.GetLinksForNode(1)];

        Assert.HasCount(
            1,
            links,
            $"one link reported {links.Length} times; intra-node links are reachable from both ends"
        );
        Assert.AreEqual(100u, links[0].Id);
    }

    [TestMethod]
    public void GetLinksForNode_StillReportsBothSidesOfSeparateLinks()
    {
        // Deduplicating must not collapse genuinely distinct links.
        PipeWireGraphSnapshot graph = Build(
            ports:
            [
                Announced.Port(10, 1, SpaDirection.Output),
                Announced.Port(11, 1, SpaDirection.Input),
            ],
            links: [Announced.Link(100, 1, 10, 2, 20), Announced.Link(101, 3, 30, 1, 11)]
        );

        Assert.AreSequenceEqual(
            new uint[] { 100, 101 },
            [.. graph.GetLinksForNode(1).Select(l => l.Id)],
            Microsoft.VisualStudio.TestTools.UnitTesting.SequenceOrder.InAnyOrder
        );
    }

    [TestMethod]
    public void Getters_ReturnAnObjectOnlyAsWhatItIs()
    {
        PipeWireNode node = Announced.Node(1);
        PipeWirePort port = Announced.Port(10, 1, SpaDirection.Output);
        PipeWireLink link = Announced.Link(100, 1, 10, 2, 20);
        PipeWireGraphSnapshot graph = Build([node], [port], [link]);

        Assert.AreSame(node, graph.GetObject(1));
        Assert.AreSame(port, graph.GetObject(10));
        Assert.AreSame(link, graph.GetObject(100));
        Assert.IsNull(graph.GetObject(999));

        Assert.AreSame(node, graph.GetNode(1));
        Assert.AreSame(port, graph.GetPort(10));
        Assert.AreSame(link, graph.GetLink(100));
        Assert.IsNull(graph.GetNode(10), "a port id must not resolve as a node");
        Assert.IsNull(graph.GetPort(1));
        Assert.IsNull(graph.GetLink(1));
    }

    [TestMethod]
    public void Permissions_DecodeFromTheOctalBitsPipeWireReports()
    {
        // 0710 octal is what the daemon reported for a node we created.
        var node = new PipeWireNode(
            1,
            (PipeWirePermissions)Convert.ToUInt32("710", 8),
            3,
            PipeWireProperties.Empty
        );
        Assert.IsTrue(node.Permissions.HasFlag(PipeWirePermissions.Read));
        Assert.IsTrue(node.Permissions.HasFlag(PipeWirePermissions.Write));
        Assert.IsTrue(node.Permissions.HasFlag(PipeWirePermissions.Execute));
        Assert.IsTrue(node.Permissions.HasFlag(PipeWirePermissions.Metadata));
        Assert.IsFalse(node.Permissions.HasFlag(PipeWirePermissions.Link));
    }

    [TestMethod]
    public void EmptySnapshot_AnswersEverythingWithoutThrowing()
    {
        PipeWireGraphSnapshot graph = PipeWireGraphSnapshot.Empty;
        Assert.IsEmpty(graph.Nodes);
        Assert.IsNull(graph.GetNode(1));
        Assert.IsEmpty(graph.GetPortsForNode(1));
        Assert.IsEmpty(graph.GetLinksForNode(1));
        Assert.IsNull(graph.GetObject(1));
    }

    [TestMethod]
    public void PortDirectionHelpers_DoNotConflateControlWithDataFlow()
    {
        PipeWirePort control = Announced.Port(1, 1, SpaDirection.Input, control: true);
        PipeWirePort notify = Announced.Port(2, 1, SpaDirection.Output, control: true);

        Assert.IsFalse(control.IsDataInput, "a control port is not a data input");
        Assert.IsFalse(notify.IsDataOutput, "a notify port is not a data output");
    }

    [TestMethod]
    public void AControlPortFacingIn_IsNotOfferedAsADataInput()
    {
        // An adapter's control port reports port.direction=in, so anything picking the first
        // input port as a link endpoint picks it and the link fails negotiation with EINVAL.
        PipeWirePort control = Announced.Port(1, 1, SpaDirection.Input, control: true);
        PipeWirePort audio = Announced.Port(2, 1, SpaDirection.Input);

        Assert.IsFalse(control.IsDataInput, "a control port is not a data input");
        Assert.IsTrue(audio.IsDataInput);
        Assert.IsTrue(control.IsControl);

        PipeWireGraphSnapshot graph = Build(
            nodes: [Announced.Node(1, ("node.name", "a"))],
            ports: [control, audio]
        );

        Assert.IsTrue(graph.CanSendTo(graph.Nodes[0]));
        Assert.IsFalse(
            Build(nodes: [Announced.Node(1, ("node.name", "a"))], ports: [control])
                .CanSendTo(Announced.Node(1, ("node.name", "a"))),
            "a node whose only input is a control port cannot be sent media"
        );
    }

    [TestMethod]
    public void ManyThreadsTouchingALazyIndexAtOnce_BuildItExactlyOnce()
    {
        // A racing first touch must not tear, and must not rebuild the index per reader.
        const int Nodes = 4000;
        const int Threads = 32;

        var nodes = new PipeWireNode[Nodes];
        var ports = new PipeWirePort[Nodes];
        for (uint i = 0; i < Nodes; i++)
        {
            nodes[i] = Announced.Node(i + 1, ("node.name", $"n{i}"));
            ports[i] = Announced.Port(i + 100_000, i + 1, SpaDirection.Output);
        }

        PipeWireGraphSnapshot graph = Build(nodes, ports);
        using var start = new Barrier(Threads);
        object?[] builds = new object?[Threads];
        var failures = new ConcurrentQueue<string>();

        // Dedicated threads: a barrier across pool items waits on thread injection instead of racing.
        var workers = new Thread[Threads];
        for (int i = 0; i < Threads; i++)
        {
            int t = i;
            workers[t] = new Thread(() =>
            {
                start.SignalAndWait(TestContext.CancellationToken);

                for (uint n = 0; n < Nodes; n++)
                {
                    PipeWireNode? node = graph.GetNode(n + 1);
                    if (node is null || node.Id != n + 1)
                    {
                        failures.Enqueue(
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"thread {t} read {node?.Id.ToString(CultureInfo.InvariantCulture) ?? "null"} for node {n + 1}"
                            )
                        );
                        return;
                    }
                }

                // Each build allocates its own buckets, so array identity exposes a duplicate build.
                ImmutableArray<PipeWirePort> bucket = graph.GetPortsForNode(1);
                if (bucket.Length != 1 || bucket[0].Id != 100_000)
                {
                    failures.Enqueue(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"thread {t} read a bucket of {bucket.Length}"
                        )
                    );
                    return;
                }

                builds[t] = ImmutableCollectionsMarshal.AsArray(bucket);
            })
            {
                IsBackground = true,
                Name = string.Create(CultureInfo.InvariantCulture, $"lazy-index-{t}"),
            };

            workers[t].Start();
        }

        foreach (Thread worker in workers)
        {
            worker.Join();
        }

        Assert.IsTrue(failures.IsEmpty, string.Join("; ", failures));
        Assert.HasCount(
            1,
            builds.Distinct(ReferenceEqualityComparer.Instance),
            "every racing reader must share one index, not build its own"
        );
    }

    private static PipeWireGraphSnapshot Build(
        PipeWireNode[]? nodes = null,
        PipeWirePort[]? ports = null,
        PipeWireLink[]? links = null
    ) => new(1, [.. nodes ?? [], .. ports ?? [], .. links ?? []]);
}
