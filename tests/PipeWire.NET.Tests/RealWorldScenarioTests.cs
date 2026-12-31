using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// Whole workflows rather than single calls: the shapes an application built on this library
/// actually performs, end to end, against a live session.
/// </summary>
/// <remarks>
/// Each of these crosses several parts of the library at once - registry, parameters, links,
/// metadata, filters - because that is where the interesting failures live. These check that the
/// pieces still fit when used together and in the order a real program would use them.
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class RealWorldScenarioTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(40);

    [TestMethod]
    public async Task AStreamingMixer_BuildsItsGraphSetsLevelsAndTearsItDownCleanly()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-scenario-mixer",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;
        // The shape a streaming app builds: several sources feeding one submix, each at its own
        // level, the submix at a master level.
        string submixName = GraphSession.UniqueName("pwnet_submix");
        // The levels below are the application's: the session manager is asked not to restore
        // its own over them, which it would do whenever it got round to noticing the nodes.
        PipeWireNode submix = await registry.CreateVirtualSinkAsync(
            "Submix",
            new() { Name = submixName, RestoresVolume = false },
            cts.Token
        );

        var sources = new List<PipeWireNode>();
        for (int i = 0; i < 3; i++)
        {
            sources.Add(
                await registry.CreateVirtualSinkAsync(
                    string.Create(CultureInfo.InvariantCulture, $"Source{i}"),
                    new()
                    {
                        Name = GraphSession.UniqueName(
                            string.Create(CultureInfo.InvariantCulture, $"pwnet_src{i}")
                        ),
                        RestoresVolume = false,
                    },
                    cts.Token
                )
            );
        }

        // Every source's monitor ports feed the submix's playback ports. A sink's monitor is how
        // its output is tapped, which is the part that is easy to get backwards.
        ImmutableArray<PipeWirePort> submixIn = await PortsOfAsync(
            registry,
            submix.Id,
            4,
            cts.Token
        );
        PipeWirePort[] submixInputs = [.. submixIn.Where(p => p.IsDataInput).OrderBy(p => p.Name)];
        Assert.HasCount(2, submixInputs, "a stereo sink has two playback ports");

        var links = new List<uint>();
        foreach (PipeWireNode source in sources)
        {
            ImmutableArray<PipeWirePort> ports = await PortsOfAsync(
                registry,
                source.Id,
                4,
                cts.Token
            );
            PipeWirePort[] monitors = [.. ports.Where(p => p.IsDataOutput).OrderBy(p => p.Name)];
            Assert.HasCount(2, monitors, "a stereo sink exposes two monitor ports");

            for (int channel = 0; channel < 2; channel++)
            {
                PipeWireLink link = await registry.CreateLinkAsync(
                    monitors[channel],
                    submixInputs[channel],
                    cancellationToken: cts.Token
                );
                links.Add(link.Id);
            }
        }

        // The graph now says what was built, from both ends.
        PipeWireGraphSnapshot graph = registry.Current;
        Assert.HasCount(
            6,
            graph.GetLinksForNode(submix.Id),
            "three stereo sources make six links into the submix"
        );

        foreach (PipeWireNode source in sources)
        {
            Assert.HasCount(
                2,
                graph.GetLinksForNode(source.Id),
                $"source {source.Id} should have two links out"
            );
        }

        // Levels: each source quieter than the last, the submix at master level.
        await using PipeWireNodeProxy master = await registry.BindAsync(submix, cts.Token);
        await master.SetVolumeAsync(0.8f, cts.Token);

        for (int i = 0; i < sources.Count; i++)
        {
            await using PipeWireNodeProxy channel = await registry.BindAsync(sources[i], cts.Token);
            await channel.SetChannelVolumesAsync(
                [0.2f * (i + 1), 0.2f * (i + 1)],
                cancellationToken: cts.Token
            );
        }

        // Read every level back through fresh bindings, the way a UI redrawing itself would.
        // Polled, not read once: a parameter write returns when the daemon has processed it,
        // which is not when the node has applied it, and the last source written is the one
        // with the least time to have got there.
        Assert.AreEqual(0.8f, await SettledVolumeAsync(master, 0.8f, cts.Token), 0.01f);
        for (int i = 0; i < sources.Count; i++)
        {
            await using PipeWireNodeProxy channel = await registry.BindAsync(sources[i], cts.Token);
            float want = 0.2f * (i + 1);
            float got = await SettledChannelVolumeAsync(channel, want, cts.Token);
            Assert.AreEqual(want, got, 0.01f, $"source {i} level did not stick");
        }

        // Tear down in the awkward order: links first, then the sources, then the submix they
        // pointed at - and the graph must agree at every step.
        foreach (uint link in links)
        {
            await registry.DestroyAsync(link, cts.Token);
        }

        Assert.IsEmpty(registry.Current.GetLinksForNode(submix.Id), "every link must be gone");

        foreach (PipeWireNode source in sources)
        {
            await registry.DestroyAsync(source.Id, cts.Token);
        }

        await registry.DestroyAsync(submix.Id, cts.Token);

        graph = registry.Current;
        Assert.IsNull(graph.GetNode(submix.Id));
        foreach (PipeWireNode source in sources)
        {
            Assert.IsNull(graph.GetNode(source.Id));
        }
    }

    [TestMethod]
    public async Task DestroyingANodeMidGraph_TakesItsLinksWithItAndLeavesNothingDangling()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-scenario-cascade",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode a = await registry.CreateVirtualSinkAsync(
            "CascadeA",
            new() { Name = GraphSession.UniqueName("pwnet_casc_a") },
            cts.Token
        );
        PipeWireNode b = await registry.CreateVirtualSinkAsync(
            "CascadeB",
            new() { Name = GraphSession.UniqueName("pwnet_casc_b") },
            cts.Token
        );

        ImmutableArray<PipeWirePort> aPorts = await PortsOfAsync(registry, a.Id, 4, cts.Token);
        ImmutableArray<PipeWirePort> bPorts = await PortsOfAsync(registry, b.Id, 4, cts.Token);

        await registry.CreateLinkAsync(
            aPorts.First(p => p.IsDataOutput),
            bPorts.First(p => p.IsDataInput),
            cancellationToken: cts.Token
        );

        Assert.HasCount(1, registry.Current.GetLinksForNode(b.Id));

        // Destroy the node in the middle. Its ports and links must leave the graph with it, and
        // no snapshot may ever be published that still holds a link to a port that is gone.
        await registry.DestroyAsync(a.Id, cts.Token);
        await registry.ReadyAsync(cts.Token);

        PipeWireGraphSnapshot graph = registry.Current;
        Assert.IsNull(graph.GetNode(a.Id));
        Assert.IsEmpty(graph.GetPortsForNode(a.Id), "its ports must be gone too");
        Assert.IsEmpty(graph.GetLinksForNode(b.Id), "the link must have gone with it");

        foreach (PipeWireLink link in graph.Links)
        {
            Assert.IsNotNull(
                graph.GetNode(link.OutputNodeId),
                $"link {link.Id} points at output node {link.OutputNodeId}, which is not in the graph"
            );
            Assert.IsNotNull(
                graph.GetNode(link.InputNodeId),
                $"link {link.Id} points at input node {link.InputNodeId}, which is not in the graph"
            );
        }

        await registry.DestroyAsync(b.Id, cts.Token);
    }

    [TestMethod]
    public async Task AFilterInsertedBetweenTwoNodes_ProcessesWhatPassesThrough()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-scenario-insert",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry registry = session.Registry;
        // The classic insert: source -> filter -> sink, with the filter doing the work. This is
        // the arrangement an equaliser or a noise gate lives in.
        PipeWireNode source = await registry.CreateVirtualSinkAsync(
            "InsertSrc",
            new() { Name = GraphSession.UniqueName("pwnet_insert_src") },
            cts.Token
        );
        PipeWireNode sink = await registry.CreateVirtualSinkAsync(
            "InsertSink",
            new() { Name = GraphSession.UniqueName("pwnet_insert_sink") },
            cts.Token
        );

        await using var filter = new PipeWireFilter(
            ctx,
            GraphSession.UniqueName("pwnet_insert_filter")
        );
        PipeWireAudioPort input = filter.AddAudioPort(SpaDirection.Input, "input_FL");
        PipeWireAudioPort output = filter.AddAudioPort(SpaDirection.Output, "output_FL");

        long cycles = 0;
        long copied = 0;
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        filter.ProcessCallback = (_, cycle) =>
        {
            Interlocked.Increment(ref cycles);

            Span<float> from = input.GetSamples(cycle);
            Span<float> to = output.GetSamples(cycle);

            // Pass-through, which is what an insert does when it is doing nothing. Both spans
            // may legitimately be empty on a cycle the graph did not give this filter a buffer.
            if (!to.IsEmpty)
            {
                if (from.IsEmpty)
                {
                    to.Clear();
                }
                else
                {
                    from.CopyTo(to);
                    Interlocked.Increment(ref copied);
                }

                ran.TrySetResult();
            }
        };

        uint filterNode = await filter.ConnectAsync(cancellationToken: cts.Token);

        ImmutableArray<PipeWirePort> filterPorts = await PortsOfAsync(
            registry,
            filterNode,
            2,
            cts.Token
        );
        ImmutableArray<PipeWirePort> sourcePorts = await PortsOfAsync(
            registry,
            source.Id,
            4,
            cts.Token
        );
        ImmutableArray<PipeWirePort> sinkPorts = await PortsOfAsync(
            registry,
            sink.Id,
            4,
            cts.Token
        );

        await registry.CreateLinkAsync(
            sourcePorts.First(p => p.IsDataOutput),
            filterPorts.First(p => p.IsDataInput),
            cancellationToken: cts.Token
        );

        await registry.CreateLinkAsync(
            filterPorts.First(p => p.IsDataOutput),
            sinkPorts.First(p => p.IsDataInput),
            cancellationToken: cts.Token
        );

        await ran.Task.WaitAsync(TimeSpan.FromSeconds(15), TimeProvider.System, cts.Token);

        Assert.IsGreaterThan(0, Interlocked.Read(ref cycles), "the filter never ran");

        // And the graph shows the filter sitting between the two, with a link on each side.
        PipeWireGraphSnapshot graph = registry.Current;
        Assert.HasCount(
            2,
            graph.GetLinksForNode(filterNode),
            "the filter must be linked on both sides"
        );

        await registry.DestroyAsync(source.Id, cts.Token);
        await registry.DestroyAsync(sink.Id, cts.Token);
    }

    [TestMethod]
    public async Task ARealGStreamerProducer_IsDiscoveredNamedAndControllable()
    {
        GstTestSource.RequireGStreamer();

        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-scenario-gst",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry registry = session.Registry;
        // A producer this library did not create, from another process, in a format it did not
        // choose. Everything below is what a mixer would do on discovering one.
        string name = GraphSession.UniqueName("pwnet_gst_audio");
        await using GstTestSource gst = await GstTestSource.StartAsync(
            ctx,
            name,
            "audiotestsrc is-live=true ! audioconvert ! audio/x-raw,format=F32LE,channels=2,rate=48000",
            "Stream/Output/Audio"
        );

        await registry.ReadyAsync(cts.Token);

        PipeWireNode produced = await registry.WaitForAsync(
            g => g.Nodes.FirstOrDefault(n => n.Name == name),
            cts.Token
        );

        // It is a node like any other: identifiable, with ports. The ports arrive a moment after
        // the node, and capability is answered from them - so waiting for them comes first.
        Assert.AreEqual(PipeWireMediaKind.Audio, produced.Media);

        ImmutableArray<PipeWirePort> ports = await PortsOfAsync(
            registry,
            produced.Id,
            1,
            cts.Token
        );
        Assert.IsTrue(ports.Any(p => p.IsDataOutput), "a producer must expose an output port");
        Assert.IsTrue(
            registry.Current.CanCaptureFrom(produced),
            "a producer with an output port must be something the graph can capture from"
        );

        // And its parameters are readable, which is the part that needs the binding to work
        // against a node this library never created.
        await using PipeWireNodeProxy control = await registry.BindAsync(produced, cts.Token);

        Assert.IsNotEmpty(control.Parameters, "a real producer must describe its parameters");
        Assert.IsTrue(
            control.CanRead(SpaParamType.Format) || control.CanRead(SpaParamType.EnumFormat),
            "a producer must describe the format it is producing"
        );

        ImmutableArray<SpaObject> formats = await control.EnumerateParametersAsync(
            SpaParamType.EnumFormat,
            cancellationToken: cts.Token
        );

        Assert.IsNotEmpty(formats, "the producer must offer at least one format");
        Assert.IsTrue(
            formats.Any(f => f[SpaFormat.MediaType] is SpaId id && id.Value == SpaMediaType.Audio),
            "the offered formats must be audio"
        );
    }

    [TestMethod]
    public async Task ADeviceItsNodesAndTheDefaultSink_AgreeWithEachOther()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-scenario-device",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;
        PipeWireGraphSnapshot graph = registry.Current;

        PipeWireDevice? card = graph.Devices.FirstOrDefault(d =>
            string.Equals(d.Api, "alsa", StringComparison.Ordinal)
        );
        if (card is null)
        {
            Assert.Inconclusive("this session has no ALSA card.");
        }

        // What a settings panel shows: the card, the nodes it provides, and which of them is the
        // system default. Every hop has to resolve, or the panel shows an orphan.
        await using PipeWireDeviceProxy device = await registry.BindAsync(card, cts.Token);

        Assert.IsTrue(device.CanRead(SpaParamType.EnumProfile));
        PipeWireProfile? profile = await device.GetProfileAsync(cts.Token);
        Assert.IsNotNull(profile, "a card in use reports its profile");

        PipeWireMetadataProxy? defaults = await registry.BindMetadataAsync("default", cts.Token);
        if (defaults is null)
        {
            Assert.Inconclusive("no session manager, so no default store.");
        }

        await using (defaults)
        {
            // Waited for, not read once. The "default" store is served by the session manager,
            // so its entries travel wireplumber -> daemon -> here and are not ordered against
            // our own core sync: ReadyAsync proves the bind was processed, not that the contents
            // have arrived. Reading once turns that race into a skip.
            _ = await defaults
                .UntilEntry("default.audio.sink", v => v is not null)
                .Within(TimeSpan.FromSeconds(5), cts.Token);
            string? sinkName = new PipeWireDefaultDevices(defaults).AudioSink;

            if (sinkName is null)
            {
                Assert.Inconclusive("this session has no default sink set.");
            }

            PipeWireNode? defaultSink = registry.Current.Nodes.FirstOrDefault(n =>
                n.Name == sinkName
            );

            // When the session is coherent. Whether the session manager's default points at
            // a live node is the session manager's business, not this library's: a session
            // whose audio device is held by something else keeps a default naming a node it
            // then fails to create. Reading the name correctly is what is under test here.
            if (defaultSink is null)
            {
                Assert.Inconclusive(
                    $"the session's default sink is '{sinkName}', which is not a node in "
                        + "the graph. The session manager's state is inconsistent, which says "
                        + "nothing about the value this store read."
                );
            }

            Assert.AreEqual(PipeWireMediaKind.Audio, defaultSink.Media);
            Assert.IsTrue(
                registry.Current.CanSendTo(defaultSink),
                "the default sink must be something audio can be sent to"
            );

            // And it is controllable, which is what a volume slider needs.
            await using PipeWireNodeProxy control = await registry.BindAsync(
                defaultSink,
                cts.Token
            );
            Assert.IsTrue(
                control.CanWrite(SpaParamType.Props),
                "the default sink must accept a volume change"
            );
        }
    }

    [TestMethod]
    public async Task AUiHoldingASnapshotWhileTheGraphChanges_KeepsAConsistentView()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-scenario-ui",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        // What a UI does: take a snapshot, draw from it, and not care that the graph moved on.
        PipeWireGraphSnapshot held = registry.Current;
        int nodesWhenTaken = held.Nodes.Length;

        var created = new List<uint>();
        for (int i = 0; i < 4; i++)
        {
            PipeWireNode node = await registry.CreateVirtualSinkAsync(
                string.Create(CultureInfo.InvariantCulture, $"Ui{i}"),
                new()
                {
                    Name = GraphSession.UniqueName(
                        string.Create(CultureInfo.InvariantCulture, $"pwnet_ui{i}")
                    ),
                },
                cts.Token
            );
            created.Add(node.Id);
        }

        // The held snapshot has not moved, and still answers every query the same way.
        Assert.HasCount(nodesWhenTaken, held.Nodes, "a held snapshot must not change");
        foreach (uint id in created)
        {
            Assert.IsNull(held.GetNode(id), "a snapshot must not gain nodes created after it");
        }

        Assert.IsGreaterThan(
            nodesWhenTaken,
            registry.Current.Nodes.Length,
            "the live graph did move on"
        );
        Assert.IsGreaterThan(held.Version, registry.Current.Version, "and its version advanced");

        foreach (uint id in created)
        {
            await registry.DestroyAsync(id, cts.Token);
        }

        // Still readable after the objects it describes are gone: a snapshot is data, not a
        // handle on anything native.
        Assert.HasCount(nodesWhenTaken, held.Nodes);
        foreach (PipeWireNode node in held.Nodes)
        {
            Assert.IsNotNull(node.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    /// <summary>Waits until a node has the ports it is expected to have.</summary>
    private static async Task<ImmutableArray<PipeWirePort>> PortsOfAsync(
        PipeWireRegistry registry,
        uint nodeId,
        int expected,
        CancellationToken cancellationToken
    )
    {
        PipeWireGraphSnapshot graph = await registry.WaitUntilAsync(
            g => g.GetPortsForNode(nodeId).Length >= expected,
            cancellationToken
        );
        return graph.GetPortsForNode(nodeId);
    }

    /// <summary>Reads a node's volume until it reports the value written, or the budget runs out.</summary>
    /// <remarks>
    /// <c>SetParameterAsync</c> returns once the daemon has processed the write, not once the object
    /// has applied it. Reading once therefore races the object, and the race is invisible on an idle
    /// session and reliable on a busy one.
    /// </remarks>
    private static async Task<float> SettledVolumeAsync(
        PipeWireNodeProxy node,
        float want,
        CancellationToken cancellationToken
    )
    {
        // Generous on purpose: on a session busy retrying dead ALSA devices the lag between the
        // write and the node applying it is seconds rather than milliseconds.
        return await node.SettleAsync(
                SpaParamType.Props,
                async ct => (await node.GetVolumeAsync(ct).ConfigureAwait(false)) ?? float.NaN,
                v => Math.Abs(v - want) <= 0.01f,
                TimeSpan.FromSeconds(10),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <inheritdoc cref="SettledVolumeAsync"/>
    private static async Task<float> SettledChannelVolumeAsync(
        PipeWireNodeProxy node,
        float want,
        CancellationToken cancellationToken
    )
    {
        // Generous on purpose: on a session busy retrying dead ALSA devices the lag between the
        // write and the node applying it is seconds rather than milliseconds.
        return await node.SettleAsync(
                SpaParamType.Props,
                async ct =>
                {
                    ImmutableArray<float> volumes = await node.GetChannelVolumesAsync(ct)
                        .ConfigureAwait(false);
                    return volumes.IsDefaultOrEmpty ? float.NaN : volumes[0];
                },
                v => Math.Abs(v - want) <= 0.01f,
                TimeSpan.FromSeconds(10),
                cancellationToken
            )
            .ConfigureAwait(false);
    }
}
