#pragma warning disable MSTEST0058 // What the machine lacks shows only as this exception.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// <c>export-source</c> and <c>export-sink</c>: being a node the graph talks to, rather than
/// using one libpipewire implements on our behalf.
/// </summary>
/// <remarks>
/// <para>
/// A <c>pw_stream</c> is a node with libpipewire's policy baked in. Exporting means implementing
/// <c>spa_node</c> and answering the graph directly - what formats the port carries, what buffers to
/// allocate, and what to do each cycle. It is the layer <c>pw_stream</c> itself is built on
/// (upstream <c>stream.c</c> implements this same interface).
/// </para>
/// <para>
/// The failure mode is silence, in both senses. A node that answers <c>port_enum_params</c> wrongly
/// is exported, appears in the graph, links up - and never negotiates, so nothing ever flows and
/// nothing reports an error. Only checking that data arrives distinguishes it from a working one.
/// </para>
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class ExportedNodeTests
{
    private const int Rate = 48000;
    private const int Channels = 1;
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(45);

    public TestContext TestContext { get; set; }

    /// <summary>
    /// An exported node reaches the graph under the name and media class it was given.
    /// </summary>
    /// <remarks>
    /// The first half of the contract, and the half that fails loudly. If <c>pw_core_export</c> had
    /// been handed a malformed <c>spa_node</c> the proxy would come back null or the node would
    /// never appear; either way it is visible here rather than three layers later.
    /// </remarks>
    [TestMethod]
    public async Task AnExportedNode_AppearsInTheGraph()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        string name = GraphSession.UniqueName("pwnet-export");

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-export",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry reg = session.Registry;

        await using var node = new PipeWireNodeProvider(
            ctx,
            name,
            PipeWireExportedFormat.AudioF32(Rate, Channels),
            SpaDirection.Output,
            new Dictionary<string, string>
            {
                [PipeWireKeys.MediaClass] = "Audio/Source",
                [PipeWireKeys.NodeDescription] = "exported by PipeWire.NET",
            }
        );
        await node.PublishAsync(cts.Token);

        PipeWireNode seen = await reg.NodeNamedAsync(name, cts.Token)
            .OrFail("the exported node never appeared in the graph");

        Assert.AreEqual("Audio/Source", seen.MediaClass, "the exported node lost its media class");

        Assert.AreEqual(
            "exported by PipeWire.NET",
            seen.Properties.GetValueOrDefault(PipeWireKeys.NodeDescription),
            "the exported node lost the properties it was published with"
        );

        // A node with no ports is in the graph but cannot be linked to, which presents downstream
        // as "no target node available" when something tries to connect - a message that says
        // nothing about ports. Asserting it here names the cause instead.
        PipeWirePort[] ports = await reg.WaitForAsync(
                g =>
                    g.Ports.Where(p => p.NodeId == seen.Id).ToArray() is { Length: > 0 } all
                        ? all
                        : null,
                cts.Token
            )
            .OrFail(
                "the exported node has no ports in the graph, so nothing can link to it - the node's "
                    + "port_info emission did not register a port"
            );

        Assert.Contains(
            p => p.Direction == SpaDirection.Output,
            ports,
            "the exported source has no output port for a consumer to read from"
        );
    }

    /// <summary>
    /// An exported source negotiates and its samples reach an ordinary consumer.
    /// </summary>
    /// <remarks>
    /// The whole path: the graph enumerates the port's parameters, picks the offered format, tells
    /// the node which buffers to use, and drives it. The consumer is a plain
    /// <see cref="PipeWireAudioCapture"/> that knows nothing about how the source is implemented,
    /// which is the point of exporting - other clients cannot tell the difference.
    /// </remarks>
    [TestMethod]
    public async Task AnExportedSource_NegotiatesAndItsSamplesReachAConsumer()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        string name = GraphSession.UniqueName("pwnet-exportsrc");

        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-exportsrc",
            cts.Token
        );
        PipeWireContext ctx = ctxSession.Context;
        PipeWireRegistry reg = ctxSession.Registry;

        // A ramp, so the consumer can prove it received what this node produced rather than silence
        // the graph inserted in its place.
        var ramp = new Ramp();

        await using var node = new PipeWireNodeProvider(
            ctx,
            name,
            PipeWireExportedFormat.AudioF32(Rate, Channels),
            SpaDirection.Output,
            new Dictionary<string, string> { [PipeWireKeys.MediaClass] = "Audio/Source" }
        );
        await node.PublishAsync(cts.Token);

        node.ProcessCallback = (_, data) => ramp.Fill(data);

        PipeWireNode exported = await reg.NodeNamedAsync(name, cts.Token)
            .OrFail("the exported node never appeared in the graph");

        var received = new RampRecorder();
        await using var capture = new PipeWireAudioCapture(ctx, $"{name}-sink");
        capture.FrameReady += (_, frame) => received.Record(frame.Samples);

        // Routed by the session manager, as upstream's export-source is: it exports with
        // node.autoconnect and lets the session manager link it, and never hand-links its raw port.
        // That matters here. A stream's port faces the graph in DSP form (audio/dsp, F32P), and a
        // raw port hand-linked to it shares no format with it - the link fails with "no more output
        // formats" whatever this node offers. Routing lets the session manager put the converter
        // the two sides need between them, which is how every exported node is normally reached.
        //
        // The one race to avoid is connecting before the node's port is registered. A node reaches
        // the registry before its ports do, and a target with nothing to link to yet is refused as
        // "no target node available", so the port is awaited first.
        _ = await reg.PortOfAsync(exported, SpaDirection.Output, cts.Token)
            .OrFail("the exported node never registered an output port to route to");

        capture.Connect(
            PipeWireTarget.Id(exported.Id),
            new()
            {
                SampleRate = Rate,
                Channels = Channels,
                Format = AudioSampleFormat.F32Le,
            },
            TestContext.CancellationToken
        );
        await capture.WaitForStreamingAsync(cts.Token);

        _ = await received.ReachAsync(2001, cts.Token);

        // The graph negotiated: the node was told a format and given buffers.
        Assert.IsNotNull(
            node.NegotiatedFormat,
            "the graph never settled a format on the exported node"
        );
        Assert.IsGreaterThan(
            0,
            node.BufferCount,
            "the graph never gave the exported node any buffers"
        );
        Assert.IsTrue(node.HasProcessed, "the exported node was never driven");

        // Not silence, and not garbage.
        received.AssertIntact("read by a consumer");
    }

    /// <summary>
    /// The same source, linked by the session manager instead of by hand.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both routes are kept deliberately. The explicit-link test above pins the node's own
    /// negotiation and data path; this one pins that an exported node is a normal citizen of the
    /// graph - something WirePlumber will route a consumer to, exactly as it routes to the exported
    /// nodes behind every ALSA card.
    /// </para>
    /// <para>
    /// The wait for the port is the point. Connecting the instant the node appears fails with
    /// "no target node available", because a node reaches the registry before its ports do and the
    /// session manager finds nothing to link to. That is a race in the caller, not a refusal.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task AnExportedSource_IsRoutedToByTheSessionManager()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        string name = GraphSession.UniqueName("pwnet-exportauto");

        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-exportauto",
            cts.Token
        );
        PipeWireContext ctx = ctxSession.Context;
        PipeWireRegistry reg = ctxSession.Registry;

        var ramp = new Ramp();

        await using var node = new PipeWireNodeProvider(
            ctx,
            name,
            PipeWireExportedFormat.AudioF32(Rate, Channels),
            SpaDirection.Output,
            new Dictionary<string, string> { [PipeWireKeys.MediaClass] = "Audio/Source" }
        );
        await node.PublishAsync(cts.Token);

        node.ProcessCallback = (_, data) => ramp.Fill(data);

        PipeWireNode exported = await reg.NodeNamedAsync(name, cts.Token)
            .OrFail("the exported node never appeared in the graph");

        // Wait for the port before asking to be routed to it.
        _ = await reg.PortOfAsync(exported, SpaDirection.Output, cts.Token)
            .OrFail("the exported node never exposed an output port to route to");

        var received = new RampRecorder();
        await using var capture = new PipeWireAudioCapture(ctx, $"{name}-sink");
        capture.FrameReady += (_, frame) => received.Record(frame.Samples);

        capture.Connect(
            PipeWireTarget.Id(exported.Id),
            new()
            {
                SampleRate = Rate,
                Channels = Channels,
                Format = AudioSampleFormat.F32Le,
            },
            TestContext.CancellationToken
        );

        await capture.WaitForStreamingAsync(cts.Token);
        uint captureNode = await capture.WaitForNodeIdAsync(cts.Token);

        // The link itself, not just samples arriving: a consumer the session manager could not route
        // to this node falls back to the default source and streams that source's silence, which a
        // sample count alone takes for success. That is how this test once passed while nothing was
        // routed to the exported node at all.
        await reg.WaitUntilAsync(
                g =>
                    g.Links.Any(l => l.OutputNodeId == exported.Id && l.InputNodeId == captureNode),
                cts.Token
            )
            .OrFail("the session manager never linked the consumer to the exported node");

        _ = await received.ReachAsync(2001, cts.Token);

        received.AssertIntact("routed by the session manager");
    }

    /// <summary>
    /// <c>export-spa</c>: a node that lives inside a SPA plugin, published by us.
    /// </summary>
    /// <remarks>
    /// The other way to export. Nothing here implements a node - the factory already has one, and
    /// this process only hands its interface to the graph. That is also the mechanism behind
    /// <c>export-spa-device</c> and <c>bluez-session</c>; the difference there is which SPA
    /// interface is fetched from the handle, not how it gets exported.
    /// </remarks>
    [TestMethod]
    public async Task ASpaFactorysNode_CanBeExported()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        string name = GraphSession.UniqueName("pwnet-exportspa");

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-exportspa",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry reg = session.Registry;

        var node = new PipeWirePluginProvider(
            ctx,
            "audiotestsrc",
            PipeWirePluginInterface.Node,
            // Named outright, as upstream's export-spa does: a client's context.spa-libs does not list audiotestsrc.
            "audiotestsrc/libspa-audiotestsrc",
            new Dictionary<string, string>
            {
                [PipeWireKeys.NodeName] = name,
                [PipeWireKeys.MediaClass] = "Audio/Source",
            }
        );
        try
        {
            await node.PublishAsync(cts.Token);
        }
        catch (PipeWireInteropException ex)
        {
            await node.DisposeAsync();

            // The support plugins are a separate package on some distributions.
            Assert.Inconclusive($"the audiotestsrc SPA factory is unavailable: {ex.Message}");
            return;
        }

        await using (node)
        {
            PipeWireNode seen = await reg.NodeNamedAsync(name, cts.Token)
                .OrFail("the exported SPA factory node never appeared in the graph");
            Assert.AreEqual("Audio/Source", seen.MediaClass);
        }
    }

    /// <summary>
    /// <c>export-sink</c>: an exported node on the receiving end, handed what the graph plays.
    /// </summary>
    /// <remarks>
    /// The same interface with the data flowing the other way: the graph fills the buffer and this
    /// node reads it. What is checked is that the bytes handed over are the producer's, because a
    /// sink that read the whole allocation rather than the chunk the producer wrote would see
    /// stale tail bytes and never notice.
    /// </remarks>
    [TestMethod]
    public async Task AnExportedSink_IsHandedWhatAProducerSends()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        string sinkName = GraphSession.UniqueName("pwnet-exportsink");

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-exportsink",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry reg = session.Registry;

        var consumed = new RampRecorder();

        await using var sink = new PipeWireNodeProvider(
            ctx,
            sinkName,
            PipeWireExportedFormat.AudioF32(Rate, Channels),
            SpaDirection.Input,
            new Dictionary<string, string> { [PipeWireKeys.MediaClass] = "Audio/Sink" }
        );
        await sink.PublishAsync(cts.Token);

        sink.ProcessCallback = (_, data) =>
        {
            consumed.Record(data);
            return 0;
        };

        PipeWireNode exported = await reg.NodeNamedAsync(sinkName, cts.Token)
            .OrFail("the exported sink never appeared in the graph");

        // The port first, for the reason the source test gives: a node reaches the registry before
        // its ports, and a producer targeting a node with no port yet is refused as "no target node
        // available" rather than linked later.
        _ = await reg.PortOfAsync(exported, SpaDirection.Input, cts.Token)
            .OrFail("the exported sink never registered an input port to route to");

        // An ordinary producer, which knows nothing about how the sink is implemented.
        var ramp = new Ramp();
        await using var output = new PipeWireAudioOutput(
            ctx,
            $"{sinkName}-src",
            Rate,
            Channels,
            AudioSampleFormat.F32Le
        );

        output.FillSamples = buffer => ramp.Fill(buffer.Samples);

        output.Connect(
            PipeWireTarget.Id(exported.Id),
            cancellationToken: TestContext.CancellationToken
        );

        _ = await consumed.ReachAsync(1001, cts.Token);

        // A failure, not a skip: the port is registered and the producer was routed to it, so a
        // sink that is never driven is this node failing to negotiate or to be scheduled.
        Assert.IsNotNull(
            sink.NegotiatedFormat,
            "the graph never settled a format on the exported sink"
        );
        Assert.IsGreaterThan(
            0,
            sink.BufferCount,
            "the graph never gave the exported sink any buffers"
        );
        Assert.IsTrue(sink.HasProcessed, "the exported sink was linked but never driven");
        Assert.IsNull(sink.LastCallbackError, $"a sink callback faulted: {sink.LastCallbackError}");

        Assert.IsGreaterThan(
            500,
            consumed.Count,
            $"the exported sink was handed {consumed.Count} of the producer's samples after its silence, "
                + "so the producer's data never reached it"
        );
    }

    /// <summary>
    /// Disposing an exported node takes it out of the graph and frees what it published.
    /// </summary>
    /// <remarks>
    /// An exported node hands the graph raw pointers to memory this process owns, plus a handle
    /// pinning the managed instance. Getting teardown wrong here is not a leak of a managed object -
    /// it is the graph calling into freed memory on the realtime thread.
    /// </remarks>
    [TestMethod]
    public async Task DisposingAnExportedNode_RemovesItFromTheGraph()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        string name = GraphSession.UniqueName("pwnet-exportgone");

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-exportgone",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry reg = session.Registry;

        await using var node = new PipeWireNodeProvider(
            ctx,
            name,
            PipeWireExportedFormat.AudioF32(Rate, Channels)
        );
        await node.PublishAsync(cts.Token);

        await reg.WaitUntilAsync(
                g => g.Nodes.Any(n => string.Equals(n.Name, name, StringComparison.Ordinal)),
                cts.Token
            )
            .OrFail("the exported node never appeared, so its removal proves nothing");

        await node.DisposeAsync();

        await reg.WaitUntilAsync(
                g => !g.Nodes.Any(n => string.Equals(n.Name, name, StringComparison.Ordinal)),
                cts.Token
            )
            .OrFail("the exported node outlived its disposal, so the graph still holds it");

        // Disposing twice is what a using block layered over an explicit dispose does routinely.
        await node.DisposeAsync();
    }

    /// <summary>
    /// A process handler that throws is contained, not fatal.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The process callback is invoked from C on the realtime data-loop thread. A managed exception
    /// cannot unwind through the native frames above it, so letting one escape terminates the whole
    /// process: the run ends as SIGABRT on <c>data-loop.0</c>, every remaining test is lost, and the
    /// only evidence is a core file that names no test.
    /// </para>
    /// <para>
    /// That is worth a test of its own because the handler is caller-supplied. Any consumer of this
    /// library can throw here by accident - a bad cast, an index slip - and the library's answer has
    /// to be to drop the cycle and record the fault, not to take the application down with it.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task AProcessHandlerThatThrows_DropsTheCycleInsteadOfKillingTheProcess()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        string name = GraphSession.UniqueName("pwnet-exportthrow");

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-exportthrow",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry reg = session.Registry;

        var calls = new Tally();

        await using var node = new PipeWireNodeProvider(
            ctx,
            name,
            PipeWireExportedFormat.AudioF32(Rate, Channels),
            SpaDirection.Output,
            new Dictionary<string, string> { [PipeWireKeys.MediaClass] = "Audio/Source" }
        );
        await node.PublishAsync(cts.Token);

        node.ProcessCallback = (_, _) =>
        {
            calls.Increment();
            throw new InvalidOperationException("deliberate fault from a process handler");
        };

        PipeWireNode exported = await reg.NodeNamedAsync(name, cts.Token)
            .OrFail("the exported node never appeared, so nothing would have driven it");

        _ = await reg.PortOfAsync(exported, SpaDirection.Output, cts.Token)
            .OrFail("the exported node never exposed a port, so it would never be scheduled");

        await using var capture = new PipeWireAudioCapture(ctx, $"{name}-sink");
        capture.Connect(
            PipeWireTarget.Id(exported.Id),
            new()
            {
                SampleRate = Rate,
                Channels = Channels,
                Format = AudioSampleFormat.F32Le,
            },
            TestContext.CancellationToken
        );

        await capture.WaitForStreamingAsync(cts.Token);

        // Several faulting cycles, so the graph has carried on past the first.
        _ = await calls.AtLeast(3).Within(TimeSpan.FromSeconds(5), cts.Token);

        // Reaching this line at all is most of the assertion: before the callback was guarded, the
        // throw above ended the test host here rather than failing this test.
        Assert.IsGreaterThan(
            0,
            calls.Value,
            "the handler was never invoked, so the throw was never actually exercised"
        );

        Assert.IsInstanceOfType<InvalidOperationException>(
            node.LastProcessError,
            "the exception a cycle threw should be recorded where a caller can diagnose it"
        );

        // And the graph keeps running: the node stays, and the context is still usable afterwards.
        Assert.IsTrue(
            reg.Current.Nodes.Any(n => string.Equals(n.Name, name, StringComparison.Ordinal)),
            "the node was torn out of the graph by a fault that should only have dropped one cycle"
        );
    }

    /// <summary>
    /// An exported source reconfigured over and over while it processes keeps delivering its ramp
    /// intact, and none of its callbacks faults.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The hostile case for the node's buffer state. Every consumer that leaves takes the port's
    /// last link with it, and upstream then clears the port's format (<c>pw_impl_port_release_mix</c>),
    /// which clears its buffers and io; the next consumer sets a format, buffers and io again. All
    /// of that arrives on the main loop while the data loop may be inside <c>process</c>, which is
    /// the crossing the <c>SPA_IO_Buffers</c> swap is locked for. Overlapping a second consumer in
    /// alternate rounds adds a link to a port that is already running.
    /// </para>
    /// <para>
    /// A torn crossing shows as a fault in a callback (recorded, not thrown, since a throw there
    /// aborts the process), as a round that receives nothing, or as a ramp that breaks because a
    /// buffer was recycled while still in use.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task AnExportedSourceReconfiguredWhileProcessing_KeepsItsDataIntact()
    {
        const int Rounds = 6;
        using var cts = new CancellationTokenSource(_budget * 2, TimeProvider.System);

        string name = GraphSession.UniqueName("pwnet-exportchurn");

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-exportchurn",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry reg = session.Registry;

        var ramp = new Ramp();
        await using var node = new PipeWireNodeProvider(
            ctx,
            name,
            PipeWireExportedFormat.AudioF32(Rate, Channels),
            SpaDirection.Output,
            new Dictionary<string, string> { [PipeWireKeys.MediaClass] = "Audio/Source" }
        );
        await node.PublishAsync(cts.Token);

        node.ProcessCallback = (_, data) => ramp.Fill(data);

        PipeWireNode exported = await reg.NodeNamedAsync(name, cts.Token)
            .OrFail("the exported node never appeared in the graph");
        _ = await reg.PortOfAsync(exported, SpaDirection.Output, cts.Token)
            .OrFail("the exported node never registered an output port to route to");

        for (int round = 0; round < Rounds; round++)
        {
            var first = new RampRecorder();
            var second = new RampRecorder();

            await using (
                PipeWireAudioCapture a = await ConnectRampConsumerAsync(
                    ctx,
                    string.Create(CultureInfo.InvariantCulture, $"{name}-a{round}"),
                    exported.Id,
                    first,
                    cts.Token
                )
            )
            {
                if (round % 2 == 1)
                {
                    await using PipeWireAudioCapture b = await ConnectRampConsumerAsync(
                        ctx,
                        string.Create(CultureInfo.InvariantCulture, $"{name}-b{round}"),
                        exported.Id,
                        second,
                        cts.Token
                    );
                    _ = await second.ReachAsync(2001, cts.Token);
                    second.AssertIntact(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"round {round}, joining consumer"
                        )
                    );
                }

                _ = await first.ReachAsync(2001, cts.Token);
            }

            first.AssertIntact(string.Create(CultureInfo.InvariantCulture, $"round {round}"));
        }

        Assert.IsNull(
            node.LastCallbackError,
            $"a node callback faulted while reconfigured: {node.LastCallbackError}"
        );
        Assert.IsNull(
            node.LastProcessError,
            $"the process handler faulted while reconfigured: {node.LastProcessError}"
        );
    }

    /// <summary>
    /// A node that misses a cycle can say so, and the graph takes the report.
    /// </summary>
    /// <remarks>
    /// <para>
    /// `xrun` is the only way a node reports an over or underrun; nothing can report one on its
    /// behalf, so a node without access to it leaves the daemon's accounting silently wrong. The
    /// graph installs the callback through `set_callbacks` once the node is scheduled, which is why
    /// this reports from inside a cycle rather than from the test thread.
    /// </para>
    /// <para>
    /// A `false` return is legal - it means the graph installed no xrun callback - so the assertion
    /// is that a report from inside a cycle is accepted, which is what proves the pointer the node
    /// stored is the graph's and is live.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task ANodeThatMissesACycle_CanReportTheXrunToTheGraph()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        string name = GraphSession.UniqueName("pwnet-xrun");

        await using GraphSession session = await GraphSession.ConnectAsync("pwnet-xrun", cts.Token);
        PipeWireContext ctx = session.Context;
        PipeWireRegistry reg = session.Registry;

        await using var node = new PipeWireNodeProvider(
            ctx,
            name,
            PipeWireExportedFormat.AudioF32(Rate, Channels),
            SpaDirection.Output,
            new Dictionary<string, string> { [PipeWireKeys.MediaClass] = "Audio/Source" }
        );
        await node.PublishAsync(cts.Token);

        var reported = new Tally();
        int accepted = 0;

        node.ProcessCallback = (self, data) =>
        {
            // Reported from the realtime thread, which is where the graph expects its callbacks.
            if (
                reported.Increment() <= 3
                && self.ReportXrun(TimeSpan.FromMilliseconds(1), TimeSpan.FromMicroseconds(250))
            )
            {
                Interlocked.Increment(ref accepted);
            }

            return 0;
        };

        // Something has to pull, or the node is never scheduled and no callbacks are installed.
        await using var capture = new PipeWireAudioCapture(ctx, name + "-sink");
        capture.Connect(
            PipeWireTarget.Id((await reg.NodeNamedAsync(name, cts.Token)).Id),
            cancellationToken: TestContext.CancellationToken
        );
        _ = await reported.AtLeast(3).Within(TimeSpan.FromSeconds(5), cts.Token);

        Assert.IsGreaterThan(0, reported.Value, "the exported node was never driven");

        Assert.IsGreaterThan(
            0,
            Volatile.Read(ref accepted),
            "the graph installed no xrun callback, so a node here cannot report a missed cycle at all"
        );
    }

    /// <summary>A node with no process handler is driven anyway, and produces silence.</summary>
    /// <remarks>
    /// <para>
    /// Setting <c>ProcessCallback</c> is optional, and a node without one is a real shape: a node
    /// exported to hold a place in the graph, or one whose handler is attached later. The graph
    /// still schedules it, so every cycle reaches the produce path with nothing to call.
    /// </para>
    /// <para>
    /// The answer has to be an empty cycle rather than a refusal. Returning an error would make the
    /// graph treat the node as broken and tear the link down, where the honest outcome is a node
    /// that is simply not producing yet.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task AnExportedNodeWithNoHandler_IsStillDrivenAndProducesSilence()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        string name = GraphSession.UniqueName("pwnet-nohandler");

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-nohandler",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry reg = session.Registry;

        await using var node = new PipeWireNodeProvider(
            ctx,
            name,
            PipeWireExportedFormat.AudioF32(Rate, Channels),
            SpaDirection.Output,
            new Dictionary<string, string> { [PipeWireKeys.MediaClass] = "Audio/Source" }
        );
        await node.PublishAsync(cts.Token);

        // Deliberately no ProcessCallback.
        PipeWireNode exported = await reg.NodeNamedAsync(name, cts.Token)
            .OrFail("the exported node never appeared in the graph");

        _ = await reg.PortOfAsync(exported, SpaDirection.Output, cts.Token)
            .OrFail("the exported node never registered an output port to route to");

        var frames = new Tally();
        int nonZero = 0;

        await using var capture = new PipeWireAudioCapture(ctx, $"{name}-sink");
        capture.FrameReady += (_, f) =>
        {
            frames.Increment();
            unsafe
            {
                ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(f.Samples);
                foreach (float v in floats)
                {
                    if (v != 0f)
                    {
                        Interlocked.Increment(ref nonZero);
                        break;
                    }
                }
            }
        };

        capture.Connect(
            PipeWireTarget.Id(exported.Id),
            new()
            {
                SampleRate = Rate,
                Channels = Channels,
                Format = AudioSampleFormat.F32Le,
            },
            TestContext.CancellationToken
        );
        await capture.WaitForStreamingAsync(cts.Token);

        _ = await frames.AtLeast(10).Within(TimeSpan.FromMilliseconds(5000), cts.Token);

        Assert.IsTrue(node.HasBeenScheduled, "a node with no handler was never driven at all");

        Assert.IsFalse(
            node.HasProcessed,
            "a node with no handler reported that a handler had produced something"
        );

        Assert.IsGreaterThan(0, node.BufferCount, "the graph never gave the node any buffers");
        Assert.IsNull(node.LastProcessError, "an absent handler was recorded as a process fault");

        Assert.AreEqual(
            0,
            Volatile.Read(ref nonZero),
            "a node with no handler produced something other than silence"
        );

        // Still there: an empty cycle is not a reason for the graph to drop the node.
        Assert.IsTrue(
            reg.Current.Nodes.Any(n => n.Id == exported.Id),
            "the graph removed a node that was merely producing nothing"
        );
    }

    private static async Task<PipeWireAudioCapture> ConnectRampConsumerAsync(
        PipeWireContext ctx,
        string name,
        uint target,
        RampRecorder received,
        CancellationToken ct
    )
    {
        var capture = new PipeWireAudioCapture(ctx, name);
        capture.FrameReady += (_, frame) => received.Record(frame.Samples);

        capture.Connect(
            PipeWireTarget.Id(target),
            new()
            {
                SampleRate = Rate,
                Channels = Channels,
                Format = AudioSampleFormat.F32Le,
            },
            ct
        );
        await capture.WaitForStreamingAsync(ct);
        return capture;
    }
}
