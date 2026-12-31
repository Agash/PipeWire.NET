#pragma warning disable CA1502 // The loop is one scenario, told from its origin to its end.
#pragma warning disable MSTEST0058 // What the machine lacks shows only as this exception.
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>
/// The whole transport loop: capture audio and video out of the graph, republish both, and capture
/// again at the far end.
/// </summary>
/// <remarks>
/// <para>
/// Every other test here covers one leg or one direction. This is the shape a transport actually
/// runs - media leaves the graph, passes through something, and comes back in - and what matters at
/// the end is whether it is still the same media, still aligned.
/// </para>
/// <para>
/// The video leg is a real DMA-BUF on both hops, so the loop is zero-copy in both directions rather
/// than only outbound. The audio leg carries a counter so loss or reordering is visible rather than
/// merely plausible. The A/V offset is measured after the round trip, which is the only place a
/// viewer would notice it.
/// </para>
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[TestCategory("RequiresGpu")]
[SupportedOSPlatform("linux")]
public sealed class TransportRoundTripTests
{
    private const int Width = 64;
    private const int Height = 32;
    private const int Rate = 48000;
    private const int PoolCap = 8;

    /// <summary>How far ahead of its cycle the origin publishes, for the loop to preserve.</summary>
    private const long LeadNs = 250_000_000;
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(90);

    public TestContext TestContext { get; set; }

    /// <summary>
    /// Content and alignment both survive a full capture, republish and recapture.
    /// </summary>
    [TestMethod]
    public async Task TheFullTransportLoop_PreservesContentAndAlignment()
    {
        using var gbm = GbmAllocator.OpenOrSkip();

        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        var originBuffers = new List<GbmAllocator.Buffer>();
        var relayBuffers = new List<GbmAllocator.Buffer>();

        try
        {
            await using var ctx = new PipeWireContext(
                "pwnet-loop",
                ConsoleTestLoggerFactory.Instance
            );
            await ctx.StartAsync(cts.Token);

            const ulong Modifier = GbmAllocator.LinearModifier;

            // - The origin, as a sender would capture from -
            await using var originVideo = new PipeWireVideoOutput(
                ctx,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"pwnet-loop-v0-{Environment.ProcessId}"
                ),
                Width,
                Height,
                [PixelFormat.Bgra],
                30
            );

            var originVideoMemory = new TestAllocator(request =>
            {
                if (request.BufferIndex >= PoolCap)
                {
                    return null;
                }

                while (originBuffers.Count <= request.BufferIndex)
                {
                    originBuffers.Add(gbm.CreateBgra(Width, Height));
                }

                GbmAllocator.Buffer b = originBuffers[request.BufferIndex];
                return new DmaBufAllocation([
                    new VideoPlane((int)b.Fd, b.Offset, b.Stride, b.Size),
                ]);
            });

            originVideo.FillDmaBuf = _ =>
            {
                if (originVideo.GraphClock is { } clock)
                {
                    originVideo.NextPresentationTime = Ns.Time(clock.Time.InNs() + LeadNs);
                }

                return true;
            };

            originVideo.ConnectDmaBufWithoutDevice(
                originVideoMemory,
                [Modifier],
                cancellationToken: TestContext.CancellationToken
            );
            uint originVideoNode = await originVideo.WaitForNodeIdAsync(cts.Token);

            uint sample = 0;
            await using var originAudio = new PipeWireAudioOutput(
                ctx,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"pwnet-loop-a0-{Environment.ProcessId}"
                ),
                Rate,
                1,
                AudioSampleFormat.F32Le
            );

            originAudio.FillSamples = buffer =>
            {
                unsafe
                {
                    Span<float> floats = MemoryMarshal.Cast<byte, float>(buffer.Samples);
                    for (int i = 0; i < floats.Length; i++)
                    {
                        floats[i] = ++sample;
                    }
                }

                return buffer.Samples.Length;
            };

            originAudio.Connect(
                options: new() { AutoConnect = false },
                cancellationToken: TestContext.CancellationToken
            );

