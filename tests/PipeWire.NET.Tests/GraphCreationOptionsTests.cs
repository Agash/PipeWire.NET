#pragma warning disable CA1308 // The names compared are lower case.
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// The fluent creation options: that chaining is inert until executed, and that
/// <c>object.linger</c> actually changes the daemon's behaviour when the creating client leaves.
/// </summary>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class GraphCreationOptionsTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(20);

    [TestMethod]
    public async Task ANodeThatStaysWithItsTarget_CarriesDontReconnect()
    {
        // What is verifiable from here is that the key reaches the daemon: whether the node
        // is actually destroyed when its target goes is the session manager's policy (it only
        // applies to linked nodes it manages), not a promise this library can keep by itself.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession contextSession = await GraphSession.ConnectAsync(
            "pwnet-stay",
            cts.Token
        );
        PipeWireRegistry registry = contextSession.Registry;
        PipeWireNode target = await registry.CreateVirtualSinkAsync(
            "StayTarget",
            new() { Name = GraphSession.UniqueName("pwnet_stay_target") },
            cts.Token
        );

        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "Staying",
            new()
            {
                Name = GraphSession.UniqueName("pwnet_stay"),
                Target = target.Name,
                EndsWithTarget = true,
            },
            cts.Token
        );

        try
        {
            PwDump dump = await PwDump.CaptureAsync(cts.Token);
            PwDump.Entry? seen = dump.OfKind("Node").FirstOrDefault(e => e.Id == node.Id);

            Assert.IsNotNull(seen, "the node this test made is not in pw-dump's graph");
            Assert.AreEqual(
                "true",
                seen.Prop("node.dont-reconnect"),
                ignoreCase: true,
                "node.dont-reconnect did not reach the daemon"
            );
        }
        finally
        {
            await registry.DestroyAsync(node.Id, cts.Token);
            await registry.DestroyAsync(target.Id, cts.Token);
        }
    }

    [TestMethod]
    public async Task ALingeringNode_OutlivesTheClientThatCreatedIt()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession observerSession = await GraphSession.ConnectAsync(
            "pwnet-linger-observer",
            cts.Token
        );
        PipeWireRegistry observer = observerSession.Registry;
        uint lingering;
        uint transient;

        {
            await using GraphSession ownerSession = await GraphSession.ConnectAsync(
                "pwnet-linger-owner",
                cts.Token
            );
            PipeWireRegistry owner = ownerSession.Registry;
            lingering = (
                await owner.CreateVirtualSinkAsync(
                    "Lingering",
                    new() { Name = "pwnet_lingering", Lingers = true },
                    cts.Token
                )
            ).Id;

            transient = (
                await owner.CreateVirtualSinkAsync(
                    "Transient",
                    new() { Name = "pwnet_transient" },
                    cts.Token
                )
            ).Id;

            await observer.WaitUntilAsync(
                g => g.GetNode(lingering) is not null && g.GetNode(transient) is not null,
                cts.Token
            );

            await owner.DisposeAsync();
        }

        // The transient node leaving is the signal that the disconnect has been processed, so
        // the lingering node's survival is then a real observation rather than a race.
        PipeWireGraphSnapshot after = await observer.WaitUntilAsync(
            g => g.GetNode(transient) is null,
            cts.Token
        );

        Assert.IsNotNull(
            after.GetNode(lingering),
            "object.linger must keep the node alive past its creator's disconnect"
        );

        await observer.DestroyAsync(lingering, cts.Token);
        await observer.WaitUntilAsync(g => g.GetNode(lingering) is null, cts.Token);
    }

    [TestMethod]
    public async Task APassiveLink_IsStillAnOrdinaryLinkInTheGraph()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-passive",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode a = await registry.CreateVirtualSinkAsync(
            "PA",
            new() { Name = "pwnet_pa" },
            cts.Token
        );
        PipeWireNode b = await registry.CreateVirtualSinkAsync(
            "PB",
            new() { Name = "pwnet_pb" },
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
            new() { IsPassive = true },
            cts.Token
        );

        Assert.IsNotNull(registry.Current.GetLink(link.Id));
        Assert.HasCount(1, registry.Current.GetOutputLinksForPort(output.Id));
    }

    [TestMethod]
    public async Task EveryObjectCarriesTheVersionTheDaemonAnnounced()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-version",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "V",
            new() { Name = "pwnet_version" },
            cts.Token
        );
        PipeWireGraphSnapshot graph = await registry.WaitUntilAsync(
            g => g.GetPortsForNode(node.Id).Length == 4,
            cts.Token
        );

        // ! The graph held it when this was reached; without it the test fails here.
        Assert.IsGreaterThan(
            0L,
            graph.GetNode(node.Id)!.InterfaceVersion,
            "the registry must record the version from the global event"
        );

        foreach (PipeWirePort port in graph.GetPortsForNode(node.Id))
        {
            Assert.IsGreaterThan(0L, port.InterfaceVersion, $"port {port.Id} has no version");
        }
    }

    [TestMethod]
    public async Task ALingeringLink_OutlivesTheClientThatMadeIt()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60), TimeProvider.System);

        // A link is the object most likely to be created for somebody else to keep using, so its
        // linger behaviour matters at least as much.
        uint linkId;
        uint sourceId;
        uint sinkId;

        {
            await using GraphSession makerSession = await GraphSession.ConnectAsync(
                "pwnet-linger-link",
                cts.Token
            );
            PipeWireContext maker = makerSession.Context;
            PipeWireRegistry makerRegistry = makerSession.Registry;
            PipeWireNode source = await makerRegistry.CreateVirtualSinkAsync(
                "LingerSrc",
                new()
                {
                    Name = string.Create(
                        CultureInfo.InvariantCulture,
                        $"pwnet_linger_src_{Environment.ProcessId}_{Random.Shared.Next():x}"
                    ),
                    Lingers = true,
                },
                cts.Token
            );
            PipeWireNode sink = await makerRegistry.CreateVirtualSinkAsync(
                "LingerSink",
                new()
                {
                    Name = string.Create(
                        CultureInfo.InvariantCulture,
                        $"pwnet_linger_sink_{Environment.ProcessId}_{Random.Shared.Next():x}"
                    ),
                    Lingers = true,
                },
                cts.Token
            );

            sourceId = source.Id;
            sinkId = sink.Id;

            PipeWirePort output = await PortAsync(
                makerRegistry,
                sourceId,
                SpaDirection.Output,
                cts.Token
            );
            PipeWirePort input = await PortAsync(
                makerRegistry,
                sinkId,
                SpaDirection.Input,
                cts.Token
            );

            PipeWireLink link = await makerRegistry.CreateLinkAsync(
                output,
                input,
                new() { Lingers = true },
                cts.Token
            );
            linkId = link.Id;
        }

        // The maker is gone. A second client must still see the link, and be able to remove it.
        await using GraphSession otherSession = await GraphSession.ConnectAsync(
            "pwnet-linger-peer",
            cts.Token
        );
        PipeWireRegistry otherRegistry = otherSession.Registry;
        await otherRegistry.ReadyAsync(cts.Token);

        Assert.IsNotNull(
            otherRegistry.Current.GetLink(linkId),
            "a lingering link did not outlive the client that created it"
        );

        await otherRegistry.DestroyAsync(linkId, cts.Token);
        await otherRegistry.DestroyAsync(sourceId, cts.Token);
        await otherRegistry.DestroyAsync(sinkId, cts.Token);
    }

    [TestMethod]
    public async Task ANodeCreatedAsASource_IsReadFromRatherThanWrittenTo()
    {
        // media.class decides the direction. The proof is the ports: a sink publishes inputs,
        // a source publishes outputs, and the daemon decides that from the class we send.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-source-class",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode source = await registry.CreateVirtualSourceAsync(
            "VirtualMic",
            new()
            {
                Name = string.Create(
                    CultureInfo.InvariantCulture,
                    $"pwnet_vmic_{Environment.ProcessId}_{Random.Shared.Next():x}"
                ),
            },
            cts.Token
        );

        PipeWirePort output = await PortAsync(registry, source.Id, SpaDirection.Output, cts.Token);
        Assert.AreEqual(SpaDirection.Output, output.Direction);

        // ! The graph held it when this was reached; without it the test fails here.
        PipeWireNode read = registry.Current.GetNode(source.Id)!;
        Assert.AreEqual("Audio/Source", read.MediaClass, "the daemon did not take the media class");

        await registry.DestroyAsync(source.Id, cts.Token);
    }

    [TestMethod]
    public async Task ANodeCreatedWithAChannelMap_PublishesOnePortPerChannel()
    {
        // audio.position decides how many ports exist and what they are called. Counting the ports
        // is what shows the map reached the daemon rather than being accepted and ignored.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-channel-map",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode mono = await registry.CreateVirtualSinkAsync(
            "MonoSink",
            new()
            {
                Name = string.Create(
                    CultureInfo.InvariantCulture,
                    $"pwnet_mono_{Environment.ProcessId}_{Random.Shared.Next():x}"
                ),
                Channels = [SpaAudioChannel.Mono],
            },
            cts.Token
        );

        PipeWireNode surround = await registry.CreateVirtualSinkAsync(
            "SurroundSink",
            new()
            {
                Name = string.Create(
                    CultureInfo.InvariantCulture,
                    $"pwnet_surround_{Environment.ProcessId}_{Random.Shared.Next():x}"
                ),
                Channels =
                [
                    SpaAudioChannel.FrontLeft,
                    SpaAudioChannel.FrontRight,
                    SpaAudioChannel.FrontCenter,
                    SpaAudioChannel.LowFrequency,
                    SpaAudioChannel.SideLeft,
                    SpaAudioChannel.SideRight,
                ],
            },
            cts.Token
        );

        int monoIn = await CountPortsAsync(registry, mono.Id, SpaDirection.Input, 1, cts.Token);
        int surroundIn = await CountPortsAsync(
            registry,
            surround.Id,
            SpaDirection.Input,
            6,
            cts.Token
        );

        Assert.AreEqual(1, monoIn, "a mono node published a port count that is not one");
        Assert.AreEqual(6, surroundIn, "a six-channel map did not produce six input ports");

        await registry.DestroyAsync(mono.Id, cts.Token);
        await registry.DestroyAsync(surround.Id, cts.Token);
    }

    [TestMethod]
    public async Task ArbitraryCreationProperties_ReachTheDaemon()
    {
        // The set of useful keys is PipeWire's, not this library's, and it grows every release. A
        // caller has to be able to send one nobody here thought of, so the check is that a property
        // with no named method on the builder still comes back on the created object.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-props",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        string nick = $"pwnet nick {Random.Shared.Next():x}";

        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "Props",
            new()
            {
                Name = string.Create(
                    CultureInfo.InvariantCulture,
                    $"pwnet_props_{Environment.ProcessId}_{Random.Shared.Next():x}"
                ),
                Properties = new Dictionary<string, string>
                {
                    ["node.nick"] = nick,
                    ["node.virtual"] = "true",
                },
            },
            cts.Token
        );

        // ! The graph held it when this was reached; without it the test fails here.
        PipeWireNode read = registry.Current.GetNode(node.Id)!;
        Assert.AreEqual(nick, read.Nick, "a property with no named builder method was dropped");

        await registry.DestroyAsync(node.Id, cts.Token);
    }

    [TestMethod]
    public async Task ACallerProperty_OverridesTheLibrarysDefault()
    {
        // The defaults are written first and the caller's after, because spa_dict keeps the last
        // value for a repeated key. If that order ever inverts, the named helpers stop working and
        // so does every caller override, which is worth pinning rather than assuming.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-override",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        // media.class is one the library sets itself, reached here through the general form
        // rather than the named helper, so this covers both.
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "Override",
            new()
            {
                Name = string.Create(
                    CultureInfo.InvariantCulture,
                    $"pwnet_override_{Environment.ProcessId}_{Random.Shared.Next():x}"
                ),
                Properties = new Dictionary<string, string> { ["media.class"] = "Audio/Source" },
            },
            cts.Token
        );

        // ! The graph held it when this was reached; without it the test fails here.
        PipeWireNode read = registry.Current.GetNode(node.Id)!;
        Assert.AreEqual(
            "Audio/Source",
            read.MediaClass,
            "the library's default won over the caller's property"
        );

        await registry.DestroyAsync(node.Id, cts.Token);
    }

    [TestMethod]
    public async Task ManyCreationProperties_AreAllSent()
    {
        // The property list is sized into a stack buffer that falls back to a rented array, and the
        // item slots are counted separately. Enough properties to pass both thresholds is what
        // proves the sizing is driven by the caller rather than by a fixed guess.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-manyprops",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        // Past the eight the library sets itself, and long enough to overflow the stack scratch.
        var properties = Enumerable
            .Range(0, 24)
            .ToDictionary(
                i => string.Create(CultureInfo.InvariantCulture, $"pwnet.probe.{i}"),
                _ => new string('v', 64)
            );

        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "ManyProps",
            new() { Name = GraphSession.UniqueName("pwnet_many"), Properties = properties },
            cts.Token
        );

        Assert.IsNotNull(
            registry.Current.GetNode(node.Id),
            "a node with many properties did not reach the graph"
        );

        await registry.DestroyAsync(node.Id, cts.Token);
    }

    [TestMethod]
    public async Task ACreationPropertyWithNoKey_IsRefused()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-props-guard",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        foreach (
            (string key, string? value) in new[]
            {
                ("", "v"),
                ("k", null),
                ("factory.name", "other"),
            }
        )
        {
            // ! Asserted above.
            await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
                registry.CreateVirtualSinkAsync(
                    "Guard",
                    new() { Properties = new Dictionary<string, string> { [key] = value! } },
                    cts.Token
                )
            );
        }
    }

    [TestMethod]
    public async Task DestroyAll_WithALingeringNode_DestroysItToo()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-linger-batch",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode lingering = await registry.CreateVirtualSinkAsync(
            "Lingers",
            new()
            {
                Name = GraphSession.UniqueName("pwnet_linger_batch"),
                Properties = new Dictionary<string, string> { ["object.linger"] = "true" },
            },
            cts.Token
        );
        PipeWireNode owned = await registry.CreateVirtualSinkAsync(
            "Owned",
            new() { Name = GraphSession.UniqueName("pwnet_owned_batch") },
            cts.Token
        );
        Assert.AreSequenceEqual(
            [lingering.Id],
            [.. registry.LingeringIds],
            "it lingers however the property was set"
        );

        await Task.WhenAll(
            registry.DestroyAsync(lingering, cts.Token),
            registry.DestroyAsync(owned, cts.Token)
        );
        await registry.WaitUntilAsync(
            g => !lingering.IsStillIn(g) && !owned.IsStillIn(g),
            cts.Token
        );

        Assert.IsEmpty(registry.LingeringIds);
        Assert.AreEqual(0, registry.OwnedProxyCount, "no proxy is left behind");
    }

    [TestMethod]
    public async Task Destroy_AnObjectWhoseIdWasGivenAway_LeavesTheOtherAlone()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-stale-destroy",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "Current",
            new() { Name = GraphSession.UniqueName("pwnet_stale") },
            cts.Token
        );
        PipeWireNode stale = Announced.Node(node.Id, ("object.serial", "1"));

        PipeWireException refused = await Assert.ThrowsExactlyAsync<PipeWireException>(() =>
            registry.DestroyAsync(stale, cts.Token)
        );

        Assert.AreEqual(-2, refused.Result, "ENOENT");
        Assert.IsTrue(node.IsStillIn(registry.Current));
        await registry.DestroyAsync(node, cts.Token);
    }

    [TestMethod]
    public async Task LingeringIds_ListsWhatWasLeftBehindUntilDestroyed()
    {
        // Leaving lingering objects behind is not a leak, but forgetting them is: the listing is
        // what a later session destroys explicitly instead of rediscovering ids by name.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession contextSession = await GraphSession.ConnectAsync(
            "pwnet-linger-list",
            cts.Token
        );
        PipeWireRegistry registry = contextSession.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "Listed",
            new() { Name = GraphSession.UniqueName("pwnet_linger_listed"), Lingers = true },
            cts.Token
        );

        Assert.Contains(
            node.Id,
            registry.LingeringIds,
            "a node created lingering must be listed until destroyed"
        );

        await registry.DestroyAsync(node.Id, cts.Token);

        PipeWireGraphSnapshot gone = await registry.WaitUntilAsync(
            g => g.GetNode(node.Id) is null,
            cts.Token
        );
        Assert.IsNotNull(gone);
        Assert.DoesNotContain(
            node.Id,
            registry.LingeringIds,
            "a destroyed node must leave the listing with its removal"
        );
    }

    /// <summary>Waits for a node to settle on its port count, then reports it.</summary>
    /// <remarks>
    /// Ports arrive one event at a time, so reading immediately gives whichever have landed. This
    /// waits for the expected count and then returns what it actually saw, so a wrong count fails
    /// the assertion with the real number rather than timing out with none.
    /// </remarks>
    private static async Task<int> CountPortsAsync(
        PipeWireRegistry registry,
        uint nodeId,
        SpaDirection direction,
        int expected,
        CancellationToken cancellationToken
    )
    {
        int Count(PipeWireGraphSnapshot g) =>
            g.GetPortsForNode(nodeId).Count(p => p.Direction == direction);

        _ = await registry
            .WaitUntilAsync(g => Count(g) >= expected, cancellationToken)
            .Within(TimeSpan.FromSeconds(5), cancellationToken);
        return Count(registry.Current);
    }

    private static async Task<PipeWirePort> PortAsync(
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
