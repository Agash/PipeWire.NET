#pragma warning disable MSTEST0058 // What the machine lacks shows only as this exception.
#pragma warning disable CA1031 // Whatever is thrown is what the test reports.
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>
/// Explicit synchronization end to end: a <see cref="PipeWireVideoOutput"/> publishing with
/// timeline metadata and descriptors, consumed by a <see cref="PipeWireVideoCapture"/> that waits
/// on acquire points and signals release points. This proves the transport (points and timeline
/// descriptors flow), the metadata contract (stamped points arrive intact), and the full
/// handshake (buffers recycle, so every release was signalled). The timelines are DRM syncobjs,
/// created by the library or by the app; GPU-time ordering beyond that needs a GPU engine, and a
/// thread signalling the app's timeline late stands in for one. Inconclusive where there is no
/// render node or libgbm, like the plain dmabuf round-trip.
/// </summary>
[TestClass]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[TestCategory("RequiresGpu")]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class ExplicitSyncTests : PipeWireTestBase
{
    // An explicit-sync producer serves a consumer that asks for explicit sync with timeline points, and
    // one that does not with plain buffers (the fallback pool), frames finished before they go out.
    [TestMethod]
    [DataRow(true, DisplayName = "consumer takes explicit sync")]
    [DataRow(false, DisplayName = "consumer without explicit sync")]
    public async Task SyncProducer_ServesSyncAndPlainConsumers(bool consumerSyncs)
    {
        const int Width = 320,
            Height = 240,
            PoolCap = 8;
        var gbm = GbmAllocator.OpenOrSkip();

        var buffers = new List<GbmAllocator.Buffer>();
        try
        {
            await using var ctx = new PipeWireContext("test", ConsoleTestLoggerFactory.Instance);
            await ctx.StartAsync(TestContext.CancellationToken);

            const ulong Modifier = GbmAllocator.LinearModifier;
            bool streaming = false;
            int framesConsumed = 0,
                syncFrames = 0;
            var enough = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            ulong maxAcquireSeen = 0,
                maxReleaseSeen = 0;
            long stamped = 0;

            await using var output = new PipeWireVideoOutput(
                ctx,
                "stx-sync-roundtrip",
                Width,
                Height,
                [PixelFormat.Bgra],
                30
            );
            var outputMemory = new TestAllocator(request =>
            {
                // Library-created syncobj timelines; the app only stamps points below.
                if (request.BufferIndex >= PoolCap)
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
            output.FillDmaBuf = index =>
            {
                long point = Interlocked.Increment(ref stamped);
                output.StampSyncPoints(index, (ulong)point, (ulong)point);
                return true;
            };
            output.StateChanged += (_, s) => streaming = s.Current == PipeWireStreamState.Streaming;
            output.ConnectDmaBufWithoutDevice(
                outputMemory,
                [Modifier],
                explicitSync: true,
                TestContext.CancellationToken
            );

            using var idCts = new CancellationTokenSource(
                TimeSpan.FromSeconds(10),
                TimeProvider.System
            );
            uint? nodeId = await output.WaitForNodeIdAsync(idCts.Token);

            await using var capture = new PipeWireVideoCapture(ctx, "stx-sync-roundtrip-sink");
            capture.FrameReady += (_, frame) =>
            {
                // Loop-thread serial: no synchronization needed inside the handler. The test
                // method below reads through Volatile after the observation window.
                framesConsumed++;
                if (frame.SyncTimeline is not { } timeline)
                {
                    return;
                }

                syncFrames++;
                if (timeline.AcquirePoint == 0 || timeline.ReleasePoint == 0)
                {
                    return;
                }

                if (timeline.AcquirePoint > maxAcquireSeen)
                {
                    maxAcquireSeen = timeline.AcquirePoint;
                }

                if (timeline.ReleasePoint > maxReleaseSeen)
                {
                    maxReleaseSeen = timeline.ReleasePoint;
                }

                if (syncFrames >= 10)
                {
                    enough.TrySetResult();
                }
            };
            capture.Connect(
                PipeWireTarget.Id(nodeId.Value),
                new()
                {
                    PreferredFormats = [PixelFormat.Bgra],
                    Modifiers = [Modifier],
                    RequestExplicitSync = consumerSyncs,
                },
                TestContext.CancellationToken
            );

            // Not driven from here. This node is not the graph's driver, and pw_stream_trigger_process
            // on a node that is not one reaches the real driver as RequestProcess, which an audio
            // adapter refuses - once per call, logged as an error. The consumer drives the graph.
            // A plain consumer's frames carry no timeline, so its ten frames are counted apart.
            capture.FrameReady += (_, _) =>
            {
                if (!consumerSyncs && framesConsumed >= 10)
                {
                    enough.TrySetResult();
                }
            };
            _ = await enough.Task.Within(TimeSpan.FromSeconds(6), CancellationToken.None);

            int seen = Volatile.Read(ref framesConsumed);
            int synced = Volatile.Read(ref syncFrames);
            ulong maxAcquire = Volatile.Read(ref maxAcquireSeen);
            ulong maxRelease = Volatile.Read(ref maxReleaseSeen);

            if (!consumerSyncs)
            {
                Assert.IsGreaterThanOrEqualTo(
                    10,
                    seen,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"plain buffers flow to a consumer without sync: {seen}"
                    )
                );
                Assert.AreEqual(0, synced, "frames to a plain consumer carry no timeline");
                return;
            }

            Assert.IsGreaterThanOrEqualTo(
                10,
                synced,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"expected >=10 frames carrying timeline points, got {synced} of {seen}"
                )
            );
            Assert.IsTrue(
                maxAcquire > 0 && maxRelease > 0,
                "timeline points must arrive nonzero: the stamped sequence never reached the consumer"
            );
            Assert.IsGreaterThanOrEqualTo(
                10,
                seen,
                "flow must sustain: buffers recycle only when every release is signalled"
            );
        }
        finally
        {
            foreach (GbmAllocator.Buffer b in buffers)
            {
                b.Dispose();
            }

            gbm.Dispose();
        }
    }

    /// <summary>
    /// A borrowed frame the consumer is still holding keeps its buffer out of the producer's
    /// rotation until it is released - the release point, not the end of the cycle, decides reuse.
    /// </summary>
    /// <remarks>
    /// <para>
    /// What explicit sync is for, and what carrying the points across proves nothing about. The
    /// buffer goes back to the producer at the end of the cycle as always; what stops the producer
    /// writing into it is the release point, on a DRM syncobj timeline, which this consumer only
    /// signals when it lets the frame go. So while the frame is held, its buffer must not be
    /// delivered again, and once it is released the buffer must come back.
    /// </para>
    /// <para>
    /// Producer and consumer are on separate contexts, as they would be separate processes: the
    /// producer's release wait blocks its data loop, and on a shared one it would stall the
    /// consumer too and measure a deadlock instead of the gate. The hold is shorter than the
    /// producer's release timeout, so the producer is waiting on the syncobj when the release lands.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task AHeldFrame_KeepsItsBufferOutOfRotation_UntilItIsReleased()
    {
        // The whole pool the producer's Buffers param allows (2..16): a buffer the allocator declines
        // fails every buffer, not just itself (client-node.c do_port_use_buffers).
        const int Width = 320,
            Height = 240,
            PoolCap = 16;
        var gbm = GbmAllocator.OpenOrSkip();

        var buffers = new List<GbmAllocator.Buffer>();
        try
        {
            using var cts = new CancellationTokenSource(
                TimeSpan.FromSeconds(40),
                TimeProvider.System
            );

            await using var producerCtx = new PipeWireContext(
                "pwnet-gate-producer",
                ConsoleTestLoggerFactory.Instance
            );
            await producerCtx.StartAsync(cts.Token);
            await using var consumerCtx = new PipeWireContext(
                "pwnet-gate-consumer",
                ConsoleTestLoggerFactory.Instance
            );
            await consumerCtx.StartAsync(cts.Token);

            const ulong Modifier = GbmAllocator.LinearModifier;
            long stamped = 0;

            await using var output = new PipeWireVideoOutput(
                producerCtx,
                "pwnet-gate",
                Width,
                Height,
                [PixelFormat.Bgra],
                30
            );
            var outputMemory = new TestAllocator(request =>
            {
                if (request.BufferIndex >= PoolCap)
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
            output.FillDmaBuf = index =>
            {
                long point = Interlocked.Increment(ref stamped);
                output.StampSyncPoints(index, (ulong)point, (ulong)point);
                return true;
            };
            output.ConnectDmaBufWithoutDevice(
                outputMemory,
                [Modifier],
                explicitSync: true,
                TestContext.CancellationToken
            );
            uint nodeId = await output.WaitForNodeIdAsync(cts.Token);

            // Which buffer each delivery used, by the file of its DMA-BUF, and when it arrived.
            var deliveries = new Collected<(ulong? File, long AtTicks)>();
            ulong awaitedFile = 0;
            var cameBack = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            await using var capture = new PipeWireVideoCapture(consumerCtx, "pwnet-gate-sink")
            {
                KeepLatestFrame = true,
            };
            capture.FrameReady += (_, frame) =>
            {
                if (frame.SyncTimeline is null || frame.Planes.IsEmpty)
                {
                    return;
                }

                ulong? file = StreamTransportContractTests.InodeOfForTests(frame.Planes[0].Fd);
                lock (deliveries)
                {
                    deliveries.Add((file, TimeProvider.System.GetTimestamp()));
                }

                if (file == Interlocked.Read(ref awaitedFile))
                {
                    cameBack.TrySetResult();
                }
            };
            capture.Connect(
                PipeWireTarget.Id(nodeId),
                new()
                {
                    PreferredFormats = [PixelFormat.Bgra],
                    Modifiers = [Modifier],
                    RequestExplicitSync = true,
                },
                TestContext.CancellationToken
            );
            await capture.WaitForStreamingAsync(cts.Token);

            // Let the pool turn over so every buffer has been seen at least once.
            _ = await deliveries.Reaching(2 * PoolCap).Within(TimeSpan.FromSeconds(5), cts.Token);

            Assert.IsTrue(
                capture.TryGetLatestFrame(out OwnedVideoFrame? held),
                "no frame was kept"
            );
            Assert.IsNotNull(held);

            // The kept frame has descriptors of its own: the file behind them tells which buffer it is.
            ulong? heldFile = StreamTransportContractTests.InodeOfForTests(held.Frame.Planes[0].Fd);
            Assert.IsNotNull(heldFile, "the descriptor of the kept frame is not live");
            long heldAt = TimeProvider.System.GetTimestamp();

            // Held across many cycles at 30 fps: long enough for the producer to come round to this
            // buffer several times if the release point did not gate it.
            await Task.Delay(TimeSpan.FromMilliseconds(600), TimeProvider.System, cts.Token);

            long releasedAt = TimeProvider.System.GetTimestamp();
            Interlocked.Exchange(ref awaitedFile, heldFile.Value);
            held.Dispose();

            _ = await cameBack.Task.Within(TimeSpan.FromSeconds(5), cts.Token);

            (ulong? File, long AtTicks)[] seen;
            lock (deliveries)
            {
                seen = [.. deliveries];
            }

            Assert.IsGreaterThanOrEqualTo(
                PoolCap,
                seen.Count(d => d.AtTicks < heldAt),
                "the pool never turned over before the hold, so there is nothing to compare against"
            );

            int reusedWhileHeld = seen.Count(d =>
                d.File == heldFile && d.AtTicks > heldAt && d.AtTicks < releasedAt
            );
            Assert.AreEqual(
                0,
                reusedWhileHeld,
                "the producer wrote into a buffer the consumer was still holding - the release point did not gate reuse"
            );

            Assert.Contains(
                d => d.File == heldFile && d.AtTicks > releasedAt,
                seen,
                "the held buffer never came back after it was released - the release was not signalled"
            );
        }
        finally
        {
            foreach (GbmAllocator.Buffer b in buffers)
            {
                b.Dispose();
            }

            gbm.Dispose();
        }
    }

    /// <summary>
    /// A producer's own acquire timeline is left for the producer to signal: a frame reaches the
    /// consumer only after the app signals its acquire point, never when the fill handler returns.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The contract a GPU producer depends on. Its fill handler submits rendering and returns
    /// before the GPU has finished, and the GPU signals the acquire point when the frame is really
    /// written. If the library signalled that timeline itself when the handler returned, the
    /// consumer would read a frame still being drawn. Here a delayed signal from another thread
    /// stands in for the GPU, 150ms after each fill, so a frame that arrives before its signal is
    /// exactly that defect.
    /// </para>
    /// <para>
    /// The timelines are syncobjs the app creates and exports itself, as a Vulkan producer does,
    /// and the release side runs over them too: the consumer signals the app's release timeline and
    /// the producer waits on it, or the pool would stop turning over.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task AnAppSuppliedAcquireTimeline_IsLeftForTheAppToSignal()
    {
        if (!DrmSyncobj.IsAvailable)
        {
            Assert.Inconclusive(
                "No render node with timeline syncobjs, so the app has no timelines to supply."
            );
        }

        // The whole pool the producer's Buffers param allows (2..16): a buffer the allocator declines
        // fails every buffer, not just itself (client-node.c do_port_use_buffers).
        const int Width = 320,
            Height = 240,
            PoolCap = 16;
        var gbm = GbmAllocator.OpenOrSkip();

        var buffers = new List<GbmAllocator.Buffer>();
        var timelines = new (uint AcquireHandle, int AcquireFd, uint ReleaseHandle, int ReleaseFd)[
            PoolCap
        ];
        var signalledAt = new System.Collections.Concurrent.ConcurrentDictionary<ulong, long>();
        var arrivals = new Collected<(ulong Point, long AtTicks)>();

        try
        {
            using var cts = new CancellationTokenSource(
                TimeSpan.FromSeconds(40),
                TimeProvider.System
            );

            await using var producerCtx = new PipeWireContext(
                "pwnet-appsync-producer",
                ConsoleTestLoggerFactory.Instance
            );
            await producerCtx.StartAsync(cts.Token);
            await using var consumerCtx = new PipeWireContext(
                "pwnet-appsync-consumer",
                ConsoleTestLoggerFactory.Instance
            );
            await consumerCtx.StartAsync(cts.Token);

            const ulong Modifier = GbmAllocator.LinearModifier;
            long stamped = 0;

            var output = new PipeWireVideoOutput(
                producerCtx,
                "pwnet-appsync",
                Width,
                Height,
                [PixelFormat.Bgra],
                30
            );
            try
            {
                var outputMemory = new TestAllocator(request =>
                {
                    if (request.BufferIndex >= PoolCap)
                    {
                        return null;
                    }

                    if (timelines[request.BufferIndex].AcquireFd == 0)
                    {
                        (uint ah, int af) = DrmSyncobj.Create();
                        (uint rh, int rf) = DrmSyncobj.Create();
                        timelines[request.BufferIndex] = (ah, af, rh, rf);
                    }

                    while (buffers.Count <= request.BufferIndex)
                    {
                        buffers.Add(gbm.CreateBgra(Width, Height));
                    }

                    GbmAllocator.Buffer b = buffers[request.BufferIndex];
                    return new DmaBufAllocation([
                        new VideoPlane((int)b.Fd, b.Offset, b.Stride, b.Size),
                    ])
                    {
                        AcquireTimeline = timelines[request.BufferIndex].AcquireFd,
                        ReleaseTimeline = timelines[request.BufferIndex].ReleaseFd,
                    };
                });

                output.FillDmaBuf = index =>
                {
                    ulong point = (ulong)Interlocked.Increment(ref stamped);
                    output.StampSyncPoints(index, point, point);

                    // The "GPU": the frame is declared written only later, from elsewhere.
                    uint acquire = timelines[index].AcquireHandle;
                    _ = Task.Run(
                        async () =>
                        {
                            await Task.Delay(
                                    TimeSpan.FromMilliseconds(150),
                                    TimeProvider.System,
                                    TestContext.CancellationToken
                                )
                                .ConfigureAwait(false);
                            signalledAt[point] = TimeProvider.System.GetTimestamp();
                            DrmSyncobj.Signal(acquire, point);
                        },
                        TestContext.CancellationToken
                    );
                    return true;
                };

                output.ConnectDmaBufWithoutDevice(
                    outputMemory,
                    [Modifier],
                    explicitSync: true,
                    TestContext.CancellationToken
                );
                uint nodeId = await output.WaitForNodeIdAsync(cts.Token);

                await using var capture = new PipeWireVideoCapture(
                    consumerCtx,
                    "pwnet-appsync-sink"
                );
                capture.FrameReady += (_, frame) =>
                {
                    if (frame.SyncTimeline is not { AcquirePoint: > 0 } timeline)
                    {
                        return;
                    }

                    lock (arrivals)
                    {
                        arrivals.Add((timeline.AcquirePoint, TimeProvider.System.GetTimestamp()));
                    }
                };
                capture.Connect(
                    PipeWireTarget.Id(nodeId),
                    new()
                    {
                        PreferredFormats = [PixelFormat.Bgra],
                        Modifiers = [Modifier],
                        RequestExplicitSync = true,
                    },
                    TestContext.CancellationToken
                );
                await capture.WaitForStreamingAsync(cts.Token);

                _ = await arrivals.Reaching(10).Within(TimeSpan.FromSeconds(5), cts.Token);
            }
            finally
            {
                await output.DisposeAsync();
            }

            (ulong Point, long AtTicks)[] seen;
            lock (arrivals)
            {
                seen = [.. arrivals];
            }

            Assert.IsGreaterThanOrEqualTo(
                5,
                seen.Length,
                $"only {seen.Length} frames arrived, so the app's timelines did not carry the stream"
            );

            foreach ((ulong point, long at) in seen)
            {
                Assert.IsTrue(
                    signalledAt.TryGetValue(point, out long signalled),
                    $"frame {point} arrived although the app never signalled its acquire point"
                );
                Assert.IsGreaterThanOrEqualTo(
                    signalled,
                    at,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"frame {point} arrived {TimeProvider.System.GetElapsedTime(at, signalled).TotalMilliseconds:F1}ms before the app signalled it - the library declared it ready itself"
                    )
                );
            }
        }
        finally
        {
            foreach ((uint ah, int af, uint rh, int rf) in timelines)
            {
                if (af == 0)
                {
                    continue;
                }

                DrmSyncobj.Destroy(ah);
                DrmSyncobj.Destroy(rh);
                Descriptors.CloseDescriptor(af);
                Descriptors.CloseDescriptor(rf);
            }

            foreach (GbmAllocator.Buffer b in buffers)
            {
                b.Dispose();
            }

            gbm.Dispose();
        }
    }
}
