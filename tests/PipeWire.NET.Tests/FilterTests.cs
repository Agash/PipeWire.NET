using System.Collections.Immutable;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// Filters: a node of this process's own, inside the graph, processing audio as it passes through.
/// </summary>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class FilterTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(25);

    [TestMethod]
    public async Task AConnectedFilter_AppearsInTheGraphWithItsPorts()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-filter",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry registry = session.Registry;

        await using var filter = new PipeWireFilter(ctx, "pwnet_filter");

        // Stereo is two ports, not one interleaved port - that is what makes a filter routable per
        // channel, and it is the thing most likely to be got wrong by analogy with streams.
        filter.AddAudioPort(SpaDirection.Input, "input_FL");
        filter.AddAudioPort(SpaDirection.Input, "input_FR");
        filter.AddAudioPort(SpaDirection.Output, "output_FL");
        filter.AddAudioPort(SpaDirection.Output, "output_FR");

        Assert.HasCount(4, filter.Ports);
        Assert.IsNull(filter.NodeId, "a filter is not in the graph until it is connected");

        uint nodeId = await filter.ConnectAsync(cancellationToken: cts.Token);

        // The node id the daemon assigned, read back through the loop lock. Null before this
        // point is "not yet", not an error.
        Assert.AreEqual(nodeId, filter.NodeId);

        // The registry has to see it as an ordinary node, because that is what it is to everything
        // else in the graph.
        ImmutableArray<PipeWirePort> ports = (
            await registry.WaitUntilAsync(g => g.GetPortsForNode(nodeId).Length >= 4, cts.Token)
        ).GetPortsForNode(nodeId);

        Assert.IsNotNull(registry.Current.GetNode(nodeId), "the filter must appear as a node");
        Assert.AreEqual(2, ports.Count(p => p.IsDataInput));
        Assert.AreEqual(2, ports.Count(p => p.IsDataOutput));
    }

    [TestMethod]
    public async Task AFilterLinkedIntoTheGraph_IsDrivenAndSeesItsBuffers()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-filter-run",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry registry = session.Registry;

        await using var filter = new PipeWireFilter(ctx, "pwnet_filter_run");
        PipeWireAudioPort output = filter.AddAudioPort(SpaDirection.Output, "output_FL");

        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long cycles = 0;
        long buffered = 0;

        filter.ProcessCallback = (_, cycle) =>
        {
            // The realtime thread. Nothing here allocates: the buffer is written in place, and the
            // only signals out are counters and a completion source that already exists.
            Interlocked.Increment(ref cycles);

            Span<float> samples = output.GetSamples(cycle);
            if (!samples.IsEmpty)
            {
                samples.Clear();
                Interlocked.Increment(ref buffered);
                ran.TrySetResult();
            }
        };

        (PipeWireNode sink, _) = await LinkToSinkAsync(
            registry,
            filter,
            "pwnet_filter_run_sink",
            cts.Token
        );

        await ran.Task.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, cts.Token);

        Assert.IsGreaterThan(0, Interlocked.Read(ref cycles), "the filter never processed a cycle");
        Assert.IsGreaterThan(
            0,
            Interlocked.Read(ref buffered),
            "the filter never received a buffer to write"
        );

        await registry.DestroyAsync(sink.Id, cts.Token);
    }

    [TestMethod]
    public async Task AProcessCallbackThatThrows_DoesNotTakeTheProcessDown()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-filter-throw",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry registry = session.Registry;

        await using var filter = new PipeWireFilter(ctx, "pwnet_filter_throw");
        filter.AddAudioPort(SpaDirection.Output, "output_FL");

        var threw = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int cycles = 0;
        filter.ProcessCallback = (_, cycle) =>
        {
            // The second cycle: by then the filter has recorded what the first one threw.
            if (++cycles == 2)
            {
                threw.TrySetResult();
            }

            // An exception crossing a reverse P/Invoke aborts the process. That the test survives at
            // all is the assertion; the ones after it prove the graph kept running too.
            throw new InvalidOperationException("deliberate");
        };

        (PipeWireNode sink, _) = await LinkToSinkAsync(
            registry,
            filter,
            "pwnet_filter_throw_sink",
            cts.Token
        );

        await threw.Task.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, cts.Token);

        // And the throw is visible afterwards. Without this the filter is silent about a handler
        // that fails every cycle, which is indistinguishable from one that processed nothing.
        Assert.IsInstanceOfType<InvalidOperationException>(
            filter.LastProcessError,
            "the filter did not record the exception its process callback threw"
        );

        Assert.IsGreaterThan(
            0,
            filter.ProcessErrorCount,
            "the filter recorded an error but counted no failures"
        );

        await registry.ReadyAsync(cts.Token);
        await registry.DestroyAsync(sink.Id, cts.Token);
    }

    [TestMethod]
    public async Task PortsThatComeAndGoWhileTheFilterRuns_LeaveItsCyclesAlone()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-filter-late",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry registry = session.Registry;

        await using var filter = new PipeWireFilter(ctx, "pwnet_filter_late");
        filter.AddAudioPort(SpaDirection.Output, "output_FL");
        var cycles = new Tally();
        filter.ProcessCallback = (f, cycle) =>
        {
            foreach (PipeWireFilterPort port in f.Ports)
            {
                ((PipeWireAudioPort)port).GetSamples(cycle).Clear();
            }

            cycles.Increment();
        };
        (PipeWireNode sink, uint node) = await LinkToSinkAsync(
            registry,
            filter,
            "pwnet_filter_late_sink",
            cts.Token
        );
        await filter.WaitForStreamingAsync(cts.Token);

        // Every change happens between two cycles, however many run meanwhile.
        for (int i = 0; i < 200; i++)
        {
            PipeWireAudioPort passing = filter.AddAudioPort(SpaDirection.Output, "passing");
            Assert.IsTrue(filter.RemovePort(passing));
        }

        PipeWireAudioPort late = filter.AddAudioPort(SpaDirection.Output, "output_FR");
        _ = await registry
            .WaitForAsync(
                g => g.GetPortsForNode(node).FirstOrDefault(p => p.Name == late.Name),
                cts.Token
            )
            .OrFail("a port added to a running filter never reached the graph");

        int before = cycles.Value;
        _ = await cycles.AtLeast(before + 5).Within(TimeSpan.FromSeconds(5), cts.Token);
        Assert.IsGreaterThanOrEqualTo(before + 5, cycles.Value, "the filter stopped running");
        Assert.IsNull(filter.LastProcessError);
        Assert.HasCount(2, filter.Ports);

        await registry.DestroyAsync(sink.Id, cts.Token);
    }

    [TestMethod]
    public async Task APortWithoutABuffer_HandsOutNothing()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-filter-nobuf",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        // Never connected, so no port has a buffer.
        await using var filter = new PipeWireFilter(ctx, "pwnet_filter_nobuf");
        PipeWireAudioPort audio = filter.AddAudioPort(SpaDirection.Output, "output_FL");
        PipeWireVideoPort video = filter.AddVideoPort(SpaDirection.Output, "frames");
        PipeWireEventPort input = filter.AddEventPort(
            SpaDirection.Input,
            "events_in",
            PipeWireEventFormat.Midi
        );
        PipeWireEventPort output = filter.AddEventPort(
            SpaDirection.Output,
            "events_out",
            PipeWireEventFormat.Midi
        );

        var cycle = new PipeWireFilterCycle(
            filter,
            new PipeWireGraphClock { Duration = 1024 },
            new PipeWireVideoGeometry(16, 16, 25, 1)
        );
        Assert.IsTrue(audio.GetSamples(cycle).IsEmpty);
        Assert.IsTrue(video.GetPixels(cycle).IsEmpty);
        Assert.IsFalse(input.ReadEvents(cycle).MoveNext());
        using PipeWireEventWriter events = output.WriteEvents(cycle);
        Assert.IsFalse(events.TryAdd(0, SpaControlType.Midi, [0x90, 0x3C, 0x64]));

        filter.RemovePort(audio);
        Assert.IsTrue(audio.GetSamples(cycle).IsEmpty, "a removed port handed out a buffer");
    }

    [TestMethod]
    public async Task APort_RefusesTheCycleOfAnotherFilter()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-filter-foreign",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        await using var one = new PipeWireFilter(ctx, "pwnet_filter_one");
        await using var two = new PipeWireFilter(ctx, "pwnet_filter_two");
        PipeWireAudioPort port = one.AddAudioPort(SpaDirection.Output, "output_FL");

        // The other filter runs at other times, when the buffers of this one are the graph's.
        Assert.ThrowsExactly<ArgumentException>(() =>
            port.GetSamples(new PipeWireFilterCycle(two, default, video: null))
        );
        Assert.ThrowsExactly<ArgumentException>(() => port.GetSamples(default));
    }

    [TestMethod]
    public async Task AnEventPort_GoesOneWay()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-filter-midi",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        await using var filter = new PipeWireFilter(ctx, "pwnet_filter_midi");
        PipeWireEventPort input = filter.AddEventPort(
            SpaDirection.Input,
            "midi-in",
            PipeWireEventFormat.Midi
        );
        PipeWireEventPort output = filter.AddEventPort(
            SpaDirection.Output,
            "control-out",
            PipeWireEventFormat.Control
        );

        Assert.AreEqual(PipeWireEventFormat.Midi, input.Format);
        Assert.AreEqual(PipeWireEventFormat.Control, output.Format);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
        {
            using PipeWireEventWriter _ = input.WriteEvents(
                new PipeWireFilterCycle(filter, default, video: null)
            );
        });
        Assert.ThrowsExactly<InvalidOperationException>(() =>
        {
            _ = output.ReadEvents(new PipeWireFilterCycle(filter, default, video: null));
        });
    }

    [TestMethod]
    public async Task DisposingTheContextBeforeTheFilter_IsSafe()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        var ctx = new PipeWireContext("pwnet-filter-order", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(cts.Token);

        var filter = new PipeWireFilter(ctx, "pwnet_filter_order");
        filter.AddAudioPort(SpaDirection.Output, "output_FL");
        await filter.ConnectAsync(cancellationToken: cts.Token);

        // The wrong order on purpose: the filter handle holds the core, which holds the context,
        // which holds the loop, so none of them can be gone while the filter is alive.
        await ctx.DisposeAsync();
        await filter.DisposeAsync();
    }

    [TestMethod]
    [TestCategory("RequiresPipeWire168")]
    public async Task AMidiAndAControlPort_JoinTheGraphBesideAudio()
    {
        // MIDI and control ports are not audio ports with a different name,
        // they declare DSP formats the graph links by.
        // 1.0.5 reports a fresh unlinked filter as driving where 1.6.8 does not,
        // so this expectation only holds where the daemon behaves the newer way.
        SessionGates.RequireDaemonAtLeast(1, 6, 8);
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-filter-ports",
            cts.Token
        );
        PipeWireContext ctx = session.Context;

        await using var filter = new PipeWireFilter(ctx, "pwnet_filter_ports");
        filter.AddAudioPort(SpaDirection.Output, "output_FL");
        PipeWireEventPort midi = filter.AddEventPort(
            SpaDirection.Input,
            "midi_in",
            PipeWireEventFormat.Midi
        );
        PipeWireEventPort control = filter.AddEventPort(
            SpaDirection.Input,
            "control_in",
            PipeWireEventFormat.Control
        );
        PipeWireEventPort extra = filter.AddEventPort(
            SpaDirection.Output,
            "midi_out",
            PipeWireEventFormat.Midi,
            new Dictionary<string, string> { ["port.alias"] = "pwnet_midi_out" }
        );

        Assert.HasCount(4, filter.Ports);
        Assert.AreEqual("midi_in", midi.Name);
        Assert.AreEqual("control_in", control.Name);
        Assert.AreEqual("midi_out", extra.Name);

        // Neither an input nor an output, and no such DSP format: both are caller mistakes the
        // daemon must never see.
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            filter.AddAudioPort((SpaDirection)999, "bad")
        );
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            filter.AddEventPort(SpaDirection.Input, "bad", (PipeWireEventFormat)999)
        );

        await filter.ConnectAsync(cancellationToken: cts.Token);

        // On a live filter these reach the daemon instead of the guards above. Not driving
        // anything (nothing is linked), so triggering is a no-op cycle request and deactivating
        // is restored before leaving.
        Assert.IsFalse(filter.IsDriving);
        filter.TriggerCycle();
        filter.SetActive(active: false);
        filter.SetActive(active: true);
    }

    [TestMethod]
    public async Task AnUnconnectedFilter_ReportsItsStateHonestly()
    {
        // Every guard on the filter answers from local state: nothing here reaches the daemon,
        // so a filter that was never connected must still refuse work rather than crashing in it.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-filter-state",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        await using var filter = new PipeWireFilter(ctx, "pwnet_filter_state");

        Assert.IsNull(filter.NodeId, "a filter that never connected has no node");
        Assert.AreEqual(PipeWireFilterState.Unconnected, filter.State);
        Assert.IsFalse(filter.IsDriving, "a filter that never connected drives nothing");

        Assert.ThrowsExactly<InvalidOperationException>(() => filter.SetActive(active: true));

        await filter.DisposeAsync();

        // What only reads answers, and orders are refused.
        Assert.AreEqual(PipeWireFilterState.Unconnected, filter.State);
        Assert.IsFalse(filter.IsDriving);
        filter.TriggerCycle();
        Assert.ThrowsExactly<ObjectDisposedException>(() => filter.SetActive(active: true));
    }

    [TestMethod]
    public async Task CreatingAFilterOnAnUnstartedContext_IsRefused()
    {
        // Connecting is what fails, not creating: without a core there is nothing to build on.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-filter-cold",
            ConsoleTestLoggerFactory.Instance
        );

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            new PipeWireFilter(ctx, "pwnet_filter_cold")
        );
    }

    /// <summary>A port can be taken out of a running filter without rebuilding it.</summary>
    /// <remarks>
    /// Destroying the filter would take the links of every other port with it, so what counts is that the
    /// filter keeps working and its other port survives.
    /// </remarks>
    [TestMethod]
    public async Task APortRemovedFromALiveFilter_LeavesTheRestOfItWorking()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-filter-removeport",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        await using var filter = new PipeWireFilter(ctx, "pwnet_filter_removeport");
        PipeWireAudioPort keep = filter.AddAudioPort(SpaDirection.Output, "output_FL");
        PipeWireAudioPort drop = filter.AddAudioPort(SpaDirection.Output, "output_FR");

        await filter.ConnectAsync(cancellationToken: cts.Token);
        Assert.HasCount(2, filter.Ports);

        filter.RemovePort(drop);

        Assert.HasCount(1, filter.Ports, "the removed port is still listed");
        Assert.AreSame(keep, filter.Ports[0], "the wrong port was removed");

        // Removing one port must not have taken the filter with it.
        Assert.AreNotEqual(PipeWireFilterState.Error, filter.State);

        Assert.IsFalse(filter.RemovePort(drop), "a port was removed twice");
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            drop.UpdateProperties(new Dictionary<string, string>())
        );
    }

    /// <summary>A connected filter can be retagged, as every stream type already could.</summary>
    /// <remarks>
    /// `pw_filter_update_properties` returns how many keys changed and re-emits the node or port
    /// info, so the deterministic assertion is that the first call changes the key and an identical
    /// second call changes nothing. Whether a snapshot shows it is the registry's enrichment, not
    /// this call's contract.
    /// </remarks>
    [TestMethod]
    public async Task AConnectedFilter_CanBeRetagged()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-filter-retag",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        await using var filter = new PipeWireFilter(ctx, "pwnet_filter_retag");
        PipeWireAudioPort port = filter.AddAudioPort(SpaDirection.Output, "output_FL");
        await filter.ConnectAsync(cancellationToken: cts.Token);

        var properties = new Dictionary<string, string>
        {
            [PipeWireKeys.NodeDescription] = "retagged by a test",
        };

        Assert.IsGreaterThan(
            0,
            filter.UpdateProperties(properties),
            "the new description changed nothing, so it was never stored"
        );

        Assert.AreEqual(
            0,
            filter.UpdateProperties(properties),
            "setting the same value twice reported a change, so the first one did not stick"
        );

        // And a port by itself.
        Assert.IsGreaterThan(
            0,
            port.UpdateProperties(
                new Dictionary<string, string> { [PipeWireKeys.PortName] = "renamed" }
            ),
            "a per-port retag changed nothing"
        );

        Assert.AreNotEqual(
            PipeWireFilterState.Error,
            filter.State,
            "retagging put the filter into the error state"
        );
    }

    /// <summary>A filter can be subscribed to the commands its node is sent.</summary>
    /// <remarks>
    /// Which commands arrive is the daemon's business, so what is tested is that listening disturbs nothing.
    /// </remarks>
    [TestMethod]
    public async Task AFilter_CanSubscribeToItsNodesCommands()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-filter-command",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        await using var filter = new PipeWireFilter(ctx, "pwnet_filter_command");
        filter.AddAudioPort(SpaDirection.Output, "output_FL");

        int commands = 0;
        void OnCommand(object? sender, SpaNodeCommand command) =>
            Interlocked.Increment(ref commands);

        filter.CommandReceived += OnCommand;

        await filter.ConnectAsync(cancellationToken: cts.Token);

        Assert.AreNotEqual(
            PipeWireFilterState.Error,
            filter.State,
            "subscribing to commands put the filter into the error state"
        );

        Assert.IsNull(filter.LastProcessError, "the command handler faulted");

        filter.CommandReceived -= OnCommand;
    }

    /// <summary>
    /// Puts a filter into the graph and links its output to a sink, so the graph has a reason to
    /// drive it. Autoconnect is deliberately not used: linking explicitly is what a filter host
    /// actually does, and it does not depend on session-manager policy being present.
    /// </summary>
    private static async Task<(PipeWireNode Sink, uint FilterNodeId)> LinkToSinkAsync(
        PipeWireRegistry registry,
        PipeWireFilter filter,
        string sinkName,
        CancellationToken cancellationToken
    )
    {
        PipeWireNode sink = await registry.CreateVirtualSinkAsync(
            "FilterSink",
            new() { Name = sinkName },
            cancellationToken
        );

        uint filterNodeId = await filter.ConnectAsync(cancellationToken: cancellationToken);

        // Both ends' ports reach the registry a moment after their nodes do, so both are waited
        // for - the sink's are no more immediate than the filter's.
        PipeWirePort source = await registry.WaitForAsync(
            g => g.GetPortsForNode(filterNodeId).FirstOrDefault(p => p.IsDataOutput),
            cancellationToken
        );
        PipeWirePort target = await registry.WaitForAsync(
            g => g.GetPortsForNode(sink.Id).FirstOrDefault(p => p.IsDataInput),
            cancellationToken
        );

        await registry.CreateLinkAsync(source, target, cancellationToken: cancellationToken);
        return (sink, filterNodeId);
    }
}
