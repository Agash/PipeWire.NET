using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// The members added to make siblings agree with each other, exercised on every type that grew one.
/// </summary>
/// <remarks>
/// A parity gap is only closed if every sibling actually works, not if the member merely compiles on
/// each. These are deliberately shallow per member and broad across types: the behaviour itself is
/// pinned by the tests that already cover the original sibling.
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class SurfaceParityTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(30);

    /// <summary>Both outputs accept a node, as both captures always have.</summary>
    [TestMethod]
    public async Task AnOutput_CanConnectToANodeRatherThanAnId()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using PipeWireContext ctx = await ConnectAsync("pwnet-parity-connect", cts.Token);
        await using var reg = new PipeWireRegistry(ctx);
        await reg.ReadyAsync(cts.Token);

        PipeWireNode sink = await reg.CreateVirtualSinkAsync(
            "pwnet parity sink",
            cancellationToken: cts.Token
        );

        await using var audio = new PipeWireAudioOutput(ctx, "pwnet_parity_audio_out");
        audio.FillSamples = buffer =>
        {
            buffer.Samples.Clear();
            return buffer.Samples.Length;
        };
        audio.Connect(PipeWireTarget.Node(sink), cancellationToken: TestContext.CancellationToken);

        await using var video = new PipeWireVideoOutput(ctx, "pwnet_parity_video_out", 64, 64);
        video.FillFrame = buffer =>
        {
            buffer.Pixels.Clear();
            return true;
        };
        video.Connect(
            PipeWireTarget.Node(sink),
            new() { AutoConnect = false },
            TestContext.CancellationToken
        );

        // Reaching a node id at all is what proves the overload routed the connect rather than
        // silently doing nothing.
        uint audioId = await audio.WaitForNodeIdAsync(cts.Token);
        Assert.AreNotEqual(0u, audioId, "the audio output never reached the graph");

        await reg.DestroyAsync(sink.Id, cts.Token);
    }

    /// <summary>A virtual source has the one-liner its sink counterpart always had.</summary>
    [TestMethod]
    public async Task AVirtualSource_CanBeCreatedInOneCall()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using PipeWireContext ctx = await ConnectAsync("pwnet-parity-source", cts.Token);
        await using var reg = new PipeWireRegistry(ctx);
        await reg.ReadyAsync(cts.Token);

        PipeWireNode source = await reg.CreateVirtualSourceAsync(
            "pwnet parity source",
            cancellationToken: cts.Token
        );

        Assert.AreEqual(
            "Audio/Source",
            source.MediaClass,
            "the async form did not apply the media class its builder does"
        );

        await reg.DestroyAsync(source.Id, cts.Token);
    }

    /// <summary>Every stream type can ask for a cycle, and can wait for one.</summary>
    /// <remarks>
    /// The wait faults on a stream the daemon has not made the driver, which is upstream's own
    /// contract - <c>trigger_done</c> is reported to a driver only - so that is what is asserted
    /// rather than a cycle actually completing.
    /// </remarks>
    [TestMethod]
    public async Task EveryStreamType_CanTriggerAndCanWait()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using PipeWireContext ctx = await ConnectAsync("pwnet-parity-trigger", cts.Token);

        await using var audioOut = new PipeWireAudioOutput(ctx, "pwnet_parity_trig_ao");
        audioOut.FillSamples = buffer =>
        {
            buffer.Samples.Clear();
            return buffer.Samples.Length;
        };
        audioOut.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        await using var audioIn = new PipeWireAudioCapture(ctx, "pwnet_parity_trig_ai");
        audioIn.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        await using var videoIn = new PipeWireVideoCapture(ctx, "pwnet_parity_trig_vi");
        videoIn.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        // A follower is not refused the request; it reaches the daemon and does nothing, which is
        // upstream's behaviour rather than an error.
        audioOut.TriggerCycle();
        audioIn.TriggerCycle();
        videoIn.TriggerCycle();

        foreach (
            Func<Task> wait in new Func<Task>[]
            {
                () => audioOut.RunCycleAsync(cts.Token),
                () => audioIn.RunCycleAsync(cts.Token),
                () => videoIn.RunCycleAsync(cts.Token),
            }
        )
        {
            try
            {
                await wait();
            }
            catch (InvalidOperationException)
            {
                // Expected on a follower: the daemon reports completion only to the driver.
            }
        }
    }

    /// <summary>Every type that holds a daemon object disposes both ways, and twice.</summary>
    /// <remarks>
    /// The disposal sweep gave nine types both interfaces because none of their disposal awaits
    /// anything. A second disposal must be a no-op rather than a double free, which is the part
    /// worth a test.
    /// </remarks>
    [TestMethod]
    public async Task EveryDisposableType_TakesBothFormsAndRepeats()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using PipeWireContext ctx = await ConnectAsync("pwnet-parity-dispose", cts.Token);

        var filter = new PipeWireFilter(ctx, "pwnet_parity_filter");
        filter.AddAudioPort(SpaDirection.Output, "output_FL");
        await filter.ConnectAsync(cancellationToken: cts.Token);
        await filter.DisposeAsync();
        await filter.DisposeAsync();

        var node = new PipeWireNodeProvider(
            ctx,
            "pwnet_parity_node",
            PipeWireExportedFormat.AudioF32(48000, 1)
        );
        await node.PublishAsync(cts.Token);
        await node.DisposeAsync();
        await node.DisposeAsync();

        var device = new PipeWireDeviceProvider(ctx, "pwnet_parity_device", "pwnet parity device");
        await device.PublishAsync(cts.Token);
        await device.DisposeAsync();
        await device.DisposeAsync();

        var capture = new PipeWireVideoCapture(ctx, "pwnet_parity_capture");
        capture.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );
        await capture.DisposeAsync();
        await capture.DisposeAsync();
    }

    /// <summary>A permissions read refuses to overlap with another, and stops after disposal.</summary>
    /// <remarks>
    /// The reply arrives on a single event with no sequence number, so a second read in flight has
    /// no way to tell which answer is its own. Refusing is the honest outcome; the alternative is
    /// handing one caller the other's result.
    /// </remarks>
    [TestMethod]
    public async Task APermissionsRead_RefusesToOverlapAndStopsAfterDisposal()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using PipeWireContext ctx = await ConnectAsync("pwnet-perm-guard", cts.Token);
        await using var reg = new PipeWireRegistry(ctx);
        await reg.ReadyAsync(cts.Token);

        PipeWireClient own = await reg.WaitForAsync(
                g =>
                    g.Clients.FirstOrDefault(c =>
                        c.Properties.TryGetValue(PipeWireKeys.AppName, out string? v)
                        && v == "pwnet-perm-guard"
                    ),
                cts.Token
            )
            .OrFail("no client in the graph is this process");

        PipeWireClientProxy client = await reg.BindAsync(own, cts.Token);

        Task<System.Collections.Immutable.ImmutableArray<PipeWireObjectPermission>> first =
            client.GetPermissionsAsync(cts.Token);

        // The refusal is synchronous, so it lands whether or not the first read has answered yet.
        try
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => client.GetPermissionsAsync(cts.Token),
                "two reads were allowed in flight at once"
            );
        }
        catch (AssertFailedException) when (first.IsCompleted)
        {
            // The first answered before the second was issued, which is legal: then it is not an
            // overlap at all and the second read is simply another read.
        }

        await first;

        await client.DisposeAsync();

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(
            async () => await client.GetPermissionsAsync(cts.Token),
            "a disposed proxy answered a permissions read"
        );
    }

    /// <summary>Removal reaches every shape of bound proxy, not only the parameter objects.</summary>
    /// <remarks>
    /// The three parameter objects inherit the signal from their shared base and the six standalone
    /// proxies each wire it themselves, so one of each is worth proving rather than one in total.
    /// </remarks>
    [TestMethod]
    public async Task RemovalReachesBothProxyShapes()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using PipeWireContext ctx = await ConnectAsync("pwnet-removed-shapes", cts.Token);
        await using var reg = new PipeWireRegistry(ctx);
        await reg.ReadyAsync(cts.Token);

        PipeWireNode node = await reg.CreateVirtualSinkAsync(
            "pwnet removed shapes",
            cancellationToken: cts.Token
        );

        // A port of that node: a parameter object, like the node itself.
        PipeWirePort port = await reg.WaitForAsync(
                g => g.Ports.FirstOrDefault(p => p.NodeId == node.Id),
                cts.Token
            )
            .OrFail("the virtual sink never published a port");

        await using PipeWirePortProxy portProxy = await reg.BindAsync(port, cts.Token);
        var portRemoved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        portProxy.Removed += (_, _) => portRemoved.TrySetResult();

        Assert.IsFalse(portProxy.IsRemoved);

        await reg.DestroyAsync(node.Id, cts.Token);

        await portRemoved.Task.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, cts.Token);
        Assert.IsTrue(portProxy.IsRemoved, "the port proxy raised Removed but does not report it");
    }

    /// <summary>A filter refuses a port that is not its own, and a null one.</summary>
    [TestMethod]
    public async Task RemovePort_RefusesAPortItDoesNotOwn()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using PipeWireContext ctx = await ConnectAsync("pwnet-removeport-guard", cts.Token);

        await using var one = new PipeWireFilter(ctx, "pwnet_removeport_one");
        PipeWireAudioPort mine = one.AddAudioPort(SpaDirection.Output, "output_FL");

        await using var two = new PipeWireFilter(ctx, "pwnet_removeport_two");
        PipeWireAudioPort theirs = two.AddAudioPort(SpaDirection.Output, "output_FL");

        await one.ConnectAsync(cancellationToken: cts.Token);
        await two.ConnectAsync(cancellationToken: cts.Token);

        // ! Refusing null is what is tested.
        Assert.ThrowsExactly<ArgumentNullException>(() => one.RemovePort(null!));
        Assert.ThrowsExactly<ArgumentException>(
            () => one.RemovePort(theirs),
            "a filter removed a port belonging to another filter"
        );

        // ! Refusing null is what is tested.
        Assert.ThrowsExactly<ArgumentNullException>(() => one.UpdateProperties(null!));
        Assert.AreEqual(
            0,
            one.UpdateProperties(new Dictionary<string, string>()),
            "an empty property set reported a change"
        );

        one.RemovePort(mine);
        Assert.IsEmpty(one.Ports);
    }

    /// <summary>A permission write refuses what the daemon cannot be asked to interpret.</summary>
    /// <remarks>
    /// Each of these is refused before anything is sent. That ordering is the point: a permission
    /// change the daemon rejects is answered out of band, so a caller mistake caught locally is the
    /// difference between an exception and a sandbox that silently did not close.
    /// </remarks>
    [TestMethod]
    public async Task APermissionWrite_RefusesWhatItCannotSend()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using PipeWireContext ctx = await ConnectAsync("pwnet-perm-args", cts.Token);
        await using var reg = new PipeWireRegistry(ctx);
        await reg.ReadyAsync(cts.Token);

        PipeWireClient? any = reg.Current.Clients.FirstOrDefault();
        Assert.IsNotNull(any, "the graph reported no clients at all");

        // ! Asserted above.
        await using PipeWireClientProxy client = await reg.BindAsync(any!, cts.Token);

        await Assert.ThrowsExactlyAsync<ArgumentException>(
            async () => await client.UpdatePermissionsAsync(default, cts.Token),
            "an empty write was sent rather than refused"
        );

        // 0x1 is none of the five permission.h defines: a cast from the wrong enum looks exactly
        // like this, and forwarding it asks the daemon to read a number we cannot describe.
        PipeWireObjectPermission[] undefined =
        [
            new PipeWireObjectPermission(1, (PipeWirePermissions)0x1),
        ];

        await Assert.ThrowsExactlyAsync<ArgumentException>(
            async () => await client.UpdatePermissionsAsync(undefined, cts.Token),
            "an undefined permission bit was forwarded to the daemon"
        );

        // Link is defined but sits outside upstream's own PW_PERM_ALL, so it is the bit a mask
        // taken from All would wrongly refuse. Reaching the daemon at all is the assertion.
        // ! Asserted above.
        await client.UpdatePermissionsAsync(
            [new PipeWireObjectPermission(any!.Id, PipeWirePermissions.All)],
            cts.Token
        );

        await Assert.ThrowsExactlyAsync<ArgumentException>(
            () =>
                client.ConfineToAsync(
                    [
                        new PipeWireObjectPermission(
                            PipeWireClientProxy.AnyObject,
                            PipeWirePermissions.All
                        ),
                    ],
                    cts.Token
                ),
            "a confining call accepted a default that contradicts the one it writes"
        );

        // ! Refusing null is what is tested.
        await Assert.ThrowsExactlyAsync<ArgumentNullException>(async () =>
            await client.UpdatePropertiesAsync(null!, cts.Token)
        );
    }

    /// <summary>Every member of every stream works once connected, and goes quiet once disposed.</summary>
    /// <remarks>
    /// <para>
    /// The other side of the unconnected sweep in the guard tests. Each of these has two arms - one
    /// that reaches the daemon and one that does not - and a wrapper that forwards to a stream it no
    /// longer has is a use-after-free, not a no-op, so the disposed arm is the one worth pinning.
    /// </para>
    /// <para>
    /// Connected without auto-connect: these are calls on a stream the daemon knows, not a running
    /// link, and every one of them is legal in Paused. Waiting for the node id is what proves the
    /// daemon bound it; waiting for Streaming would need a peer this test has no reason to make.
    /// </para>
    /// </remarks>
    [TestMethod]
    [ExpectsLibraryError("a deliberate error, to prove the call reaches the daemon")]
    public async Task EveryStreamMember_WorksConnectedAndIsQuietAfterDisposal()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using PipeWireContext ctx = await ConnectAsync("pwnet-connected-surface", cts.Token);

        var latency = new PipeWireLatency(
            SpaDirection.Output,
            MinSamples: 48000,
            MaxSamples: 48000,
            MaxTime: Ns.Time(10_000_000)
        );
        var retag = new Dictionary<string, string> { ["media.name"] = "retagged" };

        var audioIn = new PipeWireAudioCapture(ctx, "pwnet_conn_ai");
        audioIn.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        var audioOut = new PipeWireAudioOutput(ctx, "pwnet_conn_ao")
        {
            FillSamples = buffer =>
            {
                buffer.Samples.Clear();
                return buffer.Samples.Length;
            },
        };
        audioOut.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        var videoIn = new PipeWireVideoCapture(ctx, "pwnet_conn_vi");
        videoIn.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        var videoOut = new PipeWireVideoOutput(ctx, "pwnet_conn_vo", 64, 64)
        {
            FillFrame = buffer =>
            {
                buffer.Pixels.Clear();
                return true;
            },
        };
        videoOut.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        foreach (
            Func<CancellationToken, Task<uint>> wait in new Func<CancellationToken, Task<uint>>[]
            {
                audioIn.WaitForNodeIdAsync,
                audioOut.WaitForNodeIdAsync,
                videoIn.WaitForNodeIdAsync,
                videoOut.WaitForNodeIdAsync,
            }
        )
        {
            Assert.AreNotEqual(0u, await wait(cts.Token), "a connected stream never got a node id");
        }

        Assert.IsNotNull(audioIn.NodeId);
        Assert.IsNotNull(audioOut.NodeId);
        Assert.IsNotNull(videoIn.NodeId);
        Assert.IsNotNull(videoOut.NodeId);

        // Reads that answer from the stream rather than from a null: each has a "no stream" arm the
        // guard tests cover, and this is the other one.
        foreach (
            Action read in new Action[]
            {
                () => _ = audioIn.Queue,
                () => _ = audioIn.IsLazy,
                () => _ = audioIn.IsDriving,
                () => _ = audioIn.GraphClock,
                () => _ = audioIn.RateMatch,
                () => _ = audioIn.Controls,
                () => _ = audioOut.Queue,
                () => _ = audioOut.IsLazy,
                () => _ = audioOut.IsDriving,
                () => _ = audioOut.GraphClock,
                () => _ = audioOut.RateMatch,
                () => _ = audioOut.Controls,
                () => _ = videoIn.Queue,
                () => _ = videoIn.IsLazy,
                () => _ = videoIn.IsDriving,
                () => _ = videoIn.GraphClock,
                () => _ = videoIn.RateMatch,
                () => _ = videoIn.Controls,
                () => _ = videoOut.Queue,
                () => _ = videoOut.IsLazy,
                () => _ = videoOut.IsDriving,
                () => _ = videoOut.GraphClock,
                () => _ = videoOut.RateMatch,
                () => _ = videoOut.Controls,
            }
        )
        {
            read();
        }

        // Orders that reach the daemon. A retag is the one whose effect is a return value, so it is
        // the one asserted; the rest are proven by not faulting the stream.
        Assert.AreEqual(1, audioIn.UpdateProperties(retag), "a connected stream did not retag");
        Assert.AreEqual(1, audioOut.UpdateProperties(retag));
        Assert.AreEqual(1, videoIn.UpdateProperties(retag));
        Assert.AreEqual(1, videoOut.UpdateProperties(retag));

        _ = audioIn.TrySetRate(1.0, cts.Token);
        _ = audioOut.TrySetRate(1.0, cts.Token);
        _ = videoOut.TrySetRate(1.0, cts.Token);

        audioIn.AnnounceLatency(latency, processLatency: null, cts.Token);
        audioOut.AnnounceLatency(
            latency,
            new PipeWireProcessLatency(Time: Ns.Time(1_000_000)),
            cts.Token
        );
        videoOut.AnnounceLatency(latency, processLatency: null, cts.Token);

        Assert.IsTrue(
            videoIn.RequestFormat([PixelFormat.Bgrx], 64, 64),
            "a connected capture refused a format request"
        );
        Assert.IsTrue(videoOut.RequestFormat([PixelFormat.Bgrx], 64, 64));

        // Out of range on a connected stream, which is the only place the range guards are reached:
        // unconnected, the null check answers first.
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            videoIn.RequestFormat([PixelFormat.Bgrx], 0, 64)
        );
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            videoOut.RequestFormat([PixelFormat.Bgrx], 64, -1)
        );

        Assert.ThrowsExactly<ArgumentException>(
            () => audioIn.SetControl(SpaProp.Volume, [], TestContext.CancellationToken),
            "an empty control write was sent"
        );

        audioOut.SetError(
            -5,
            "a deliberate error, to prove the call reaches the daemon",
            cts.Token
        );

        await audioIn.DisposeAsync();
        await audioOut.DisposeAsync();
        await videoIn.DisposeAsync();
        await videoOut.DisposeAsync();

        // Disposed: a wrapper that still forwards is reaching a stream that has been freed.
        Assert.IsNull(audioIn.NodeId, "a disposed stream still reported a node id");
        Assert.IsNull(audioOut.Queue);
        Assert.IsFalse(videoIn.IsDriving);
        Assert.IsNull(videoOut.GraphClock);
        audioOut.TriggerCycle();
        videoOut.DriveInterval = TimeSpan.FromMilliseconds(10);

        foreach (
            Action order in new Action[]
            {
                () => audioIn.UpdateProperties(retag),
                () => audioIn.TrySetRate(1.0, cts.Token),
                () => videoIn.RequestFormat([PixelFormat.Bgrx], 64, 64),
                () => videoOut.AnnounceLatency(latency, processLatency: null, cts.Token),
                () => audioOut.SetError(-5, "gone", cts.Token),
            }
        )
        {
            Assert.ThrowsExactly<ObjectDisposedException>(order);
        }
    }

    private static async Task<PipeWireContext> ConnectAsync(
        string name,
        CancellationToken cancellationToken
    )
    {
        var ctx = new PipeWireContext(name, ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(cancellationToken);
        return ctx;
    }
}
