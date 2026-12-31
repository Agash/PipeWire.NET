using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// The parts of the streaming surface that only mean anything against a live graph: what the
/// daemon reports back, what it accepts, and what it does when asked to change mid-stream.
/// </summary>
/// <remarks>
/// These exist because the interesting failures are not compile errors. A queue depth that always
/// reads zero, a retained frame with no timestamp, a property update the daemon quietly drops - each
/// looks like working code and produces a stream nobody can synchronise.
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class StreamingSurfaceTests
{
    private const string Pipeline =
        "videotestsrc is-live=true pattern=smpte ! video/x-raw,format=BGRA,width=320,height=240,framerate=30/1";

    public TestContext TestContext { get; set; }

    /// <summary>
    /// A retained frame carries the timestamp a consumer aligns on and the fourcc an importer binds
    /// with. Retention producing frames without those would be pointless.
    /// </summary>
    /// <summary>
    /// Handlers already run while a stream connects, before it has a node. What they ask of the node has to have an answer
    /// then: upstream reads it without looking whether there is one.
    /// </summary>
    [TestMethod]
    public async Task AskingWhoDrives_WhileConnecting_IsAnswered()
    {
        await using var ctx = new PipeWireContext("pwnet-early", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(TestContext.CancellationToken);
        await using var cap = new PipeWireVideoCapture(ctx, "pwnet-early-sink");
        var answers = new List<bool>();
        cap.StateChanged += (_, change) =>
        {
            if (change.Current == PipeWireStreamState.Connecting)
            {
                cap.TriggerCycle();
                answers.Add(cap.IsDriving);
                answers.Add(cap.IsLazy);
            }
        };

        cap.Connect(cancellationToken: TestContext.CancellationToken);

        Assert.AreSequenceEqual([false, false], answers);
    }

    [TestMethod]
    [TestCategory("RequiresGStreamer")]
    public async Task TheLatestFrame_CarriesWhatAConsumerPullsItFor()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40), TimeProvider.System);
        (PipeWireContext ctx, GstTestSource src) = await SourceAsync("pwnet-surface-owned");
        await using (ctx)
        await using (src)
        {
            await using var cap = new PipeWireVideoCapture(ctx, "pwnet-surface-owned-sink")
            {
                KeepLatestFrame = true,
            };
            cap.Connect(
                PipeWireTarget.Id(src.NodeId),
                cancellationToken: TestContext.CancellationToken
            );
            await cap.WaitForStreamingAsync(cts.Token);

            _ = await cap.NextFrame().Within(TimeSpan.FromSeconds(5), cts.Token);
            ulong taken;
            _ = cap.TryGetLatestFrame(out OwnedVideoFrame? kept);

            Assert.IsNotNull(kept, "the latest frame was to be kept but there is none");
            using (kept)
            {
                VideoFrame frame = kept.Frame;
                taken = frame.SequenceNumber;
                Assert.AreEqual(320, frame.Width);
                Assert.AreEqual(240, frame.Height);
                Assert.AreNotEqual(0UL, frame.SequenceNumber);
                Assert.AreNotEqual(
                    DrmFormat.Invalid,
                    frame.DrmFourcc,
                    "a frame with no fourcc cannot be imported"
                );
            }

            // Taking clears it, so the same frame must not come back a second time.
            if (cap.TryGetLatestFrame(out OwnedVideoFrame? again))
            {
                using (again)
                {
                    Assert.AreNotEqual(
                        taken,
                        again.Frame.SequenceNumber,
                        "a taken frame was handed out again"
                    );
                }
            }
        }
    }

    /// <summary>
    /// The queue depth a rate controller reads. It has to answer while streaming: a null or
    /// permanently empty reading is what an error term computed from it would silently inherit.
    /// </summary>
    [TestMethod]
    [TestCategory("RequiresGStreamer")]
    public async Task AStreamingCapture_ReportsItsQueueAndClock()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40), TimeProvider.System);
        (PipeWireContext ctx, GstTestSource src) = await SourceAsync("pwnet-surface-queue");
        await using (ctx)
        await using (src)
        {
            var pts = new Collected<long>();
            await using var cap = new PipeWireVideoCapture(ctx, "pwnet-surface-queue-sink");
            cap.FrameReady += (_, f) =>
            {
                lock (pts)
                {
                    if (pts.Count < 64 && f.Timing.PresentationTime.InNs() is { } t)
                    {
                        pts.Add(t);
                    }
                }
            };
            cap.Connect(
                PipeWireTarget.Id(src.NodeId),
                cancellationToken: TestContext.CancellationToken
            );
            await cap.WaitForStreamingAsync(cts.Token);
            _ = await pts.Reaching(8).Within(TimeSpan.FromSeconds(5), cts.Token);

            Assert.IsNotNull(cap.Queue, "a streaming stream must be able to report its queue");
            Assert.IsNotNull(cap.GraphClock, "io_changed should have delivered the position area");

            // Time has to be moving, but in the frames, not in the graph clock. This source is
            // GStreamer's pipewiresink driving a video graph, and it deliberately publishes no clock
            // for video ("skip update time for video ... The video buffers get timestamp from the
            // SPA_META_Header anyway", gstpipewiresink.c), so the graph clock legitimately stands
            // still here. What upstream provides for video is a per-frame header timestamp.
            long[] seen;
            lock (pts)
            {
                seen = [.. pts];
            }

            Assert.IsGreaterThan(
                1,
                seen.Length,
                $"only {seen.Length} frames carried a presentation time"
            );
            Assert.IsGreaterThan(
                seen[0],
                seen[^1],
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"the frames' presentation times did not advance while streaming ({seen[0]} then {seen[^1]})"
                )
            );

            // An ordinary consumer is not lazily scheduled, and if it were it would still have to
            // report a queue - the two answers must at least be consistent with each other.
            if (cap.IsLazy)
            {
                Assert.IsNotNull(cap.Queue, "a lazy stream must still report its queue");
            }
        }
    }

    /// <summary>Retagging a live stream, rather than tearing it down to rename it.</summary>
    [TestMethod]
    [TestCategory("RequiresGStreamer")]
    public async Task UpdatingPropertiesOnALiveStream_IsAccepted()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40), TimeProvider.System);
        (PipeWireContext ctx, GstTestSource src) = await SourceAsync("pwnet-surface-props");
        await using (ctx)
        await using (src)
        {
            await using var cap = new PipeWireVideoCapture(ctx, "pwnet-surface-props-sink");
            cap.Connect(
                PipeWireTarget.Id(src.NodeId),
                cancellationToken: TestContext.CancellationToken
            );
            await cap.WaitForStreamingAsync(cts.Token);

            int changed = cap.UpdateProperties(
                new Dictionary<string, string> { ["media.name"] = "renamed-while-running" }
            );

            Assert.IsGreaterThan(0, changed, "the daemon reported no property change");

            // Still delivering afterwards: a retag must not disturb the link. Counting frames
            // across the change is what shows that, where reading the queue only shows the object
            // is still alive.
            var after = new Tally();
            cap.FrameReady += (_, _) => after.Increment();
            _ = await after.AtLeast(1).Within(TimeSpan.FromSeconds(5), cts.Token);

            Assert.IsGreaterThan(0, after.Value, "no frame arrived after the stream was retagged");
        }
    }

    /// <summary>
    /// Skipping returns the buffer unused. The stream has to survive it: a consumer dropping frames
    /// under load must not be dropping the connection with them.
    /// </summary>
    [TestMethod]
    [TestCategory("RequiresGStreamer")]
    public async Task SkippingFrames_DoesNotStopTheStream()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40), TimeProvider.System);
        (PipeWireContext ctx, GstTestSource src) = await SourceAsync("pwnet-surface-skip");
        await using (ctx)
        await using (src)
        {
            var seen = new Tally();
            await using var cap = new PipeWireVideoCapture(ctx, "pwnet-surface-skip-sink");
            cap.FrameReady += (_, frame) =>
            {
                // Every other frame goes back unused.
                if (seen.Increment() % 2 == 0)
                {
                    frame.Skip();
                }
            };

            cap.Connect(
                PipeWireTarget.Id(src.NodeId),
                cancellationToken: TestContext.CancellationToken
            );
            await cap.WaitForStreamingAsync(cts.Token);
            _ = await seen.AtLeast(5).Within(TimeSpan.FromSeconds(5), cts.Token);

            Assert.IsGreaterThan(4, seen.Value, "too few frames arrived while skipping half");

            // And it is still delivering after all that skipping, which returning a buffer unused
            // must not disturb.
            int atRest = seen.Value;
            _ = await seen.AtLeast(atRest + 1).Within(TimeSpan.FromSeconds(5), cts.Token);

            Assert.IsGreaterThan(
                atRest,
                seen.Value,
                "frames stopped arriving after buffers were skipped"
            );
        }
    }

    /// <summary>
    /// A held frame's buffer stays with the consumer: while held it is never delivered again, and the
    /// stream keeps running on the producer's other buffers. Letting go returns it to rotation.
    /// </summary>
    /// <remarks>
    /// A consumer holds the few frames it has in flight. Holding every buffer would leave the producer
    /// nothing to write into and the graph no cycle in which to recycle what comes back.
    /// </remarks>
    [TestMethod]
    [TestCategory("RequiresGStreamer")]
    public async Task HeldFrames_KeepTheirBuffersWhileTheStreamRuns()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40), TimeProvider.System);
        (PipeWireContext ctx, GstTestSource src) = await SourceAsync("pwnet-surface-hold");
        await using (ctx)
        await using (src)
        {
            const int InFlight = 3;
            Queue<(int Fd, OwnedVideoFrame Frame)> held = new();
            var seen = new Tally();
            int reused = 0;
            await using var cap = new PipeWireVideoCapture(ctx, "pwnet-surface-hold-sink");
            cap.FrameReady += (_, frame) =>
            {
                int fd = frame.Planes[0].Fd;
                if (held.Any(h => h.Fd == fd))
                {
                    reused++;
                }

                held.Enqueue((fd, frame.Hold()));
                if (held.Count > InFlight)
                {
                    held.Dequeue().Frame.Dispose();
                }

                _ = seen.Increment();
            };

            cap.Connect(
                PipeWireTarget.Id(src.NodeId),
                cancellationToken: TestContext.CancellationToken
            );
            await cap.WaitForStreamingAsync(cts.Token);
            _ = await seen.AtLeast(21).Within(TimeSpan.FromSeconds(10), cts.Token);

            Assert.IsGreaterThan(
                20,
                seen.Value,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{seen.Value} frames arrived with {InFlight} held"
                )
            );
            Assert.AreEqual(0, reused, "a held buffer was delivered again before it was released");
        }
    }

    /// <summary>
    /// A renegotiation request sent to a real gst producer leaves this side usable, whether or not
    /// the producer answers.
    /// </summary>
    /// <remarks>
    /// <c>pipewiresink</c> wedges on this about a quarter of the time and never recovers, so what is
    /// pinned is that its deadlock stays its own: the offer is accepted, this stream does not error,
    /// teardown completes, and the connection still serves. Frames resuming is the peer's to do, and
    /// is pinned against a producer that answers in
    /// <see cref="RequestingADifferentFormat_IsSentAndSurvived"/>.
    /// </remarks>
    [TestMethod]
    [TestCategory("RequiresGStreamer")]
    public async Task ARenegotiationAGstProducerMayNotAnswer_LeavesThisSideUsable()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40), TimeProvider.System);
        (PipeWireContext ctx, GstTestSource src) = await SourceAsync("pwnet-surface-gstreneg");
        await using (ctx)
        await using (src)
        {
            var frames = new Tally();
            PipeWireStreamState last = PipeWireStreamState.Unconnected;

            await using (var cap = new PipeWireVideoCapture(ctx, "pwnet-surface-gstreneg-sink"))
            {
                cap.FrameReady += (_, _) => frames.Increment();
                cap.StateChanged += (_, state) => last = state.Current;

                cap.Connect(
                    PipeWireTarget.Id(src.NodeId),
                    cancellationToken: TestContext.CancellationToken
                );
                await cap.WaitForStreamingAsync(cts.Token);
                _ = await frames.AtLeast(1).Within(TimeSpan.FromSeconds(5), cts.Token);

                Assert.IsGreaterThan(0, frames.Value, "the gst producer never delivered a frame");

                PixelFormat[] formats = [PixelFormat.Bgra];
                Assert.IsTrue(
                    cap.RequestFormat(formats, 160, 120),
                    "the renegotiation offer was refused outright"
                );

                // Long enough for the peer to either re-settle the link or wedge. Either is a pass;
                // what is not is this side being taken down with it.
                await Task.Delay(TimeSpan.FromSeconds(3), TimeProvider.System, cts.Token);

                Assert.AreNotEqual(
                    PipeWireStreamState.Error,
                    last,
                    "a peer that did not answer the renegotiation put this stream into Error"
                );

                Assert.IsFalse(ctx.IsDisposed, "the context did not survive the renegotiation");
            }

            // Teardown of the renegotiating stream completed (the await using above would otherwise
            // still be in it), and the connection still answers afterwards.
            await using var reg = new PipeWireRegistry(ctx);
            await reg.ReadyAsync(cts.Token);

            Assert.IsTrue(
                reg.Current.Nodes.Any(),
                "the connection stopped serving after a renegotiation the peer did not answer"
            );
        }
    }

    /// <summary>
    /// Asking the producer for a different size mid-stream: the offer goes out, the peer re-settles
    /// the link, and frames resume.
    /// </summary>
    /// <remarks>
    /// This library's own producer rather than gst, because <c>pipewiresink</c> deadlocks on a
    /// consumer-initiated renegotiation about a quarter of the time (<c>on_param_changed</c> waits
    /// for the gst pool while holding the loop lock the pool needs to go active). A gst producer
    /// here would measure that bug rather than this renegotiation; the interop side is
    /// <see cref="ARenegotiationAGstProducerMayNotAnswer_LeavesThisSideUsable"/>.
    /// </remarks>
    [TestMethod]
    public async Task RequestingADifferentFormat_IsSentAndSurvived()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40), TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-surface-reneg",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        await using var src = new PipeWireVideoOutput(
            ctx,
            "pwnet-surface-reneg-src",
            320,
            240,
            [PixelFormat.Bgra],
            30
        );

        src.FillFrame = buffer =>
        {
            buffer.Pixels.Fill(0x40);
            return true;
        };

        src.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        uint nodeId = await src.WaitForNodeIdAsync(cts.Token);

        await using var cap = new PipeWireVideoCapture(ctx, "pwnet-surface-reneg-sink");

        var before = new Tally();
        var afterReneg = new Tally();
        bool renegotiated = false;
        var states = new ConcurrentQueue<PipeWireStreamState>();

        cap.FrameReady += (_, _) =>
        {
            if (Volatile.Read(ref renegotiated))
            {
                afterReneg.Increment();
            }
            else
            {
                before.Increment();
            }
        };

        cap.Connect(
            PipeWireTarget.Id(nodeId),
            new() { PreferredFormats = [PixelFormat.Bgra] },
            TestContext.CancellationToken
        );
        await cap.WaitForStreamingAsync(cts.Token);
        _ = await before.AtLeast(1).Within(TimeSpan.FromSeconds(5), cts.Token);

        Assert.IsGreaterThan(
            0,
            before.Value,
            "no frame arrived before the renegotiation, so there was nothing to interrupt"
        );

        cap.StateChanged += (_, state) => states.Enqueue(state.Current);
        Volatile.Write(ref renegotiated, true);

        // A range the producer's own 320x240 sits inside, so the peer can re-settle on what it
        // already has. What is being tested is that the offer goes out and the link comes back,
        // not that the producer can be made to change size.
        PixelFormat[] formats = [PixelFormat.Bgra];
        Assert.IsTrue(
            cap.RequestFormat(formats, 160, 120),
            "the renegotiation offer was refused outright"
        );

        // Survived means frames resume. A renegotiation takes the peer through a new format and new
        // buffers, which under load takes longer than any fixed window this used to assume (600 ms,
        // once too short on the lab box); a stream that did not survive never delivers again,
        // however long this waits.
        _ = await afterReneg.AtLeast(1).Within(TimeSpan.FromSeconds(10), cts.Token);

        Assert.IsGreaterThan(
            0,
            afterReneg.Value,
            "no frame arrived in 10 s after a renegotiation request, so the stream did not survive it; "
                + $"states since: {string.Join(" -> ", states)}"
        );
    }

    [TestMethod]
    [TestCategory("RequiresGStreamer")]
    public async Task AMemFdFrame_MapsToItsOwnPixelsAtItsOffset()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40), TimeProvider.System);
        (PipeWireContext ctx, GstTestSource src) = await SourceAsync("pwnet-surface-memfd");
        await using (ctx)
        await using (src)
        {
            var mapped = new Tally();
            int other = 0;
            var failures = new List<string>();

            await using var cap = new PipeWireVideoCapture(ctx, "pwnet-surface-memfd-sink");
            cap.FrameReady += (_, f) =>
            {
                if (f.Pixels.IsEmpty)
                {
                    return;
                }

                if (f.BufferType != PipeWireBufferType.SharedMemory || f.Planes[0].Fd < 0)
                {
                    Interlocked.Increment(ref other);
                    return;
                }

                string? wrong = GraphSurfaceTests.CompareMappedPixels(f);
                if (wrong is null)
                {
                    mapped.Increment();
                }
                else
                {
                    lock (failures)
                    {
                        failures.Add(wrong);
                    }
                }
            };

            cap.Connect(
                PipeWireTarget.Id(src.NodeId),
                cancellationToken: TestContext.CancellationToken
            );
            await cap.WaitForStreamingAsync(cts.Token);
            _ = await mapped.AtLeast(6).Within(TimeSpan.FromSeconds(10), cts.Token);

            lock (failures)
            {
                Assert.IsEmpty(failures, string.Join("; ", failures.Distinct()));
            }

            Assert.IsGreaterThan(
                5,
                mapped.Value,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"only {mapped.Value} MemFd frames were mapped ({other} frames of another type), so GStreamer's memfd path was not exercised"
                )
            );
        }
    }

    [TestMethod]
    [TestCategory("RequiresGStreamer")]
    public async Task ADriverCapture_CanTriggerItsOwnCycles()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40), TimeProvider.System);
        (PipeWireContext ctx, GstTestSource src) = await SourceAsync("pwnet-surface-pull");
        await using (ctx)
        await using (src)
        {
            var commands = new ConcurrentBag<SpaNodeCommand>();
            int frames = 0;

            await using var cap = new PipeWireVideoCapture(ctx, "pwnet-surface-pull-sink");

            // Subscribed before connecting on purpose: that ordering silently failed when the hook
            // was installed on subscription rather than at core creation.
            cap.CommandReceived += (_, command) => commands.Add(command);
            cap.FrameReady += (_, _) => Interlocked.Increment(ref frames);

            cap.Connect(
                PipeWireTarget.Id(src.NodeId),
                new() { Driver = true },
                TestContext.CancellationToken
            );
            await cap.WaitForStreamingAsync(cts.Token);

            // Pulled by hand, the way upstream's pull example does from a timer.
            for (int i = 0; i < 10; i++)
            {
                cap.TriggerCycle();
                await Task.Delay(TimeSpan.FromMilliseconds(40), TimeProvider.System, cts.Token);
            }

            Assert.IsGreaterThan(0, Volatile.Read(ref frames), "no frames arrived while pulling");

            // The subscription above collected commands and nothing looked at them, which meant the
            // dispatch could have delivered nothing at all and this still passed. A stream that
            // reached Streaming has been commanded to start.
            SpaNodeCommand[] seen = [.. commands];
            Assert.IsTrue(
                seen.Contains(SpaNodeCommand.Start),
                "a streaming pull-mode capture reported no Start command; got: "
                    + string.Join(", ", seen.Select(c => c.ToString()).Distinct())
            );
        }
    }

    private static async Task<(PipeWireContext Ctx, GstTestSource Src)> SourceAsync(string name)
    {
        GstTestSource.RequireGStreamer();
        var ctx = new PipeWireContext(name, ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync();
        GstTestSource src = await GstTestSource.StartAsync(
            ctx,
            name + "-src",
            Pipeline,
            mediaClass: "Video/Source"
        );
        return (ctx, src);
    }
}