            // - The relay: takes both in and puts both back -
            long relayPts = 0;
            var relayAudio = new ConcurrentQueue<float>();

            await using var relayVideoIn = new PipeWireVideoCapture(ctx, "pwnet-loop-v-relay-in");
            relayVideoIn.FrameReady += (_, f) =>
            {
                if (f.Timing.PresentationTime.InNs() is { } pts)
                {
                    Volatile.Write(ref relayPts, pts);
                }
            };

            relayVideoIn.Connect(
                PipeWireTarget.Id(originVideoNode),
                new() { PreferredFormats = [PixelFormat.Bgra], Modifiers = [Modifier] },
                TestContext.CancellationToken
            );

            await using var relayAudioIn = new PipeWireAudioCapture(ctx, "pwnet-loop-a-relay-in");
            relayAudioIn.FrameReady += (_, f) =>
            {
                if (relayAudio.Count > 40000)
                {
                    return;
                }

                unsafe
                {
                    foreach (float v in MemoryMarshal.Cast<byte, float>(f.Samples))
                    {
                        relayAudio.Enqueue(v);
                    }
                }
            };

            relayAudioIn.Connect(
                PipeWireTarget.Id(await originAudio.WaitForNodeIdAsync(cts.Token)),
                new()
                {
                    SampleRate = Rate,
                    Channels = 1,
                    Format = AudioSampleFormat.F32Le,
                },
                TestContext.CancellationToken
            );

            await relayVideoIn.WaitForStreamingAsync(cts.Token);
            await relayAudioIn.WaitForStreamingAsync(cts.Token);

