#pragma warning disable MSTEST0058 // What the machine lacks shows only as this exception.
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// Abuse of the public surface: lifecycle called out of order, names a caller should not send,
/// pressure from many simultaneous connections, and the daemon dropping us mid-session.
/// </summary>
/// <remarks>
/// Nothing here is a supported usage. The bar is that each one fails predictably - a documented
/// exception, or a clean shutdown - rather than hanging, corrupting the graph, or taking the process
/// down. A native binding that only behaves when used correctly is a binding that crashes in
/// production.
/// </remarks>
[ExpectsLibraryError("handler threw")]
[ExpectsLibraryError("stream error")]
[ExpectsLibraryError("ParameterChanged handler")]
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class HostileConditionsTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(40);

    /// <summary>
    /// Every accessor on a disposed capture, called anyway. Each has to answer rather than touch
    /// the native stream it no longer owns.
    /// </summary>
    /// <remarks>
    /// This is the shape a real consumer hits without meaning to: a UI polling the graph clock, or
    /// a sender pulling frames, that races its own teardown. The guards exist for that, and an
    /// unguarded one is a use-after-free into a destroyed pw_stream rather than an exception.
    /// </remarks>
    [TestMethod]
    public async Task EveryAccessorOnADisposedCapture_AnswersInsteadOfTouchingTheStream()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using var ctx = new PipeWireContext(
            "pwnet-hc-disposed",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        // Targeted at a producer of this test's own. Untargeted, the session manager routes a video
        // capture to the default camera, and on a machine whose camera nothing feeds - the lab box's
        // v4l2 loopback - the daemon logs a failed VIDIOC_STREAMON for every run of this test.
        await using PipeWireVideoOutput source = await StartSourceAsync(
            ctx,
            "pwnet-hc-disposed-src",
            cts.Token
        );

        var capture = new PipeWireVideoCapture(ctx, "pwnet-hc-disposed-consumer")
        {
            KeepLatestFrame = true,
        };
        capture.Connect(
            PipeWireTarget.Id(await source.WaitForNodeIdAsync(cts.Token)),
            new() { PreferredFormats = [PixelFormat.Bgra] },
            TestContext.CancellationToken
        );
        await capture.DisposeAsync();

        // Reading state: all null or empty, none of them a throw and none of them a native call.
        Assert.IsNull(capture.GraphClock);
        Assert.IsNull(capture.RateMatch);
        Assert.IsNull(capture.NodeId);
        Assert.IsTrue(capture.Controls.IsEmpty);
        Assert.IsNull(capture.GetControl(SpaProp.Volume));

        // A frame that was kept went with the capture.
        Assert.IsFalse(capture.TryGetLatestFrame(out _));

        // Every command says that the stream is gone.
        Assert.ThrowsExactly<ObjectDisposedException>(() =>
            capture.TrySetRate(1.5, TestContext.CancellationToken)
        );
        Assert.ThrowsExactly<ObjectDisposedException>(() =>
            capture.AnnounceLatency(
                new PipeWireLatency(SpaDirection.Input),
                cancellationToken: TestContext.CancellationToken
            )
        );
        Assert.ThrowsExactly<ObjectDisposedException>(() =>
            capture.SetControl(SpaProp.Volume, [0.5f], TestContext.CancellationToken)
        );

        // And disposing again, which a using block layered over an explicit dispose does routinely.
        await capture.DisposeAsync();
    }

    /// <summary>
    /// Keeping the latest frame takes a buffer from its source, so it happens only when asked for.
    /// </summary>
    [TestMethod]
    public async Task PullingWithoutOptingIn_ReturnsNothing()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using var ctx = new PipeWireContext(
            "pwnet-hc-nopull",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        // Frames have to be flowing for "nothing retained" to mean anything: with no producer a
        // puller gets nothing whether or not retention is on.
        await using PipeWireVideoOutput source = await StartSourceAsync(
            ctx,
            "pwnet-hc-nopull-src",
            cts.Token
        );

        await using var capture = new PipeWireVideoCapture(ctx, "pwnet-hc-nopull-consumer");
        Assert.IsFalse(capture.KeepLatestFrame, "a frame is kept without having been asked for");

        var delivered = new Tally();
        capture.FrameReady += (_, _) => delivered.Increment();
        capture.Connect(
            PipeWireTarget.Id(await source.WaitForNodeIdAsync(cts.Token)),
            new() { PreferredFormats = [PixelFormat.Bgra] },
            TestContext.CancellationToken
        );
        await capture.WaitForStreamingAsync(cts.Token);

        _ = await delivered.AtLeast(5).Within(TimeSpan.FromMilliseconds(3000), cts.Token);
        Assert.IsGreaterThanOrEqualTo(
            5,
            delivered.Value,
            "no frames flowed, so there was nothing to not retain"
        );

        Assert.IsFalse(capture.TryGetLatestFrame(out _));
    }

    [TestMethod]
    public async Task StartingTwice_IsRefusedWithoutLeakingTheFirstLoop()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using var ctx = new PipeWireContext(
            "pwnet-hc-twice",
            ConsoleTestLoggerFactory.Instance
        );

        await ctx.StartAsync(cts.Token);

        // Whatever it does, it must not silently start a second loop and orphan the first.
        try
        {
            await ctx.StartAsync(cts.Token);
        }
        catch (InvalidOperationException) { }

        // Either way the context must still be usable afterwards.
        await using var reg = new PipeWireRegistry(ctx);
        await reg.ReadyAsync(cts.Token);
        Assert.IsNotEmpty(reg.Current.Nodes, "the context stopped working after a double start");
    }

    [TestMethod]
    public async Task BuildingARegistryOnAnUnstartedContext_FailsRatherThanCrashing()
    {
        await using var ctx = new PipeWireContext(
            "pwnet-hc-unstarted",
            ConsoleTestLoggerFactory.Instance
        );

        // There is no connection to ask yet, and the native calls would read a null pointer.
        Assert.ThrowsExactly<InvalidOperationException>(() => new PipeWireRegistry(ctx));
        Assert.ThrowsExactly<InvalidOperationException>(() => new PipeWireFilter(ctx, "none"));
        await using var output = new PipeWireAudioOutput(ctx, "none");
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            output.Connect(cancellationToken: TestContext.CancellationToken)
        );
        await using var provider = new PipeWireMetadataProvider(ctx, "none");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            provider.PublishAsync(TestContext.CancellationToken)
        );
    }

    [TestMethod]
    public async Task DisposingAnUnstartedContext_IsClean()
    {
        var ctx = new PipeWireContext("pwnet-hc-nostart", ConsoleTestLoggerFactory.Instance);

        // Nothing was allocated natively; unwinding must cope with that rather than freeing nulls.
        await ctx.DisposeAsync();
        await ctx.DisposeAsync();
    }

    [TestMethod]
    public async Task UsingAContextAfterDisposal_ThrowsRatherThanTouchingFreedMemory()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        var ctx = new PipeWireContext("pwnet-hc-afterdispose", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(cts.Token);
        await ctx.DisposeAsync();

        // The loop and core are gone. Every entry point has to notice.
        try
        {
            await using var reg = new PipeWireRegistry(ctx);
            Assert.Fail("a registry on a disposed context must not appear to work");
        }
        catch (Exception ex)
            when (ex
                    is ObjectDisposedException
                        or InvalidOperationException
                        or ArgumentNullException
            ) { }
    }

    [TestMethod]
    public async Task DisposingWhileTheRegistryIsStillAlive_DoesNotCrash()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        var ctx = new PipeWireContext("pwnet-hc-order", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(cts.Token);

        var reg = new PipeWireRegistry(ctx);
        await reg.ReadyAsync(cts.Token);

        // Deliberately the wrong order: the loop the registry depends on goes first. The handle
        // ref-counting exists precisely so this does not free the loop out from under it.
        await ctx.DisposeAsync();
        await reg.DisposeAsync();
    }

    // ------------------------------------------------------------------ hostile names
    [TestMethod]
    [DataRow("a")]
    [DataRow("with spaces and punctuation!")]
    [DataRow("äöüß 中文 \U0001F50A")]
    [DataRow("../../etc/passwd")]
    [DataRow("node.name=injected media.class=Video/Source")]
    [DataRow("'; DROP TABLE nodes; --")]
    [DataRow("\t\n\r")]
    public async Task ANodeNameThatIsHostileOrExotic_IsHandledOrRefusedCleanly(string name)
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-hc-names",
            cts.Token
        );
        PipeWireRegistry reg = session.Registry;

        // These become C strings in a property dictionary. The property separator characters are
        // the interesting ones: a name must not be able to inject a second property.
        try
        {
            PipeWireNode node = await reg.CreateVirtualSinkAsync(
                "Hostile",
                new() { Name = name },
                cts.Token
            );

            PipeWireNode? live = reg.Current.GetNode(node.Id);
            Assert.IsNotNull(live);
            Assert.AreEqual(
                name,
                live.Name,
                "the name must round-trip exactly, not be reinterpreted"
            );
            Assert.AreEqual(
                "Audio/Sink",
                live.MediaClass,
                "a name must never be able to change another property"
            );

            await reg.DestroyAsync(node.Id, cts.Token);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // A refusal is also acceptable; a crash or a corrupted graph is not.
        }
    }

    [TestMethod]
    public async Task ANameContainingAnEmbeddedNul_DoesNotTruncateSilentlyIntoAnotherProperty()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-hc-nul",
            cts.Token
        );
        PipeWireRegistry reg = session.Registry;

        // A C string ends at the first NUL, so everything after it is invisible to the daemon.
        // Whatever we do, the surviving prefix must be exactly what the graph reports.
        const string Name = "pwnet_hc_nul\0hidden";
        try
        {
            PipeWireNode node = await reg.CreateVirtualSinkAsync(
                "Nul",
                new() { Name = Name },
                cts.Token
            );

            string? stored = reg.Current.GetNode(node.Id)?.Name;
            Assert.IsNotNull(stored);
            Assert.IsFalse(
                stored.Contains("hidden", StringComparison.Ordinal),
                "text after a NUL must not reappear in the graph"
            );

            await reg.DestroyAsync(node.Id, cts.Token);
        }
        catch (ArgumentException) { }
    }

    [TestMethod]
    public async Task AVeryLongNodeName_IsAcceptedOrRefusedButNeverTruncatedSilently()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-hc-long",
            cts.Token
        );
        PipeWireRegistry reg = session.Registry;

        string name = "pwnet_hc_" + new string('x', 8192);
        PipeWireNode node = await reg.CreateVirtualSinkAsync(
            "Long",
            new() { Name = name },
            cts.Token
        );

        string? stored = reg.Current.GetNode(node.Id)?.Name;
        Assert.AreEqual(name, stored, "a name that was accepted must come back whole");

        await reg.DestroyAsync(node.Id, cts.Token);
    }

    // ------------------------------------------------------------------ streams pointed nowhere
    [TestMethod]
    public async Task CapturingFromANodeThatDoesNotExist_FailsOrIdlesButNeverHangs()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using var ctx = new PipeWireContext(
            "pwnet-hc-nowhere",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        var states = new List<PipeWireStreamState>();
        int frames = 0;

        // Without node.dont-fallback WirePlumber links a stream whose target does not exist to the
        // default source instead (linking/find-defined-target.lua), so "streaming" would be a correct
        // answer about a different node. Set, the policy waits for the named target, which is the
        // case this test is about.
        await using var capture = new PipeWireVideoCapture(ctx, "pwnet-hc-nowhere-consumer")
        {
            ExtraProperties = new Dictionary<string, string> { ["node.dont-fallback"] = "true" },
        };
        capture.StateChanged += (_, s) =>
        {
            lock (states)
            {
                states.Add(s.Current);
            }
        };
        capture.FrameReady += (_, _) => Interlocked.Increment(ref frames);

        // 999999 is not a live global. Connecting to it must reach a definite state rather than
        // sitting in Connecting forever, which is what a consumer would see as a silent hang.
        try
        {
            capture.Connect(
                PipeWireTarget.Id(999_999),
                new() { PreferredFormats = [PixelFormat.Bgra] },
                TestContext.CancellationToken
            );
        }
        catch (Exception e) when (e is InvalidOperationException or PipeWireException)
        {
            return; // refusing outright is the cleanest answer
        }

        await Task.Delay(TimeSpan.FromMilliseconds(2000), TimeProvider.System, cts.Token);

        lock (states)
        {
            Assert.IsNotEmpty(states, "the stream never reported any state at all");
            Assert.AreNotEqual(
                PipeWireStreamState.Streaming,
                states[^1],
                "a stream targeting a nonexistent node must not claim to be streaming"
            );
        }

        Assert.AreEqual(
            0,
            Volatile.Read(ref frames),
            "frames arrived from a node that does not exist"
        );
    }

    [TestMethod]
    public async Task CapturingFromANodeThatDisappearsBeforeWeConnect_IsHandled()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-hc-gone",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry reg = session.Registry;

        // A patchbay holding a stale id and acting on it is the everyday version of this.
        PipeWireNode node = await reg.CreateVirtualSinkAsync(
            "Gone",
            new() { Name = "pwnet_hc_gone" },
            cts.Token
        );
        uint staleId = node.Id;
        await reg.DestroyAsync(staleId, cts.Token);
        await reg.WaitUntilAsync(g => g.GetNode(staleId) is null, cts.Token);

        await using var capture = new PipeWireAudioCapture(ctx, "pwnet-hc-gone-consumer");
        try
        {
            capture.Connect(
                PipeWireTarget.Id(staleId),
                cancellationToken: TestContext.CancellationToken
            );
            await Task.Delay(TimeSpan.FromMilliseconds(1500), TimeProvider.System, cts.Token); // must not hang, whatever it decides
        }
        catch (Exception e) when (e is InvalidOperationException or PipeWireException) { }
    }

    // ------------------------------------------------------------------ pressure
    [TestMethod]
    public async Task ManySimultaneousContexts_AllConnectAndAllReleaseTheirDescriptors()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        int fdsBefore = OpenFds();

        const int Count = 16;
        var contexts = new List<PipeWireContext>();
        var registries = new List<PipeWireRegistry>();
        try
        {
            for (int i = 0; i < Count; i++)
            {
                var ctx = new PipeWireContext(
                    string.Create(CultureInfo.InvariantCulture, $"pwnet-hc-many-{i}"),
                    ConsoleTestLoggerFactory.Instance
                );
                await ctx.StartAsync(cts.Token);
                contexts.Add(ctx);

                var reg = new PipeWireRegistry(ctx);
                await reg.ReadyAsync(cts.Token);
                registries.Add(reg);
            }

            // Each is a real connection with its own loop thread; all must see the same graph.
            foreach (PipeWireRegistry reg in registries)
            {
                Assert.IsNotEmpty(reg.Current.Nodes, "a connection came up blind");
            }
        }
        finally
        {
            foreach (PipeWireRegistry reg in registries)
            {
                await reg.DisposeAsync();
            }

            foreach (PipeWireContext ctx in contexts)
            {
                await ctx.DisposeAsync();
            }
        }

        Garbage.CollectAndFinalize();
        // Descriptors close on the loop threads after the contexts go; a beat for them to.
        await Task.Delay(TimeSpan.FromMilliseconds(300), TimeProvider.System, cts.Token);

        int fdsAfter = OpenFds();
        Assert.IsLessThanOrEqualTo(
            fdsBefore + 4,
            fdsAfter,
            string.Create(
                CultureInfo.InvariantCulture,
                $"{Count} connect/disconnect cycles leaked descriptors: {fdsBefore} -> {fdsAfter}"
            )
        );
    }

    [TestMethod]
    public async Task AStormOfCreatesAndRemoves_KeepsTheGraphAccurate()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-hc-storm",
            cts.Token
        );
        PipeWireRegistry reg = ctxSession.Registry;

        // Every serial this test creates, so what is asserted at the end is this test's residue
        // rather than the session's population. Serials, not ids: the daemon hands out the lowest
        // free id, so under this churn an id is recycled within moments and a check keyed on one
        // cannot tell our node from whatever took its place. A serial is never reused.
        var mine = new ConcurrentBag<ulong>();

        // Eight concurrent workers, each churning. The daemon reuses ids aggressively under this,
        // which is exactly the condition that breaks a cache keyed on them.
        //
        // Paced, because the session manager binds each new node and calls methods on it to
        // activate and link it. Destroying one the instant it appears puts those calls on an
        // object the daemon has already dropped, answered with ENOENT "unknown resource"; enough
        // of them and WirePlumber ends up no longer reading its core socket at all, which starves
        // every client that connects afterwards. The concurrency and the id reuse are the point
        // here and both survive the pause.
        Task[] workers =
        [
            .. Enumerable
                .Range(0, 8)
                .Select(w =>
                    Task.Run(
                        async () =>
                        {
                            for (int i = 0; i < 10; i++)
                            {
                                // Paced churn: creations spread over time rather than one burst.
                                await Task.Delay(
                                    TimeSpan.FromMilliseconds(25),
                                    TimeProvider.System,
                                    cts.Token
                                );

                                // No media.class. The session manager reads that as a routable endpoint and builds
                                // a session item for it, then tries to link it - and these nodes exist for a few
                                // milliseconds, so it never finds a target and every one of them ends as an
                                // aborted activation. Nothing here needs the node to be a sink.
                                PipeWireNode n = await reg.CreateVirtualSinkAsync(
                                    string.Create(CultureInfo.InvariantCulture, $"Storm {w}-{i}"),
                                    new()
                                    {
                                        Name = string.Create(
                                            CultureInfo.InvariantCulture,
                                            $"pwnet_hc_storm_{w}_{i}"
                                        ),
                                        Properties = new Dictionary<string, string>
                                        {
                                            ["media.class"] = "",
                                        },
                                    },
                                    cts.Token
                                );
                                Assert.IsNotNull(
                                    n.Serial,
                                    "a created node arrived without a serial"
                                );
                                mine.Add(n.Serial.Value);
                                Assert.IsNotNull(
                                    reg.Current.GetNode(n.Id),
                                    "a created node was not in the graph"
                                );
                                await reg.DestroyAsync(n.Id, cts.Token);
                            }
                        },
                        cts.Token
                    )
                ),
        ];

        await Task.WhenAll(workers);

        // Everything we made must be gone, decided by serial. The name check this used to do was
        // a stand-in for identity while ids were all there was: it could not tell a node of ours
        // from a session-manager node that had taken the same id, and it had to treat a nameless
        // node as possibly ours because properties can arrive after the global does. Neither
        // caveat survives a serial.
        _ = await reg.WaitUntilAsync(g => StillOurs(g, mine).Length == 0, cts.Token)
            .Within(TimeSpan.FromSeconds(10), cts.Token);

        ulong[] left = StillOurs(reg.Current, mine);

        Assert.IsEmpty(
            left,
            $"the storm left {left.Length} of its own nodes in the graph: {string.Join(", ", left)}"
        );
    }

    // ------------------------------------------------------------------ losing the daemon
    [TestMethod]
    public async Task BeingDisconnectedByTheDaemon_IsSurvivedAndObservable()
    {
        PwTools.Require();
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        const string AppName = "pwnet-hc-kicked";
        await using GraphSession session = await GraphSession.ConnectAsync(AppName, cts.Token);
        PipeWireContext ctx = session.Context;
        PipeWireRegistry reg = session.Registry;

        PipeWireNode node = await reg.CreateVirtualSinkAsync(
            "Doomed",
            new() { Name = "pwnet_hc_kicked_node" },
            cts.Token
        );
        Assert.IsNotNull(reg.Current.GetNode(node.Id));
        PipeWireClient us = reg.Current.Clients.Single(client =>
            client.ProcessId == Environment.ProcessId && client.ApplicationName == AppName
        );

        // An admin kicking us off, or the daemon restarting: the connection dies underneath a
        // perfectly healthy process. Nothing here may abort or hang.
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.ConnectionLost += (_, _) => lost.TrySetResult();
        await PwTools.DestroyAsync(us.Id, cts.Token);
        await lost
            .Task.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, cts.Token)
            .OrFail("the context never reported losing its connection");

        // Reads must keep working - the snapshot is immutable and independent of the connection.
        PipeWireGraphSnapshot lastKnown = reg.Current;
        Assert.IsNotNull(lastKnown, "the last snapshot must survive the connection dying");

        // Mutations must fail rather than appear to succeed against a dead connection, and they
        // must do it promptly. A deadline of its own is what makes that testable: given only the
        // test's budget, a request that hangs forever ends as a cancellation, and catching that
        // alongside the real refusals reports a hang as a pass. Silence is the outcome this test
        // exists to catch, so it has to be told apart from a refusal rather than share its handler.
        using var timer = new CancellationTokenSource(
            TimeSpan.FromSeconds(10),
            TimeProvider.System
        );
        using var prompt = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, timer.Token);

        long startedAt = TimeProvider.System.GetTimestamp();
        try
        {
            await reg.CreateVirtualSinkAsync(
                "After",
                new() { Name = "pwnet_hc_after" },
                prompt.Token
            );
            Assert.Fail("a create on a destroyed connection reported success");
        }
        catch (Exception ex)
            when (ex
                    is InvalidOperationException
                        or ObjectDisposedException
                        or TimeoutException
                        or PipeWireException
            )
        {
            // A definite refusal, which is the point.
        }
        catch (OperationCanceledException) when (!cts.IsCancellationRequested)
        {
            Assert.Fail(
                "a create on a destroyed connection was still outstanding after "
                    + string.Create(
                        CultureInfo.InvariantCulture,
                        $"{TimeProvider.System.GetElapsedTime(startedAt).TotalSeconds:F1}s rather than failing"
                    )
            );
        }
        // And disposal after the connection is gone must still be clean.
        await reg.DisposeAsync();
    }

    // ------------------------------------------------------------------ lifecycle order

    /// <summary>A small host-memory producer of this library's own, publishing, unrouted.</summary>
    private static async Task<PipeWireVideoOutput> StartSourceAsync(
        PipeWireContext ctx,
        string name,
        CancellationToken ct
    )
    {
        var output = new PipeWireVideoOutput(ctx, name, 64, 48, [PixelFormat.Bgra], 30)
        {
            FillFrame = buffer =>
            {
                buffer.Pixels.Fill(0x80);
                return true;
            },
        };
        output.Connect(options: new() { AutoConnect = false }, cancellationToken: ct);
        await output.WaitForNodeIdAsync(ct);
        return output;
    }

    /// <summary>The nodes this test made that are still in the graph, by serial.</summary>
    private static ulong[] StillOurs(PipeWireGraphSnapshot graph, ConcurrentBag<ulong> mine)
    {
        var ours = new HashSet<ulong>(mine);
        // ! Filtered or set above.
        return
        [
            .. graph
                .Nodes.Where(n => n.Serial is { } serial && ours.Contains(serial))
                .Select(n => n.Serial!.Value),
        ];
    }

    // ------------------------------------------------------------------ helpers
    private static int OpenFds() =>
        Directory
            .GetFileSystemEntries(
                string.Create(CultureInfo.InvariantCulture, $"/proc/{Environment.ProcessId}/fd")
            )
            .Length;
}
