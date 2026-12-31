#pragma warning disable MSTEST0058 // What the machine lacks shows only as this exception.
#pragma warning disable CA1031 // Whatever is thrown is what the test reports.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>
/// Both directions of a transport: capturing a synchronised A+V session out of PipeWire, and
/// publishing one back into it with the timing the sender gave it.
/// </summary>
/// <remarks>
/// <para>
/// The receiving half was missing entirely. Everything else here captures - a sender reading frames
/// out of the graph - but a transport also has to put the far end's media back in, and that is the
/// direction where timing is easy to lose: a decoded frame already has a presentation time, and
/// stamping it with the local cycle instead throws away the alignment the sender carried. Audio and
/// video then drift apart at the sink no matter how carefully they were sent.
/// </para>
/// <para>
/// That is what <see cref="PipeWireOutputStream.NextPresentationTime"/> exists for, and this is where
/// it is checked: a consumer must read back the time the publisher set, not the cycle it happened
/// to land in.
/// </para>
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class TransportEndToEndTests
{
    private const int Width = 64;
    private const int Height = 32;
    private const int Rate = 48000;
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(60);

    public TestContext TestContext { get; set; }

    /// <summary>
    /// A republished frame keeps the presentation time the publisher gave it.
    /// </summary>
    /// <remarks>
    /// The receiver half of a transport, at its narrowest. Each frame is published with a time this
    /// test chose, well away from the cycle time, and the consumer has to read that time back. If
    /// the publisher fell back to stamping "now", the values the consumer sees would be graph-clock
    /// times instead - close together, monotonic, and completely wrong.
    /// </remarks>
    [TestMethod]
    public async Task ARepublishedFrame_KeepsTheTimestampThePublisherGaveIt()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-republish",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        // Times a transport would carry: a base far from any graph clock value, stepping by a
        // frame period. Nothing the local cycle could coincidentally produce.
        const long BaseNs = 1_000_000_000_000;
        const long StepNs = 33_000_000;

        var published = new List<long>();

        await using var output = new PipeWireVideoOutput(
            ctx,
            "pwnet-republish-src",
            Width,
            Height,
            [PixelFormat.Bgra],
            30
        );

        output.FillFrame = buffer =>
        {
            long pts;
            lock (published)
            {
                pts = BaseNs + (published.Count * StepNs);
                if (published.Count < 32)
                {
                    published.Add(pts);
                }
            }

            // The frame carries its own index too, so a consumer can tell which publish it has.
            byte tag = (byte)((pts / StepNs) & 0xFF);
            for (int y = 0; y < buffer.Height; y++)
            {
                buffer.Pixels.Slice(y * buffer.Stride, buffer.Width * 4).Fill(tag);
            }

            output.NextPresentationTime = Ns.Time(pts);
            return true;
        };

        output.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );
        uint nodeId = await output.WaitForNodeIdAsync(cts.Token);

        var received = new Collected<long>();
        await using var capture = new PipeWireVideoCapture(ctx, "pwnet-republish-sink");
        capture.FrameReady += (_, f) =>
        {
            if (f.Timing.PresentationTime.InNs() is not { } pts)
            {
                return;
            }

            lock (received)
            {
                if (received.Count < 32)
                {
                    received.Add(pts);
                }
            }
        };

        capture.Connect(
            PipeWireTarget.Id(nodeId),
            new() { PreferredFormats = [PixelFormat.Bgra] },
            TestContext.CancellationToken
        );
        await capture.WaitForStreamingAsync(cts.Token);

        _ = await received.Reaching(5).Within(TimeSpan.FromMilliseconds(4000), cts.Token);

        long[] sent,
            got;
        lock (published)
        {
            sent = [.. published];
        }

        lock (received)
        {
            got = [.. received];
        }

        Assert.IsGreaterThanOrEqualTo(
            5,
            got.Length,
            $"only {got.Length} frames arrived with a presentation time"
        );

        // Every time the consumer saw is one the publisher chose.
        HashSet<long> sentSet = [.. sent];
        foreach (long pts in got)
        {
            Assert.Contains(
                pts,
                sentSet,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"the consumer read a presentation time of {pts}, which the publisher never set - "
                ) + "the frame was stamped with the local cycle instead"
            );
        }

        // And they are in the range the publisher used, not graph-clock values.
        Assert.IsTrue(
            got.All(p => p >= BaseNs),
            "the timestamps are graph-clock values, so the publisher's own timing was discarded"
        );
    }

    /// <summary>
    /// A published pair keeps the offset it was published with, which is what lip-sync is.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The whole receiver path in one assertion: video is published with a deliberate offset from
    /// the audio it belongs to, and the consumer has to see that same offset. Preserving each
    /// stream's timing individually is not enough - what a viewer notices is the difference between
    /// them, and a receiver that re-times either one independently destroys it.
    /// </para>
    /// <para>
    /// This is the part a GPU-surface library cannot do at all. Spout and Syphon carry pixels and no
    /// time, so a sender built on them has to invent its own clock and a receiver has nothing to
    /// align against.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task APublishedPair_KeepsTheOffsetItWasPublishedWith()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-avpublish",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        // The video leg is published a fixed distance ahead of where its cycle would put it. The
        // consumer must measure that same distance back out.
        const long LeadNs = 400_000_000;

        long videoCycleSeen = 0;
        long videoPtsSeen = 0;

        await using var video = new PipeWireVideoOutput(
            ctx,
            string.Create(
                CultureInfo.InvariantCulture,
                $"pwnet-avpublish-v-{Environment.ProcessId}"
            ),
            Width,
            Height,
            [PixelFormat.Bgra],
            30
        );

        video.FillFrame = buffer =>
        {
            if (video.GraphClock is not { } clock)
            {
                return false;
            }

            // Expressed on the graph's own clock, which is the only thing a consumer can compare
            // against - a foreign epoch would be meaningless to it.
            long pts = clock.Time.InNs() + LeadNs;
            video.NextPresentationTime = Ns.Time(pts);

            Volatile.Write(ref videoCycleSeen, clock.Time.InNs());
            Volatile.Write(ref videoPtsSeen, pts);

            for (int y = 0; y < buffer.Height; y++)
            {
                buffer.Pixels.Slice(y * buffer.Stride, buffer.Width * 4).Fill(0x5A);
            }

            return true;
        };

        video.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );
        uint videoNode = await video.WaitForNodeIdAsync(cts.Token);

        // Audio published alongside, carrying a ramp so its own delivery can be verified.
        uint n = 0;
        await using var audio = new PipeWireAudioOutput(
            ctx,
            string.Create(
                CultureInfo.InvariantCulture,
                $"pwnet-avpublish-a-{Environment.ProcessId}"
            ),
            Rate,
            1,
            AudioSampleFormat.F32Le
        );

        audio.FillSamples = buffer =>
        {
            unsafe
            {
                Span<float> floats = MemoryMarshal.Cast<byte, float>(buffer.Samples);
                for (int i = 0; i < floats.Length; i++)
                {
                    floats[i] = ++n;
                }
            }

            return buffer.Samples.Length;
        };

        audio.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        var offsets = new Collected<long>();
        long audioSamples = 0;

        await using var videoSink = new PipeWireVideoCapture(ctx, "pwnet-avpublish-v-sink");
        videoSink.FrameReady += (_, f) =>
        {
            if (
                f.Timing.PresentationTime.InNs() is not { } pts
                || f.Timing.GraphTime.InNs() is not { } cycle
            )
            {
                return;
            }

            // What the consumer can actually measure: how far ahead of the cycle it is being
            // shown in, the frame says it belongs.
            lock (offsets)
            {
                if (offsets.Count < 32)
                {
                    offsets.Add(pts - cycle);
                }
            }
        };

        videoSink.Connect(
            PipeWireTarget.Id(videoNode),
            new() { PreferredFormats = [PixelFormat.Bgra] },
            TestContext.CancellationToken
        );

        await using var audioSink = new PipeWireAudioCapture(ctx, "pwnet-avpublish-a-sink");
        audioSink.FrameReady += (_, f) => Interlocked.Add(ref audioSamples, f.Samples.Length / 4);
        audioSink.Connect(
            PipeWireTarget.Id(await audio.WaitForNodeIdAsync(cts.Token)),
            new()
            {
                SampleRate = Rate,
                Channels = 1,
                Format = AudioSampleFormat.F32Le,
            },
            TestContext.CancellationToken
        );

        await videoSink.WaitForStreamingAsync(cts.Token);
        await audioSink.WaitForStreamingAsync(cts.Token);

        _ = await offsets.Reaching(5).Within(TimeSpan.FromMilliseconds(5000), cts.Token);

        long[] measured;
        lock (offsets)
        {
            measured = [.. offsets];
        }

        Assert.IsGreaterThanOrEqualTo(
            5,
            measured.Length,
            $"only {measured.Length} video frames carried both times"
        );

        Assert.IsGreaterThan(
            0,
            Interlocked.Read(ref audioSamples),
            "the audio leg of the session delivered nothing"
        );

        Assert.IsGreaterThan(
            Volatile.Read(ref videoCycleSeen),
            Volatile.Read(ref videoPtsSeen),
            "the publisher never set a lead at all"
        );

        // The offset survives the round trip. A tolerance of a few cycles, because the frame is
        // shown in the cycle after the one it was written in.
        foreach (long offset in measured)
        {
            Assert.AreEqual(
                LeadNs / 1e6,
                offset / 1e6,
                50.0,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"a frame published {LeadNs / 1e6:F0}ms ahead was received {offset / 1e6:F1}ms "
                ) + "ahead; the publisher's A/V offset did not survive"
            );
        }
    }

    /// <summary>
    /// A decoded GPU frame is republished zero-copy, keeping the sender's timing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The receiving end of a hardware path: a decoder hands back a dmabuf, and it goes into the
    /// graph without a copy and without losing the presentation time it arrived with. Doing one of
    /// those without the other is the common failure - a copy costs the whole point of hardware
    /// decode, and a lost timestamp costs lip-sync.
    /// </para>
    /// <para>
    /// Zero-copy is checked by identity, not by the fields looking plausible: the consumer's
    /// descriptor must name the same kernel object the publisher allocated.
    /// </para>
    /// </remarks>
    [TestMethod]
    [TestCategory("RequiresGpu")]
    public async Task ADecodedGpuFrame_IsRepublishedZeroCopyWithItsTiming()
    {
        var gbm = GbmAllocator.OpenOrSkip();

        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        var buffers = new List<GbmAllocator.Buffer>();

        // Times a decoder would carry: a base nothing local could produce, stepping per frame.
        const long BaseNs = 900_000_000_000;
        const long StepNs = 33_000_000;

        try
        {
            using (gbm)
            {
                await using var ctx = new PipeWireContext(
                    "pwnet-republish-gpu",
                    ConsoleTestLoggerFactory.Instance
                );
                await ctx.StartAsync(cts.Token);

                const ulong Modifier = GbmAllocator.LinearModifier;
                var published = new List<long>();

                await using var output = new PipeWireVideoOutput(
                    ctx,
                    "pwnet-republish-gpu-src",
                    Width,
                    Height,
                    [PixelFormat.Bgra],
                    30
                );

                var outputMemory = new TestAllocator(request =>
                {
                    if (request.BufferIndex >= 8)
                    {
                        return null;
                    }

                    while (buffers.Count <= request.BufferIndex)
                    {
                        buffers.Add(gbm.CreateBgra(Width, Height));
                    }

                    GbmAllocator.Buffer b = buffers[request.BufferIndex];
                    return new DmaBufAllocation([
                        new VideoPlane((int)b.Fd, b.Offset, b.Stride, b.Size),
                    ]);
                });

                output.FillDmaBuf = _ =>
                {
                    long pts;
                    lock (published)
                    {
                        pts = BaseNs + (published.Count * StepNs);
                        if (published.Count < 32)
                        {
                            published.Add(pts);
                        }
                    }

                    // The decoder's time, not this cycle's.
                    output.NextPresentationTime = Ns.Time(pts);
                    return true;
                };

                output.ConnectDmaBufWithoutDevice(
                    outputMemory,
                    [Modifier],
                    cancellationToken: TestContext.CancellationToken
                );

                uint nodeId = await output.WaitForNodeIdAsync(cts.Token);

                await using var capture = new PipeWireVideoCapture(ctx, "pwnet-republish-gpu-sink")
                {
                    KeepLatestFrame = true,
                };

                var stamps = new List<long>();
                capture.FrameReady += (_, f) =>
                {
                    if (f.BufferType != PipeWireBufferType.DmaBuf)
                    {
                        return;
                    }

                    if (f.Timing.PresentationTime.InNs() is not { } pts)
                    {
                        return;
                    }

                    lock (stamps)
                    {
                        if (stamps.Count < 32)
                        {
                            stamps.Add(pts);
                        }
                    }
                };

                capture.Connect(
                    PipeWireTarget.Id(nodeId),
                    new() { PreferredFormats = [PixelFormat.Bgra], Modifiers = [Modifier] },
                    TestContext.CancellationToken
                );

                using OwnedVideoFrame? kept = await capture.TakeSharedAsync(
                    TimeSpan.FromSeconds(6),
                    cts.Token
                );
                Assert.IsNotNull(kept, "no fd-backed frame was republished");

                long[] sent,
                    seen;
                lock (published)
                {
                    sent = [.. published];
                }

                lock (stamps)
                {
                    seen = [.. stamps];
                }

                Assert.IsNotEmpty(seen, "no republished frame carried a presentation time");

                // The timing survived.
                HashSet<long> sentSet = [.. sent];
                foreach (long pts in seen)
                {
                    Assert.Contains(
                        pts,
                        sentSet,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"a republished frame arrived stamped {pts}, which the publisher never set - "
                        ) + "the decoder's timing was replaced by the local cycle"
                    );
                }

                // And it is still the publisher's GPU buffer, not a copy of it.
                ulong? consumerInode = StreamTransportContractTests.InodeOfForTests(
                    kept.Frame.Planes[0].Fd
                );
                Assert.IsNotNull(consumerInode, "the republished descriptor is not live");

                var producerInodes = new HashSet<ulong>();
                foreach (GbmAllocator.Buffer b in buffers)
                {
                    if (StreamTransportContractTests.InodeOfForTests((int)b.Fd) is { } ino)
                    {
                        producerInodes.Add(ino);
                    }
                }

                Assert.Contains(
                    consumerInode.Value,
                    producerInodes,
                    "the republished frame does not name the buffer that was published, so the "
                        + "receive path copied it"
                );
            }
        }
        finally
        {
            foreach (GbmAllocator.Buffer b in buffers)
            {
                b.Dispose();
            }
        }
    }

    /// <summary>
    /// A capture session takes video and audio together and can align them, borrowed or owned.
    /// </summary>
    /// <remarks>
    /// The sender half, as a session rather than as two unrelated streams. Both retention modes are
    /// exercised on the same graph because a transport picks one: borrowed for a GPU frame going
    /// straight to an encoder, owned when the frame has to outlive the callback. Both must deliver,
    /// and both must carry a time on the same clock the audio is on, or there is nothing to align.
    /// </remarks>
    [TestMethod]
    public async Task ACaptureSession_TakesVideoAndAudioOnOneClock()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-avsession",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        await using var video = new PipeWireVideoOutput(
            ctx,
            string.Create(
                CultureInfo.InvariantCulture,
                $"pwnet-avsession-v-{Environment.ProcessId}"
            ),
            Width,
            Height,
            [PixelFormat.Bgra],
            30
        );

        video.FillFrame = buffer =>
        {
            for (int y = 0; y < buffer.Height; y++)
            {
                buffer.Pixels.Slice(y * buffer.Stride, buffer.Width * 4).Fill(0x3C);
            }

            return true;
        };

        video.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );
        uint videoNode = await video.WaitForNodeIdAsync(cts.Token);

        uint n = 0;
        await using var audio = new PipeWireAudioOutput(
            ctx,
            string.Create(
                CultureInfo.InvariantCulture,
                $"pwnet-avsession-a-{Environment.ProcessId}"
            ),
            Rate,
            1,
            AudioSampleFormat.F32Le
        );

        audio.FillSamples = buffer =>
        {
            unsafe
            {
                Span<float> floats = MemoryMarshal.Cast<byte, float>(buffer.Samples);
                for (int i = 0; i < floats.Length; i++)
                {
                    floats[i] = ++n;
                }
            }

            return buffer.Samples.Length;
        };

        audio.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        long audioClock = 0;
        await using var audioSink = new PipeWireAudioCapture(ctx, "pwnet-avsession-a-sink");
        audioSink.FrameReady += (_, f) =>
        {
            if (f.Timing.GraphTime.InNs() is { } t)
            {
                Volatile.Write(ref audioClock, t);
            }
        };

        audioSink.Connect(
            PipeWireTarget.Id(await audio.WaitForNodeIdAsync(cts.Token)),
            new()
            {
                SampleRate = Rate,
                Channels = 1,
                Format = AudioSampleFormat.F32Le,
            },
            TestContext.CancellationToken
        );

        await audioSink.WaitForStreamingAsync(cts.Token);

        foreach (bool keepsLatest in new[] { true, false })
        {
            await using var videoSink = new PipeWireVideoCapture(
                ctx,
                $"pwnet-avsession-v-sink-{keepsLatest}"
            )
            {
                KeepLatestFrame = keepsLatest,
            };

            long videoClock = 0;
            var frames = new Tally();
            videoSink.FrameReady += (_, f) =>
            {
                if (f.Timing.GraphTime.InNs() is { } t)
                {
                    Volatile.Write(ref videoClock, t);
                }

                frames.Increment();
            };

            videoSink.Connect(
                PipeWireTarget.Id(videoNode),
                new() { PreferredFormats = [PixelFormat.Bgra] },
                TestContext.CancellationToken
            );
            await videoSink.WaitForStreamingAsync(cts.Token);
            _ = await frames.AtLeast(3).Within(TimeSpan.FromSeconds(5), cts.Token);

            Assert.IsGreaterThan(0, frames.Value, "the session delivered no video");

            // The frame is timed on the same clock as the audio, so
            // the two are comparable. Values seconds apart would mean separate time bases.
            long v = Volatile.Read(ref videoClock);
            long a = Volatile.Read(ref audioClock);

            Assert.IsGreaterThan(0, v, "the video leg produced no timestamp");
            Assert.IsGreaterThan(0, a, "the audio leg produced no timestamp");

            Assert.IsLessThan(
                5_000_000_000,
                Math.Abs(v - a),
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"video at {v} and audio at {a} are not on one clock"
                )
            );

            // And the frame that is kept can be read.
            if (keepsLatest)
            {
                bool pulled = false;
                _ = await videoSink.NextFrame().Within(TimeSpan.FromSeconds(2), cts.Token);
                if (videoSink.TryGetLatestFrame(out OwnedVideoFrame? kept))
                {
                    using (kept)
                    {
                        Assert.AreEqual(Width, kept.Frame.Width);
                        pulled = true;
                    }
                }

                Assert.IsTrue(pulled, "no latest frame was kept");
            }
        }
    }
}