            await using var relayVideoOut = new PipeWireVideoOutput(
                ctx,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"pwnet-loop-v1-{Environment.ProcessId}"
                ),
                Width,
                Height,
                [PixelFormat.Bgra],
                30
            );

            var relayVideoOutMemory = new TestAllocator(request =>
            {
                if (request.BufferIndex >= PoolCap)
                {
                    return null;
                }

                while (relayBuffers.Count <= request.BufferIndex)
                {
                    relayBuffers.Add(gbm.CreateBgra(Width, Height));
                }

                GbmAllocator.Buffer b = relayBuffers[request.BufferIndex];
                return new DmaBufAllocation([
                    new VideoPlane((int)b.Fd, b.Offset, b.Stride, b.Size),
                ]);
            });

            relayVideoOut.FillDmaBuf = _ =>
            {
                // Carrying the time the frame arrived with is what makes this a transport rather
                // than a second, unrelated source.
                long pts = Volatile.Read(ref relayPts);
                if (pts <= 0)
                {
                    return false;
                }

                relayVideoOut.NextPresentationTime = Ns.Time(pts);
                return true;
            };

            relayVideoOut.ConnectDmaBufWithoutDevice(
                relayVideoOutMemory,
                [Modifier],
                cancellationToken: TestContext.CancellationToken
            );
            uint relayVideoNode = await relayVideoOut.WaitForNodeIdAsync(cts.Token);

            await using var relayAudioOut = new PipeWireAudioOutput(
                ctx,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"pwnet-loop-a1-{Environment.ProcessId}"
                ),
                Rate,
                1,
                AudioSampleFormat.F32Le
            );

            relayAudioOut.FillSamples = buffer =>
            {
                unsafe
                {
                    Span<float> floats = MemoryMarshal.Cast<byte, float>(buffer.Samples);
                    for (int i = 0; i < floats.Length; i++)
                    {
                        floats[i] = relayAudio.TryDequeue(out float v) ? v : 0f;
                    }
                }

                return buffer.Samples.Length;
            };

            relayAudioOut.Connect(
                options: new() { AutoConnect = false },
                cancellationToken: TestContext.CancellationToken
            );

            // - The far end -
            var offsets = new Collected<long>();
            int dmaBufOut = 0;

            await using var finalVideo = new PipeWireVideoCapture(ctx, "pwnet-loop-v-out");
            finalVideo.FrameReady += (_, f) =>
            {
                if (f.BufferType == PipeWireBufferType.DmaBuf)
                {
                    Interlocked.Increment(ref dmaBufOut);
                }

                if (
                    f.Timing.PresentationTime.InNs() is not { } pts
                    || f.Timing.GraphTime.InNs() is not { } cycle
                )
                {
                    return;
                }

                lock (offsets)
                {
                    if (offsets.Count < 32)
                    {
                        offsets.Add(pts - cycle);
                    }
                }
            };

            finalVideo.Connect(
                PipeWireTarget.Id(relayVideoNode),
                new() { PreferredFormats = [PixelFormat.Bgra], Modifiers = [Modifier] },
                TestContext.CancellationToken
            );

            var audioOut = new List<float>();
            var audioHeard = new Tally();
            await using var finalAudio = new PipeWireAudioCapture(ctx, "pwnet-loop-a-out");
            finalAudio.FrameReady += (_, f) =>
            {
                lock (audioOut)
                {
                    if (audioOut.Count > 20000)
                    {
                        return;
                    }

                    unsafe
                    {
                        foreach (float v in MemoryMarshal.Cast<byte, float>(f.Samples))
                        {
                            audioOut.Add(v);
                            if (v != 0f)
                            {
                                audioHeard.Increment();
                            }
                        }
                    }
                }
            };

            finalAudio.Connect(
                PipeWireTarget.Id(await relayAudioOut.WaitForNodeIdAsync(cts.Token)),
                new()
                {
                    SampleRate = Rate,
                    Channels = 1,
                    Format = AudioSampleFormat.F32Le,
                },
                TestContext.CancellationToken
            );

            await finalVideo.WaitForStreamingAsync(cts.Token);
            await finalAudio.WaitForStreamingAsync(cts.Token);

            // Until frames and audio have made it round the loop, counted from the first real
            // sample: the relay can play silence before the origin's audio reaches it.
            _ = await Task.WhenAll(offsets.Reaching(5), audioHeard.AtLeast(600))
                .Within(TimeSpan.FromSeconds(5), cts.Token);

            long[] measured;
            float[] heard;
            lock (offsets)
            {
                measured = [.. offsets];
            }

            lock (audioOut)
            {
                heard = [.. audioOut];
            }

            Assert.IsGreaterThan(
                0,
                Volatile.Read(ref dmaBufOut),
                "the far end received no DMA-BUF frames, so the loop fell back to host memory"
            );

            Assert.IsGreaterThanOrEqualTo(
                3,
                measured.Length,
                $"only {measured.Length} frames completed the loop"
            );

            foreach (long offset in measured)
            {
                Assert.AreEqual(
                    LeadNs / 1e6,
                    offset / 1e6,
                    80.0,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"a frame published {LeadNs / 1e6:F0}ms ahead came out {offset / 1e6:F1}ms ahead; "
                    ) + "the round trip lost the A/V alignment"
                );
            }

            int start = 0;
            while (start < heard.Length && heard[start] == 0f)
            {
                start++;
            }

            Assert.IsGreaterThan(
                500,
                heard.Length - start,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"only {heard.Length - start} audio samples completed the loop"
                )
            );

            int breaks = 0;
            for (int i = start + 1; i < heard.Length; i++)
            {
                // A zero means the relay queue ran dry, which is starvation rather than corruption.
                if (heard[i] == 0f)
                {
                    break;
                }

                if (heard[i] != heard[i - 1] + 1f)
                {
                    breaks++;
                }
            }

            Assert.IsLessThanOrEqualTo(
                2,
                breaks,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"the audio ramp broke {breaks} times across the loop, so samples were lost or "
                ) + "reordered in transit"
            );
        }
        finally
        {
            foreach (GbmAllocator.Buffer b in originBuffers)
            {
                b.Dispose();
            }

            foreach (GbmAllocator.Buffer b in relayBuffers)
            {
                b.Dispose();
            }
        }
    }
}
