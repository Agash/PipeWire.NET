using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// What every entry point does with an argument it cannot use, and with nothing to do.
/// </summary>
/// <remarks>
/// <para>
/// These need the runtime but not a daemon: every assertion here is refused before anything reaches
/// the graph. That is deliberate - a guard that only holds once connected is not a guard - and it
/// means the checks run in the no-daemon leg as well. The one exception carries its own category.
/// </para>
/// <para>
/// The value is in the refusal being the documented one. A method that throws
/// <c>NullReferenceException</c> where it promised <c>ArgumentNullException</c> is a contract break
/// that no happy-path test sees.
/// </para>
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[SupportedOSPlatform("linux")]
public sealed class SurfaceGuardTests : PipeWireTestBase
{
    /// <summary>Every stream refuses a null error message rather than dereferencing it.</summary>
    [TestMethod]
    public async Task SetError_RefusesANullMessage()
    {
        await using PipeWireContext ctx = Unstarted();

        await using var audioIn = new PipeWireAudioCapture(ctx, "pwnet_guard_ai");
        await using var audioOut = new PipeWireAudioOutput(ctx, "pwnet_guard_ao");
        await using var videoIn = new PipeWireVideoCapture(ctx, "pwnet_guard_vi");
        await using var videoOut = new PipeWireVideoOutput(ctx, "pwnet_guard_vo", 64, 64);

        // ! Refusing null is what is tested.
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            audioIn.SetError(-5, null!, TestContext.CancellationToken)
        );
        // ! Refusing null is what is tested.
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            audioOut.SetError(-5, null!, TestContext.CancellationToken)
        );
        // ! Refusing null is what is tested.
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            videoIn.SetError(-5, null!, TestContext.CancellationToken)
        );
        // ! Refusing null is what is tested.
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            videoOut.SetError(-5, null!, TestContext.CancellationToken)
        );
    }

    /// <summary>An unconnected stream reports no faults rather than throwing.</summary>
    /// <remarks>
    /// The fault properties are read from a host's own loop, including before anything is connected
    /// and after disposal, so they have to answer rather than fail.
    /// </remarks>
    [TestMethod]
    public async Task FaultProperties_AnswerBeforeConnectAndAfterDisposal()
    {
        await using PipeWireContext ctx = Unstarted();

        var output = new PipeWireAudioOutput(ctx, "pwnet_guard_faults");

        Assert.IsNull(output.LastProcessError);
        Assert.AreEqual(0, output.ProcessErrorCount);

        await output.DisposeAsync();

        Assert.IsNull(
            output.LastProcessError,
            "a disposed stream threw rather than reporting no fault"
        );
        Assert.AreEqual(0, output.ProcessErrorCount);
    }

    /// <summary>Both outputs refuse a null node, as both captures do.</summary>
    [TestMethod]
    public async Task Connect_RefusesANullNode()
    {
        await using PipeWireContext ctx = Unstarted();

        await using var audioOut = new PipeWireAudioOutput(ctx, "pwnet_guard_cao");
        await using var videoOut = new PipeWireVideoOutput(ctx, "pwnet_guard_cvo", 64, 64);
        await using var audioIn = new PipeWireAudioCapture(ctx, "pwnet_guard_cai");
        await using var videoIn = new PipeWireVideoCapture(ctx, "pwnet_guard_cvi");

        // ! Refusing null is what is tested.
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            audioOut.Connect(
                PipeWireTarget.Node(null!),
                cancellationToken: TestContext.CancellationToken
            )
        );
        // ! Refusing null is what is tested.
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            videoOut.Connect(
                PipeWireTarget.Node(null!),
                cancellationToken: TestContext.CancellationToken
            )
        );
        // ! Refusing null is what is tested.
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            audioIn.Connect(
                PipeWireTarget.Node(null!),
                cancellationToken: TestContext.CancellationToken
            )
        );
        // ! Refusing null is what is tested.
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            videoIn.Connect(
                PipeWireTarget.Node(null!),
                cancellationToken: TestContext.CancellationToken
            )
        );
    }

    /// <summary>Retagging a connection refuses null and does nothing with an empty set.</summary>
    /// <remarks>
    /// "Nothing to do" returning 0 rather than reaching the daemon is what keeps a caller's own
    /// no-op cheap; the count is the daemon's answer everywhere else.
    /// </remarks>
    [TestMethod]
    public async Task UpdateProperties_RefusesNullAndIgnoresAnEmptySet()
    {
        await using PipeWireContext ctx = Unstarted();

        // ! Refusing null is what is tested.
        Assert.ThrowsExactly<ArgumentNullException>(() => ctx.UpdateProperties(null!));

        Assert.AreEqual(
            0,
            ctx.UpdateProperties(new Dictionary<string, string>()),
            "an empty set reported a change"
        );
    }

    /// <summary>An exported node can raise an xrun, and stops being able to once disposed.</summary>
    /// <remarks>
    /// The graph installs the callbacks when the node is exported, not when it is first scheduled,
    /// so a node that has never run a cycle can still report one. After disposal the table is gone
    /// and the answer is <see langword="false"/> rather than a call through freed memory - a report
    /// from a teardown path is legal, so refusing it has to be a return value, not a throw.
    /// </remarks>
    [TestMethod]
    [TestCategory("RequiresDaemon")]
    public async Task ReportXrun_AnswersWhileExportedAndRefusesAfterDisposal()
    {
        await using PipeWireContext ctx = Unstarted();

        await ctx.StartAsync(TestContext.CancellationToken).ConfigureAwait(false);

        var node = new PipeWireNodeProvider(
            ctx,
            "pwnet_guard_xrun",
            PipeWireExportedFormat.AudioF32(48000, 1)
        );
        await node.PublishAsync(TestContext.CancellationToken);

        Assert.IsTrue(
            node.ReportXrun(TimeSpan.FromMilliseconds(1), TimeSpan.FromMicroseconds(100)),
            "an exported node could not report an xrun to the graph that scheduled it"
        );

        await node.DisposeAsync();

        Assert.IsFalse(
            node.ReportXrun(TimeSpan.FromMilliseconds(1), TimeSpan.FromMicroseconds(100)),
            "a disposed node called through a callback table it no longer owns"
        );
    }

    /// <summary>Every member of every stream answers on an instance that was never connected.</summary>
    /// <remarks>
    /// <para>
    /// A stream is constructed long before it is connected, and hosts read these from a settings
    /// page or a status panel that is up the whole time. A reading then means "nothing yet". An order
    /// has nowhere to go and says so with <see cref="InvalidOperationException"/>.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task EveryStreamMember_AnswersBeforeConnect()
    {
        await using PipeWireContext ctx = Unstarted();

        var latency = new PipeWireLatency(
            SpaDirection.Output,
            MinSamples: 48000,
            MaxSamples: 48000,
            MaxTime: Ns.Time(10_000_000)
        );
        var retag = new Dictionary<string, string> { ["media.name"] = "guarded" };

        await using var audioIn = new PipeWireAudioCapture(ctx, "pwnet_guard_sai");
        Shared(
            audioIn.NodeId,
            audioIn.LastProcessError,
            audioIn.ProcessErrorCount,
            audioIn.IsDriving,
            audioIn.Queue,
            audioIn.IsLazy,
            audioIn.GraphClock,
            audioIn.RateMatch,
            audioIn.Controls,
            audioIn.GetControl(SpaProp.Volume)
        );
        audioIn.TriggerCycle();
        audioIn.DriveInterval = TimeSpan.FromMilliseconds(10);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            audioIn.SetError(-5, "no stream", TestContext.CancellationToken)
        );
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            audioIn.TrySetRate(1.0, TestContext.CancellationToken)
        );
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            audioIn.AnnounceLatency(latency, cancellationToken: TestContext.CancellationToken)
        );
        Assert.ThrowsExactly<InvalidOperationException>(() => audioIn.UpdateProperties(retag));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            audioIn.SetControl(SpaProp.Volume, [1f], TestContext.CancellationToken)
        );
        await Refuses(() => audioIn.RunCycleAsync(TestContext.CancellationToken));
        await Refuses(() => audioIn.WaitForStreamingAsync(TestContext.CancellationToken));
        await Refuses(() => audioIn.WaitForNodeIdAsync(TestContext.CancellationToken));

        await using var audioOut = new PipeWireAudioOutput(ctx, "pwnet_guard_sao");
        Shared(
            audioOut.NodeId,
            audioOut.LastProcessError,
            audioOut.ProcessErrorCount,
            audioOut.IsDriving,
            audioOut.Queue,
            audioOut.IsLazy,
            audioOut.GraphClock,
            audioOut.RateMatch,
            audioOut.Controls,
            audioOut.GetControl(SpaProp.Volume)
        );
        audioOut.TriggerCycle();
        audioOut.DriveInterval = TimeSpan.FromMilliseconds(10);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            audioOut.SetError(-5, "no stream", TestContext.CancellationToken)
        );
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            audioOut.TrySetRate(1.0, TestContext.CancellationToken)
        );
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            audioOut.AnnounceLatency(latency, cancellationToken: TestContext.CancellationToken)
        );
        Assert.ThrowsExactly<InvalidOperationException>(() => audioOut.UpdateProperties(retag));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            audioOut.SetControl(SpaProp.Volume, [1f], TestContext.CancellationToken)
        );
        await Refuses(() => audioOut.RunCycleAsync(TestContext.CancellationToken));
        await Refuses(() => audioOut.DrainAsync(TestContext.CancellationToken));
        await Refuses(() => audioOut.WaitForStreamingAsync(TestContext.CancellationToken));
        await Refuses(() => audioOut.WaitForNodeIdAsync(TestContext.CancellationToken));

        await using var videoIn = new PipeWireVideoCapture(ctx, "pwnet_guard_svi");
        Shared(
            videoIn.NodeId,
            videoIn.LastProcessError,
            videoIn.ProcessErrorCount,
            videoIn.IsDriving,
            videoIn.Queue,
            videoIn.IsLazy,
            videoIn.GraphClock,
            videoIn.RateMatch,
            videoIn.Controls,
            videoIn.GetControl(SpaProp.Volume)
        );
        videoIn.TriggerCycle();
        videoIn.DriveInterval = TimeSpan.FromMilliseconds(10);
        Assert.IsFalse(videoIn.TryGetLatestFrame(out _));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            videoIn.SetError(-5, "no stream", TestContext.CancellationToken)
        );
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            videoIn.TrySetRate(1.0, TestContext.CancellationToken)
        );
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            videoIn.AnnounceLatency(latency, cancellationToken: TestContext.CancellationToken)
        );
        Assert.ThrowsExactly<InvalidOperationException>(() => videoIn.UpdateProperties(retag));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            videoIn.RequestFormat([PixelFormat.Bgrx], 64, 64)
        );
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            videoIn.SetControl(SpaProp.Volume, [1f], TestContext.CancellationToken)
        );
        await Refuses(() => videoIn.RunCycleAsync(TestContext.CancellationToken));
        await Refuses(() => videoIn.WaitForStreamingAsync(TestContext.CancellationToken));
        await Refuses(() => videoIn.WaitForNodeIdAsync(TestContext.CancellationToken));

        await using var videoOut = new PipeWireVideoOutput(ctx, "pwnet_guard_svo", 64, 64);
        Shared(
            videoOut.NodeId,
            videoOut.LastProcessError,
            videoOut.ProcessErrorCount,
            videoOut.IsDriving,
            videoOut.Queue,
            videoOut.IsLazy,
            videoOut.GraphClock,
            videoOut.RateMatch,
            videoOut.Controls,
            videoOut.GetControl(SpaProp.Volume)
        );
        videoOut.TriggerCycle();
        videoOut.DriveInterval = TimeSpan.FromMilliseconds(10);
        Assert.IsFalse(videoOut.TryBeginFrame(out _));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            videoOut.SetError(-5, "no stream", TestContext.CancellationToken)
        );
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            videoOut.TrySetRate(1.0, TestContext.CancellationToken)
        );
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            videoOut.AnnounceLatency(latency, cancellationToken: TestContext.CancellationToken)
        );
        Assert.ThrowsExactly<InvalidOperationException>(() => videoOut.UpdateProperties(retag));
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            videoOut.RequestFormat([PixelFormat.Bgrx], 64, 64)
        );
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            videoOut.SetControl(SpaProp.Volume, [1f], TestContext.CancellationToken)
        );
        await Refuses(() => videoOut.RunCycleAsync(TestContext.CancellationToken));
        await Refuses(() => videoOut.DrainAsync(TestContext.CancellationToken));
        await Refuses(() => videoOut.WaitForStreamingAsync(TestContext.CancellationToken));
        await Refuses(() => videoOut.WaitForNodeIdAsync(TestContext.CancellationToken));

        static void Shared(
            uint? nodeId,
            Exception? lastError,
            long errorCount,
            bool driving,
            PipeWireStreamQueue? queue,
            bool lazy,
            PipeWireGraphClock? clock,
            PipeWireRateMatch? rateMatch,
            ImmutableArray<PipeWireStreamControl> controls,
            PipeWireStreamControl? control
        )
        {
            Assert.IsNull(nodeId, "an unconnected stream claimed a node id");
            Assert.IsNull(lastError);
            Assert.AreEqual(0, errorCount);
            Assert.IsFalse(driving, "an unconnected stream claimed to drive the graph");
            Assert.IsNull(queue);
            Assert.IsFalse(lazy);
            Assert.IsNull(clock);
            Assert.IsNull(rateMatch);
            Assert.IsTrue(controls.IsEmpty);
            Assert.IsNull(control);
        }

        static Task Refuses(Func<Task> call) =>
            Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await call());
    }

    /// <summary>A filter refuses everything that needs a connection until it has one.</summary>
    /// <remarks>
    /// The split matters: a reading answers "nothing yet", an order refuses. Both come off the same
    /// <c>_connected</c> flag, so the pair is what proves the flag is actually consulted rather than
    /// the call reaching a handle that is not there.
    /// </remarks>
    [TestMethod]
    [TestCategory("RequiresDaemon")]
    public async Task AFilter_RefusesOrdersBeforeItIsConnected()
    {
        await using PipeWireContext ctx = Unstarted();

        // A filter is built on the context's loop, so an unstarted context has nothing to build on.
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            new PipeWireFilter(ctx, "pwnet_guard_too_early")
        );

        await ctx.StartAsync(TestContext.CancellationToken).ConfigureAwait(false);

        await using var filter = new PipeWireFilter(ctx, "pwnet_guard_filter");

        Assert.IsNull(filter.NodeId, "an unconnected filter claimed a node id");
        Assert.IsFalse(filter.IsDriving, "an unconnected filter claimed to drive the graph");
        Assert.AreEqual(PipeWireFilterState.Unconnected, filter.State);
        Assert.IsNull(filter.LastProcessError);
        Assert.AreEqual(0, filter.ProcessErrorCount);
        Assert.IsEmpty(filter.Ports);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            filter.WaitForStreamingAsync(TestContext.CancellationToken)
        );
        filter.TriggerCycle();
        Assert.ThrowsExactly<InvalidOperationException>(() => filter.SetError(-5, "not connected"));
        Assert.ThrowsExactly<InvalidOperationException>(() => filter.SetActive(active: true));
        // ! Refusing null is what is tested.
        Assert.ThrowsExactly<ArgumentNullException>(() => filter.SetError(-5, null!));
    }

    /// <summary>The context refuses what it cannot do while it is not connected.</summary>
    [TestMethod]
    public async Task AContext_RefusesConnectionWorkBeforeItStarts()
    {
        PipeWireContext ctx = Unstarted();

        Assert.IsFalse(ctx.IsOnLoopThread, "an unstarted context claimed to be on its own loop");

        Assert.ThrowsExactly<InvalidOperationException>(
            () =>
                ctx.UpdateProperties(new Dictionary<string, string> { ["application.name"] = "x" }),
            "an unconnected context sent properties nowhere and said nothing"
        );

        await ctx.DisposeAsync();
        await ctx.DisposeAsync();

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            async () => await ctx.StartAsync(TestContext.CancellationToken),
            "a disposed context was started again"
        );
    }

    /// <summary>The dmabuf entry points refuse what they cannot negotiate, and leave no residue.</summary>
    /// <remarks>
    /// <para>
    /// The sync forms set explicit-sync mode before delegating, so a refusal partway has to put it
    /// back. If it does not, the next connect on the same instance silently negotiates sync
    /// timelines nobody asked for, and every buffer is then declined at allocation - far from the
    /// call that actually went wrong.
    /// </para>
    /// <para>
    /// The stamp guard is the other half: buffer indices come back from handlers, and an index
    /// outside the pool would write past the array that tracks pending points.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task TheDmaBufEntryPoints_RefuseBadOffersAndLeaveNoResidue()
    {
        await using PipeWireContext ctx = Unstarted();

        await using var output = new PipeWireVideoOutput(ctx, "pwnet_guard_dmabuf", 64, 64);
        var memory = new TestAllocator(_ => null);

        Assert.ThrowsExactly<ArgumentException>(
            () =>
                output.ConnectDmaBufWithoutDevice(
                    memory,
                    [],
                    cancellationToken: TestContext.CancellationToken
                ),
            "a dmabuf connect with no modifiers was allowed to negotiate"
        );

        Assert.ThrowsExactly<ArgumentException>(() =>
            output.ConnectDmaBuf(memory, [], cancellationToken: TestContext.CancellationToken)
        );

        // The same refusal reached through the sync form, which has state to unwind on the way out.
        //
        // Which refusal comes first depends on the machine: explicit sync needs a DRM render node
        // to create syncobj timelines, and a host without one is told that before the offers are
        // ever looked at. Both are correct refusals of the same call, and asserting only the second
        // would fail on every runner that has no GPU.
        if (DrmSyncobj.IsAvailable)
        {
            Assert.ThrowsExactly<ArgumentException>(() =>
                output.ConnectDmaBufWithoutDevice(
                    memory,
                    [],
                    explicitSync: true,
                    TestContext.CancellationToken
                )
            );

            Assert.ThrowsExactly<ArgumentException>(() =>
                output.ConnectDmaBuf(memory, [], explicitSync: true, TestContext.CancellationToken)
            );
        }
        else
        {
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                output.ConnectDmaBufWithoutDevice(
                    memory,
                    [],
                    explicitSync: true,
                    TestContext.CancellationToken
                )
            );

            Assert.ThrowsExactly<InvalidOperationException>(() =>
                output.ConnectDmaBuf(memory, [], explicitSync: true, TestContext.CancellationToken)
            );
        }

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => output.StampSyncPoints(-1, 1, 2));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => output.StampSyncPoints(4096, 1, 2));

        // A stamp inside the pool is accepted even before a buffer exists: the point is taken by
        // the next publish of that buffer, whenever the pool is built.
        output.StampSyncPoints(0, 1, 2);
    }

    /// <summary>A stream that is already connected refuses a second connect rather than leaking the first.</summary>
    /// <remarks>
    /// Each of these owns a native stream, and a second connect over the top would drop the handle
    /// the daemon still holds. Refusing is what makes the double call a caller bug rather than a
    /// leak that only shows up as an orphaned node in the graph.
    /// </remarks>
    [TestMethod]
    [TestCategory("RequiresDaemon")]
    public async Task AConnectedStream_RefusesASecondConnect()
    {
        await using PipeWireContext ctx = Unstarted();
        await ctx.StartAsync(TestContext.CancellationToken).ConfigureAwait(false);

        await using var videoOut = new PipeWireVideoOutput(ctx, "pwnet_guard_twice_vo", 64, 64);
        videoOut.FillFrame = buffer =>
        {
            buffer.Pixels.Clear();
            return true;
        };
        videoOut.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            videoOut.Connect(
                options: new() { AutoConnect = false },
                cancellationToken: TestContext.CancellationToken
            )
        );
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            videoOut.ConnectDmaBufWithoutDevice(
                new TestAllocator(_ => null),
                [0L],
                cancellationToken: TestContext.CancellationToken
            )
        );

        await using var audioOut = new PipeWireAudioOutput(ctx, "pwnet_guard_twice_ao");
        audioOut.FillSamples = buffer =>
        {
            buffer.Samples.Clear();
            return buffer.Samples.Length;
        };
        audioOut.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            audioOut.Connect(
                options: new() { AutoConnect = false },
                cancellationToken: TestContext.CancellationToken
            )
        );

        await using var audioIn = new PipeWireAudioCapture(ctx, "pwnet_guard_twice_ai");
        audioIn.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            audioIn.Connect(
                options: new() { AutoConnect = false },
                cancellationToken: TestContext.CancellationToken
            )
        );

        await using var videoIn = new PipeWireVideoCapture(ctx, "pwnet_guard_twice_vi");
        videoIn.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            videoIn.Connect(
                options: new() { AutoConnect = false },
                cancellationToken: TestContext.CancellationToken
            )
        );
    }

    /// <summary>Metadata refuses a NUL in any field rather than writing a truncated one.</summary>
    /// <remarks>
    /// <para>
    /// The daemon reads these as C strings, so a NUL inside one does not fail: it silently ends the
    /// value there, and the rest lands as whatever the next field happens to be. Refusing locally is
    /// the only place that can be caught.
    /// </para>
    /// <para>
    /// Against a store this test serves itself, not the daemon's `settings`. Writing a key into a
    /// store the session manager shares is not a test's business - it is live configuration that
    /// other clients act on - and serving one costs a single call.
    /// </para>
    /// </remarks>
    [TestMethod]
    [TestCategory("RequiresDaemon")]
    public async Task AMetadataWrite_RefusesANulInAnyField()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30), TimeProvider.System);

        // Two connections, because a store cannot be bound through the connection that serves it -
        // the daemon would wait on an answer from a client that has stopped reading. That refusal
        // is the library's own, and it is what this shape exists to respect.
        await using PipeWireContext serverCtx = Unstarted();
        await serverCtx.StartAsync(cts.Token).ConfigureAwait(false);

        await using GraphSession readerSession = await GraphSession.ConnectAsync(
            "pwnet-guards-reader",
            cts.Token
        );
        PipeWireRegistry reg = readerSession.Registry;

        string storeName = string.Create(
            CultureInfo.InvariantCulture,
            $"pwnet-guard-store-{Environment.ProcessId}-{Random.Shared.Next():x}"
        );

        await using var provider = new PipeWireMetadataProvider(serverCtx, storeName, export: true);

        await provider.PublishAsync(cts.Token);

        PipeWireMetadataProxy? store = await reg.BindMetadataWhenPresentAsync(
            storeName,
            TimeSpan.FromSeconds(4),
            cts.Token
        );

        if (store is null)
        {
            Assert.Inconclusive("the exported store never came back through the registry.");
        }

        await using (store)
        {
            await store.ReadyAsync(cts.Token);

            await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
                await store.SetAsync("pwnet\0key", "v", type: null, cancellationToken: cts.Token)
            );

            await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
                await store.SetAsync("pwnet.key", "v\0v", type: null, cancellationToken: cts.Token)
            );

            await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
                await store.SetAsync("pwnet.key", "v", "t\0t", cancellationToken: cts.Token)
            );

            // A key the store does not have reads as absent rather than as a default.
            Assert.IsNull(store.Get("pwnet.no.such.key"));

            // The write path, safe now that the store is ours: a value that is not a number reads
            // back as itself, and the typed readers answer null rather than zero for it, because
            // zero is a rate a caller would act on.
            await store.SetAsync("clock.rate", "banana", type: null, cancellationToken: cts.Token);

            _ = await store
                .UntilEntry("clock.rate", v => v is not null)
                .Within(TimeSpan.FromSeconds(5), cts.Token);

            Assert.AreEqual("banana", store.Get("clock.rate"), "the write never came back");
            Assert.IsNull(
                new PipeWireClockSettings(store).Rate,
                "a value that is not a number was read as one"
            );

            // Clearing a key removes it rather than leaving an empty string behind.
            await store.SetAsync(
                "clock.rate",
                value: null,
                type: null,
                cancellationToken: cts.Token
            );

            _ = await store
                .UntilEntry("clock.rate", v => v is null)
                .Within(TimeSpan.FromSeconds(5), cts.Token);

            Assert.IsNull(store.Get("clock.rate"), "a cleared key was left in the store");
        }
    }

    private static PipeWireContext Unstarted() =>
        new("pwnet-guards", ConsoleTestLoggerFactory.Instance);
}
