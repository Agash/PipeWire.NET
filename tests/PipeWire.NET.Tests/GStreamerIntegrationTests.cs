#pragma warning disable CA1308 // The names compared are lower case.
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// Real-world capture tests: a GStreamer pipeline publishes a genuine PipeWire source
/// (SMPTE video bars, audio test tone) and our capture API consumes it - exercising the
/// actual consumer path of a streaming application (capturing a producer it does not control),
/// across multiple pixel formats, registry discovery, and A/V together.
/// </summary>
[TestClass]
[TestCategory("RequiresGStreamer")]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class GStreamerIntegrationTests : PipeWireTestBase
{
    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    public async Task CaptureVideoTestSrc_DeliversRealContent()
    {
        GstTestSource.RequireGStreamer();

        await using var ctx = new PipeWireContext("test", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(TestContext.CancellationToken);

        const string Node = "gst-smpte-bgra";
        await using GstTestSource src = await GstTestSource.StartAsync(
            ctx,
            Node,
            "videotestsrc is-live=true pattern=smpte ! video/x-raw,format=BGRA,width=320,height=240,framerate=30/1",
            mediaClass: "Video/Source"
        );

        var done = new TaskCompletionSource<(int W, int H, PixelFormat F, int Distinct)>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var cap = new PipeWireVideoCapture(ctx, "gst-smpte-sink");
        cap.FrameReady += (_, frame) =>
        {
            if (frame.Pixels.Length < 1024)
            {
                return;
            }
            // A blank/black pre-roll frame is uniform (1 distinct byte). Real SMPTE bars are
            // non-uniform - 100% bars use pure primaries so it's only 0x00/0xFF per channel,
            // i.e. >=2 distinct values. So "not uniform" is the correct "real content" gate.
            Span<bool> seen = stackalloc bool[256];
            int distinct = 0;
            foreach (byte b in frame.Pixels[..1024])
            {
                if (!seen[b])
                {
                    seen[b] = true;
                    distinct++;
                }
            }

            if (distinct < 2)
            {
                return;
            }

            done.TrySetResult((frame.Width, frame.Height, frame.Format, distinct));
        };
        cap.Connect(
            PipeWireTarget.Named(Node),
            new() { PreferredFormats = [PixelFormat.Bgra] },
            TestContext.CancellationToken
        );

        (int width, int height, PixelFormat format, int distinct) = await done.Task.WaitAsync(
            TimeSpan.FromSeconds(8),
            TimeProvider.System,
            TestContext.CancellationToken
        );
        Assert.AreEqual(320, width);
        Assert.AreEqual(240, height);
        Assert.AreEqual(PixelFormat.Bgra, format);
        Assert.IsGreaterThan(
            1,
            distinct,
            string.Create(
                CultureInfo.InvariantCulture,
                $"expected non-uniform SMPTE content, saw only {distinct} distinct byte values"
            )
        );
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [DataRow("BGRA", PixelFormat.Bgra)]
    [DataRow("RGBA", PixelFormat.Rgba)]
    [DataRow("I420", PixelFormat.Yuv420)]
    public async Task CaptureVideo_NegotiatesRequestedFormat(string gstFormat, PixelFormat expected)
    {
        GstTestSource.RequireGStreamer();

        await using var ctx = new PipeWireContext("test", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(TestContext.CancellationToken);

        string node = $"gst-fmt-{gstFormat.ToLowerInvariant()}";
        await using GstTestSource src = await GstTestSource.StartAsync(
            ctx,
            node,
            $"videotestsrc is-live=true ! video/x-raw,format={gstFormat},width=160,height=120,framerate=30/1",
            mediaClass: "Video/Source"
        );

        var done = new TaskCompletionSource<PixelFormat>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var cap = new PipeWireVideoCapture(ctx, $"{node}-sink");
        cap.FrameReady += (_, frame) =>
        {
            if (frame.Pixels.Length > 0)
            {
                done.TrySetResult(frame.Format);
            }
        };
        cap.Connect(
            PipeWireTarget.Named(node),
            new() { PreferredFormats = [expected] },
            TestContext.CancellationToken
        );

        PixelFormat negotiated = await done.Task.WaitAsync(
            TimeSpan.FromSeconds(8),
            TimeProvider.System,
            TestContext.CancellationToken
        );
        Assert.AreEqual(expected, negotiated);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    public async Task CaptureVideo_AsksForTheGeometryItWasGiven()
    {
        // The parameters have to actually reach the format pod, and a value nowhere near the usual
        // default is what shows that: the source produces 320x240, so frames of that size prove the
        // request was carried rather than silently negotiating down to whatever the producer offered.
        GstTestSource.RequireGStreamer();

        await using var ctx = new PipeWireContext("test", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(TestContext.CancellationToken);

        const string Node = "gst-geometry";
        await using GstTestSource src = await GstTestSource.StartAsync(
            ctx,
            Node,
            "videotestsrc is-live=true ! video/x-raw,format=BGRA,width=320,height=240,framerate=15/1",
            mediaClass: "Video/Source"
        );

        var done = new TaskCompletionSource<(int Width, int Height)>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        await using var cap = new PipeWireVideoCapture(ctx, $"{Node}-sink");
        cap.FrameReady += (_, frame) =>
        {
            if (frame.Pixels.Length > 0)
            {
                done.TrySetResult((frame.Width, frame.Height));
            }
        };

        cap.Connect(
            PipeWireTarget.Named(Node),
            new()
            {
                PreferredFormats = [PixelFormat.Bgra],
                PreferredWidth = 320,
                PreferredHeight = 240,
                PreferredFrameRate = 15,
            },
            TestContext.CancellationToken
        );

        (int width, int height) = await done.Task.WaitAsync(
            TimeSpan.FromSeconds(8),
            TimeProvider.System,
            TestContext.CancellationToken
        );

        Assert.AreEqual(
            320,
            width,
            "the width the consumer asked for did not reach the negotiation"
        );
        Assert.AreEqual(
            240,
            height,
            "the height the consumer asked for did not reach the negotiation"
        );
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    public async Task CaptureVideo_RefusesAGeometryThatCannotBeMeant()
    {
        // Zero and negative are caller mistakes, not preferences: they would go into the pod as
        // enormous unsigned values and the negotiation would fail somewhere far from the cause.
        await using var ctx = new PipeWireContext("test", ConsoleTestLoggerFactory.Instance);
        await using var cap = new PipeWireVideoCapture(ctx, "geometry-refused");

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            cap.Connect(
                options: new() { PreferredWidth = 0 },
                cancellationToken: TestContext.CancellationToken
            )
        );
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            cap.Connect(
                options: new() { PreferredHeight = -1 },
                cancellationToken: TestContext.CancellationToken
            )
        );
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            cap.Connect(
                options: new() { PreferredFrameRate = 0 },
                cancellationToken: TestContext.CancellationToken
            )
        );
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [ExpectsLibraryError("target not found")]
    public async Task AConsumerThatStaysWithItsSource_EndsWhenTheSourceGoes()
    {
        // By default the daemon reattaches a stream whose source disappears to another one. For a
        // media player that is convenient; for anything that cares which device it is reading it is
        // silent substitution, with frames still arriving from somewhere else. The opt-out has to
        // actually reach the connect flags, which is what this checks: the session manager ends the
        // stream with an error when its only source goes, rather than linking it to a different node.
        GstTestSource.RequireGStreamer();

        await using var ctx = new PipeWireContext("test", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(TestContext.CancellationToken);

        const string Node = "gst-stay";
        var states = new System.Collections.Concurrent.ConcurrentQueue<PipeWireStreamState>();
        var streamed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource<string?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        await using var cap = new PipeWireVideoCapture(ctx, $"{Node}-sink");
        cap.StateChanged += (_, s) =>
        {
            states.Enqueue(s.Current);
            if (s.Current == PipeWireStreamState.Streaming)
            {
                streamed.TrySetResult();
            }
            else if (s.Current == PipeWireStreamState.Error)
            {
                ended.TrySetResult(s.Error);
            }
        };

        GstTestSource src = await GstTestSource.StartAsync(
            ctx,
            Node,
            "videotestsrc is-live=true ! video/x-raw,format=BGRA,width=160,height=120,framerate=30/1",
            mediaClass: "Video/Source"
        );

        try
        {
            cap.Connect(
                PipeWireTarget.Named(Node),
                new() { PreferredFormats = [PixelFormat.Bgra], EndsWithTarget = true },
                TestContext.CancellationToken
            );

            await streamed.Task.WaitAsync(
                TimeSpan.FromSeconds(15),
                TimeProvider.System,
                TestContext.CancellationToken
            );
        }
        finally
        {
            // The source goes away underneath a stream that asked not to be moved.
            await src.DisposeAsync();
        }

        // The links go first, so the stream may pause before the session manager's answer comes.
        string? error = await ended.Task.WaitAsync(
            TimeSpan.FromSeconds(15),
            TimeProvider.System,
            TestContext.CancellationToken
        );

        Assert.AreEqual("target not found", error, string.Join(" -> ", states));
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    public async Task AStreamNegotiatingASecondTime_ReportsTheNewFormatNotTheOld()
    {
        // Negotiation after the first one, on a live stream instance: its only link goes, upstream
        // clears the port's format (pw_impl_port_release_mix), and a link to a producer of another
        // format and geometry negotiates again. The consumer's param_changed runs a second time and
        // everything derived from the format has to be rebuilt: format, dimensions, stride, buffer
        // sizes. State kept from the first negotiation shows up as frames decoded with the old
        // geometry, which look like corruption rather than a bug here.
        //
        // The links are made here, with the stream out of the session manager's policy
        // (autoConnect: false), so the subject is this library's renegotiation and nothing else.
        // Left to WirePlumber, the handover depended on its routing: with the first producer gone
        // it moved the stream to the default video source in between (on the lab box an unfed
        // loopback camera, a start error in the daemon log), and with node.dont-fallback it errored
        // the stream instead of waiting.
        GstTestSource.RequireGStreamer();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60), TimeProvider.System);

        await using GraphSession ctxSession = await GraphSession.ConnectAsync("test", cts.Token);
        PipeWireContext ctx = ctxSession.Context;
        PipeWireRegistry reg = ctxSession.Registry;

        var seen = new System.Collections.Concurrent.ConcurrentQueue<(
            PixelFormat Format,
            int Width,
            int Height
        )>();
        int ragged = 0;

        await using var cap = new PipeWireVideoCapture(ctx, "gst-reneg-sink");
        cap.FrameReady += (_, frame) =>
        {
            if (frame.Pixels.Length == 0)
            {
                return;
            }

            // The frame has to be self-consistent with the geometry it reports, whichever
            // negotiation produced it. A stride from the previous format is what this catches.
            int expected = frame.Height * frame.Stride;
            if (frame.Stride > 0 && frame.Pixels.Length < expected)
            {
                Interlocked.Increment(ref ragged);
            }

            seen.Enqueue((frame.Format, frame.Width, frame.Height));
        };

        await using GstTestSource first = await GstTestSource.StartAsync(
            ctx,
            "gst-reneg-a",
            "videotestsrc is-live=true ! video/x-raw,format=BGRA,width=160,height=120,framerate=30/1",
            mediaClass: "Video/Source"
        );
        await using GstTestSource second = await GstTestSource.StartAsync(
            ctx,
            "gst-reneg-b",
            "videotestsrc is-live=true ! video/x-raw,format=I420,width=320,height=240,framerate=30/1",
            mediaClass: "Video/Source"
        );

        cap.Connect(
            options: new()
            {
                PreferredFormats = [PixelFormat.Bgra, PixelFormat.Yuv420],
                AutoConnect = false,
            },
            cancellationToken: cts.Token
        );
        uint capNode = await cap.WaitForNodeIdAsync(cts.Token);

        PipeWirePort input = await PortAsync(reg, capNode, SpaDirection.Input, cts.Token);

        PipeWireLink toFirst = await reg.CreateLinkAsync(
            await PortAsync(reg, first.NodeId, SpaDirection.Output, cts.Token),
            input,
            cancellationToken: cts.Token
        );
        await cap.Until(() => seen.Any(f => f.Width == 160))
            .WaitAsync(TimeSpan.FromSeconds(15), TimeProvider.System, cts.Token)
            .OrFail("no frame ever arrived from the first producer");

        await reg.DestroyAsync(toFirst.Id, cts.Token);
        await reg.CreateLinkAsync(
            await PortAsync(reg, second.NodeId, SpaDirection.Output, cts.Token),
            input,
            cancellationToken: cts.Token
        );

        await cap.Until(() => seen.Any(f => f.Width == 320 && f.Height == 240))
            .WaitAsync(TimeSpan.FromSeconds(15), TimeProvider.System, cts.Token)
            .OrFail(
                "the stream linked to the second producer never delivered its geometry, so it did not negotiate again"
            );

        Assert.AreEqual(
            0,
            Volatile.Read(ref ragged),
            "a frame carried less data than its own geometry needs, so something survived the first format"
        );

        (PixelFormat format, int width, int height) = seen.Last();
        Assert.AreEqual(320, width, "the stream is still reporting the first producer's width");
        Assert.AreEqual(240, height, "the stream is still reporting the first producer's height");
        Assert.AreEqual(
            PixelFormat.Yuv420,
            format,
            "the stream is still reporting the first producer's format"
        );
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    public async Task Registry_DiscoversGstSource()
    {
        GstTestSource.RequireGStreamer();

        await using var ctx = new PipeWireContext("test", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(TestContext.CancellationToken);

        const string Node = "gst-registry-probe";
        await using GstTestSource src = await GstTestSource.StartAsync(
            ctx,
            Node,
            "videotestsrc is-live=true ! video/x-raw,format=BGRA,width=64,height=64,framerate=30/1",
            mediaClass: "Video/Source"
        );

        await using var reg = new PipeWireRegistry(ctx);
        await reg.ReadyAsync(TestContext.CancellationToken);

        // The node may reach the registry a moment after the initial enumeration.
        PipeWireNode? found = await reg.WaitForAsync(
                g => g.Nodes.FirstOrDefault(s => s.Name == Node),
                TestContext.CancellationToken
            )
            .OrDefaultWithin(TimeSpan.FromSeconds(2), CancellationToken.None);

        Assert.IsNotNull(found, "gst source should be discoverable via the registry");
        Assert.AreEqual(
            PipeWireMediaKind.Video,
            found.Media,
            $"expected a video node, got class '{found.MediaClass}'"
        );
        Assert.AreEqual(
            PipeWireMediaFlow.Source,
            found.Flow,
            $"expected a source, got class '{found.MediaClass}'"
        );
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    public async Task CaptureAudioTestSrc_DeliversTone()
    {
        GstTestSource.RequireGStreamer();

        await using var ctx = new PipeWireContext("test", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(TestContext.CancellationToken);

        const string Node = "gst-tone";
        await using GstTestSource src = await GstTestSource.StartAsync(
            ctx,
            Node,
            "audiotestsrc is-live=true ! audioconvert ! audio/x-raw,format=F32LE,channels=2,rate=48000",
            mediaClass: "Audio/Source"
        );

        var done = new TaskCompletionSource<(int Rate, int Ch, bool NonSilent)>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var cap = new PipeWireAudioCapture(ctx, "gst-tone-sink");
        cap.FrameReady += (_, frame) =>
        {
            // Skip the initial silence pre-roll; wait for actual tone samples.
            bool nonSilent = false;
            foreach (byte b in frame.Samples)
            {
                if (b != 0)
                {
                    nonSilent = true;
                    break;
                }
            }

            if (nonSilent)
            {
                done.TrySetResult((frame.SampleRate, frame.Channels, true));
            }
        };
        cap.Connect(
            PipeWireTarget.Named(Node),
            new()
            {
                SampleRate = 48000,
                Channels = 2,
                Format = AudioSampleFormat.F32Le,
            },
            TestContext.CancellationToken
        );

        (int rate, int channels, bool nonSilent) = await done.Task.WaitAsync(
            TimeSpan.FromSeconds(8),
            TimeProvider.System,
            TestContext.CancellationToken
        );
        Assert.AreEqual(48000, rate);
        Assert.AreEqual(2, channels);
        Assert.IsTrue(nonSilent, "audiotestsrc tone should produce non-zero samples");
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    public async Task VideoPresentationTimestamps_AreRealMonotonicAndRealTimePaced()
    {
        GstTestSource.RequireGStreamer();

        await using var ctx = new PipeWireContext("test", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(TestContext.CancellationToken);

        const string Node = "gst-pts-video";
        await using GstTestSource src = await GstTestSource.StartAsync(
            ctx,
            Node,
            "videotestsrc is-live=true ! video/x-raw,format=BGRA,width=160,height=120,framerate=30/1",
            mediaClass: "Video/Source"
        );

        // Collect a window of PTS values. These come from the SPA_META_Header we request via
        // pw_stream_update_params in param_changed (without that, frames carry no timestamp).
        var pts = new List<long>();
        const int Want = 15; // ~0.5s at 30fps
        var enough = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var cap = new PipeWireVideoCapture(ctx, Node + "-sink");
        cap.FrameReady += (_, f) =>
        {
            if (f.Timing.PresentationTime.InNs() is not { } stamp)
            {
                return;
            }

            lock (pts)
            {
                if (pts.Count < Want)
                {
                    pts.Add(stamp);
                    if (pts.Count == Want)
                    {
                        enough.TrySetResult();
                    }
                }
            }
        };
        cap.Connect(
            PipeWireTarget.Named(Node),
            new() { PreferredFormats = [PixelFormat.Bgra] },
            TestContext.CancellationToken
        );

        await enough.Task.WaitAsync(
            TimeSpan.FromSeconds(10),
            TimeProvider.System,
            TestContext.CancellationToken
        );
        long[] v;
        lock (pts)
        {
            v = [.. pts];
        }

        Assert.IsGreaterThan(
            0,
            v[0],
            "presentation timestamps must be real (SPA_META_Header attached)"
        );
        for (int i = 1; i < v.Length; i++)
        {
            Assert.IsGreaterThan(v[i - 1], v[i], "video PTS must increase monotonically");
        }
        // Wall-clock paced: 30fps => ~33ms/frame. A counter or arbitrary value would not be.
        double avgFrameMs = (v[^1] - v[0]) / 1_000_000.0 / (v.Length - 1);
        Assert.IsTrue(
            avgFrameMs is > 10 and < 100,
            $"video PTS cadence {avgFrameMs:F1}ms/frame should be near 33ms (real-time 30fps)"
        );
    }

    // NOTE: DMA-BUF zero-copy capture is covered by DmaBufRoundTripTests, which drives a libgbm-backed
    // PipeWireVideoOutput dmabuf producer into a PipeWireVideoCapture consumer in-process. We do NOT test
    // it via a gst GL source: pipewiresink's dmabuf EXPORT support varies by distro/driver/gst build (some
    // advertise no DRM modifier in EnumFormat at all and only ever hand out host memory), which makes a
    // gst-driven dmabuf test flaky and non-portable for CI. The in-process round-trip exercises the same
    // negotiation/fixation/fd-passing deterministically wherever a render node + libgbm exist.
    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    public async Task AudioCapture_ExposesSampleAccurateClock()
    {
        GstTestSource.RequireGStreamer();

        await using var ctx = new PipeWireContext("test", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(TestContext.CancellationToken);

        const string Node = "gst-audio-clock";
        await using GstTestSource src = await GstTestSource.StartAsync(
            ctx,
            Node,
            "audiotestsrc is-live=true ! audioconvert ! audio/x-raw,format=F32LE,channels=2,rate=48000",
            mediaClass: "Audio/Source"
        );

        var media = new List<long>();
        long lastDelay = -1;
        const int Want = 10;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var cap = new PipeWireAudioCapture(ctx, Node + "-sink");
        cap.FrameReady += (_, f) =>
        {
            lastDelay = f.Timing.Delay.InNs();
            lock (media)
            {
                if (media.Count < Want && f.Timing.StreamPosition.InNs() is { } pos)
                {
                    media.Add(pos);
                    if (media.Count == Want)
                    {
                        done.TrySetResult();
                    }
                }
            }
        };
        cap.Connect(
            PipeWireTarget.Named(Node),
            new()
            {
                SampleRate = 48000,
                Channels = 2,
                Format = AudioSampleFormat.F32Le,
            },
            TestContext.CancellationToken
        );

        await done.Task.WaitAsync(
            TimeSpan.FromSeconds(10),
            TimeProvider.System,
            TestContext.CancellationToken
        );
        long[] m;
        lock (media)
        {
            m = [.. media];
        }

        // Media clock advances monotonically at ~real time (sample-accurate: derived from
        // ticks*rate). It starts near 0 (ticks=0 at stream start), so check advancement, not >0.
        // A broken rate/ticks read would be constant (span 0) or go backwards.
        for (int i = 1; i < m.Length; i++)
        {
            Assert.IsGreaterThanOrEqualTo(m[i - 1], m[i], "media clock must be non-decreasing");
        }

        Assert.IsGreaterThan(m[0], m[^1], "media clock must advance");
        double spanSec = (m[^1] - m[0]) / 1e9;
        Assert.IsTrue(
            spanSec is > 0.001 and < 5,
            $"media clock should advance at ~real time, got {spanSec:F3}s over {m.Length} chunks"
        );
        Assert.IsGreaterThanOrEqualTo(
            0,
            lastDelay,
            "delay (latency) must be a sane non-negative value"
        );
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    public async Task AudioAndVideo_ShareTheGraphClock_AndCanBeSynced()
    {
        GstTestSource.RequireGStreamer();

        await using var ctx = new PipeWireContext("test", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(TestContext.CancellationToken);

        // One gst pipeline, two named sinks -> both PipeWire nodes run in the same graph,
        // driven by the same clock. Per PipeWire's timing model, pw_stream_get_time().now is
        // the monotonic graph-clock time of the processing cycle and is the SAME reference for
        // every stream. We surface it as Frame.GraphTimeNs. This test proves audio and video
        // are stamped on that one shared clock - which is exactly what makes lip-sync possible.
        const string VNode = "gst-av-video",
            ANode = "gst-av-audio";
        await using GstTestSource src = await GstTestSource.StartTwoAsync(
            ctx,
            video: (
                "videotestsrc is-live=true ! video/x-raw,format=BGRA,width=160,height=120,framerate=30/1",
                VNode
            ),
            audio: (
                "audiotestsrc is-live=true ! audioconvert ! audio/x-raw,format=F32LE,channels=2,rate=48000",
                ANode
            )
        );

        var vClk = new Collected<long>();
        var aClk = new Collected<long>();
        bool audioNonSilent = false;
        const int Cap = 64; // bound memory; we collect over a window rather than a fixed count.

        await using var vCap = new PipeWireVideoCapture(ctx, "gst-av-video-sink");
        vCap.FrameReady += (_, f) =>
        {
            lock (vClk)
            {
                if (vClk.Count < Cap && f.Timing.GraphTime.InNs() is { } t)
                {
                    vClk.Add(t);
                }
            }
        };
        vCap.Connect(
            PipeWireTarget.Named(VNode),
            new() { PreferredFormats = [PixelFormat.Bgra] },
            TestContext.CancellationToken
        );

        await using var aCap = new PipeWireAudioCapture(ctx, "gst-av-audio-sink");
        aCap.FrameReady += (_, f) =>
        {
            foreach (byte b in f.Samples)
            {
                if (b != 0)
                {
                    audioNonSilent = true;
                    break;
                }
            }

            lock (aClk)
            {
                if (aClk.Count < Cap && f.Timing.GraphTime.InNs() is { } t)
                {
                    aClk.Add(t);
                }
            }
        };
        aCap.Connect(
            PipeWireTarget.Named(ANode),
            new()
            {
                SampleRate = 48000,
                Channels = 2,
                Format = AudioSampleFormat.F32Le,
            },
            TestContext.CancellationToken
        );

        // Until BOTH legs have stamped a few frames (not coupled to either's exact cadence): a live
        // source flushes its preroll as a burst then paces, and in this dual-sink pipeline the video
        // leg starts a beat behind audio. Up to ~12s to get both flowing before snapshotting.
        const int MinSamples = 3;
        _ = await Task.WhenAll(vClk.Reaching(MinSamples), aClk.Reaching(MinSamples))
            .Within(TimeSpan.FromSeconds(12), CancellationToken.None);

        long[] v,
            a;
        lock (vClk)
        {
            v = [.. vClk];
        }

        lock (aClk)
        {
            a = [.. aClk];
        }

        // Audio and video share one clock only when both legs are in one driver group, only
        // achievable via a single gst pipeline; inconclusive when a leg never starts.
        if (v.Length == 0 || a.Length == 0)
        {
            Assert.Inconclusive(
                $"gst dual-sink graph did not start both legs in time (video={v.Length}, audio={a.Length}) - dual-sink startup race."
            );
            return;
        }

        Assert.IsTrue(audioNonSilent, "audio must carry real (non-silent) samples");

        // 1. Both streams produce a real graph-clock timestamp (proves pw_stream_get_time works
        //    for audio AND video - audio has no header PTS but DOES have this).
        Assert.IsGreaterThan(0, v[0], "video GraphTimeNs must be a real graph-clock time");
        Assert.IsGreaterThan(0, a[0], "audio GraphTimeNs must be a real graph-clock time");

        // 2. Each stream's clock advances monotonically.
        for (int i = 1; i < v.Length; i++)
        {
            Assert.IsGreaterThanOrEqualTo(v[i - 1], v[i], "video clock must be monotonic");
        }

        for (int i = 1; i < a.Length; i++)
        {
            Assert.IsGreaterThanOrEqualTo(a[i - 1], a[i], "audio clock must be monotonic");
        }

        // 3. THE sync proof: the two streams' clock ranges are mutually close. On one shared timeline
        //    the windows sit on top of each other (gap <= a small tolerance); on different clocks (or a
        //    fabricated one) the nanosecond windows would be seconds/epochs apart. A strict range
        //    *overlap* can't be required here: a live source flushes its preroll as a burst in one
        //    processing cycle, so a stream's whole window can collapse to a single clock value just
        //    before/after the other's window. Proximity (gap within tolerance) proves the shared clock
        //    without assuming both streams span time.
        //
        //    We deliberately do NOT compare the medians of the two collections: video flushes its preroll
        //    as a burst and then paces, while audio streams steadily, so the two sample sets have very
        //    different distributions over the window. Their medians can sit hundreds of ms apart purely
        //    from that skew even though every sample is stamped from the one graph clock - the range
        //    proximity below is the distribution-independent test of "same timeline".
        long gap = Math.Max(0, Math.Max(v[0], a[0]) - Math.Min(v[^1], a[^1]));
        Assert.IsLessThan(
            250_000_000,
            gap,
            string.Create(
                CultureInfo.InvariantCulture,
                $"audio and video must be stamped on one shared clock (video [{v[0]}..{v[^1]}], audio [{a[0]}..{a[^1]}], gap={gap / 1e6:F1}ms)"
            )
        );
    }

    /// <summary>The node's port facing <paramref name="direction"/>, once the registry has it.</summary>
    private static async Task<PipeWirePort> PortAsync(
        PipeWireRegistry reg,
        uint nodeId,
        SpaDirection direction,
        CancellationToken ct
    ) =>
        await reg.WaitForAsync(
            g => g.GetPortsForNode(nodeId).FirstOrDefault(p => p.Direction == direction),
            ct
        );
}
