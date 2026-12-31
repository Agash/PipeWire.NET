#pragma warning disable MSTEST0058 // What the machine lacks shows only as this exception.
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>
/// DMA-BUF device-ID negotiation between a real producer and a real consumer, through the daemon:
/// which device is chosen, that both ends and the allocator agree on it, and that an end that does not
/// negotiate still streams.
/// </summary>
/// <remarks>
/// <para>
/// The shapes are upstream's video-src-fixate and video-play-fixate. Buffers are real DMA-BUFs from
/// libgbm on this machine's first render node; the other devices offered are phantoms - valid
/// <c>dev_t</c>s no allocation happens on - because a negotiation only compares device numbers, and a
/// phantom is what makes "the ends settled on the one device they share" observable on a single-GPU
/// machine.
/// </para>
/// <para>
/// Each test waits for DMA-BUF frames, not for a state: a stream that reports Streaming with an
/// allocation that failed delivers nothing, and only frames prove the allocator was handed a device
/// it could use.
/// </para>
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[SupportedOSPlatform("linux")]
public sealed class DeviceIdNegotiationEndToEndTests : PipeWireTestBase
{
    private const int Width = 320;
    private const int Height = 240;
    private const int PoolCap = 16;
    private const ulong Linear = GbmAllocator.LinearModifier;

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [TestCategory("RequiresGpu")]
    public async Task BothEndsNegotiating_SettleOnTheDeviceTheyShare_AndTheAllocatorIsHandedIt()
    {
        (DrmDevice real, GbmAllocator gbm) = RealDevice();
        using (gbm)
        {
            // Each end prefers a device the other does not have. The producer lists its phantom first,
            // so a negotiation that ignored the devices would settle on it; the consumer's phantom is
            // not in the producer's available-devices list and is filtered out before it is offered.
            Outcome o = await StreamAsync(
                "pwnet-devid-both",
                gbm,
                (output, memory) =>
                    output.ConnectDmaBuf(
                        memory,
                        [
                            new DmaBufDeviceOffer(Phantom(250), PixelFormat.Bgra, [Linear]),
                            new DmaBufDeviceOffer(real, PixelFormat.Bgra, [Linear]),
                        ],
                        cancellationToken: TestContext.CancellationToken
                    ),
                (capture, node) =>
                    capture.Connect(
                        PipeWireTarget.Id(node),
                        new()
                        {
                            PreferredFormats = [PixelFormat.Bgra],
                            DeviceOffers =
                            [
                                new DmaBufDeviceOffer(Phantom(251), PixelFormat.Bgra, [Linear]),
                                new DmaBufDeviceOffer(real, PixelFormat.Bgra, [Linear]),
                            ],
                        },
                        TestContext.CancellationToken
                    )
            );

            Assert.IsGreaterThanOrEqualTo(
                10,
                o.DmaBufFrames,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"expected DMA-BUF frames, got {o.DmaBufFrames} of {o.Frames}"
                )
            );
            Assert.AreEqual(real, o.OutputDevice, "the producer's negotiated device");
            Assert.AreEqual(real, o.CaptureDevice, "the consumer's negotiated device");
            // ! A device with a render node was picked for this test.
            Assert.AreEqual(
                real.RenderNodePath,
                o.OutputDevice!.Value.RenderNodePath,
                "the negotiated device is described by the offer it matched, path included"
            );
            Assert.IsFalse(o.HandedToAllocator.IsEmpty, "the allocator was never called");
            Assert.IsTrue(
                o.HandedToAllocator.All(d => d == real),
                $"every buffer must be allocated on the negotiated device; handed [{string.Join(", ", o.HandedToAllocator)}]"
            );
        }
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [TestCategory("RequiresGpu")]
    public async Task AConsumerThatDoesNotNegotiate_StillStreams_WithTheDeviceUndefined()
    {
        (DrmDevice real, GbmAllocator gbm) = RealDevice();
        using (gbm)
        {
            // Every consumer that predates the protocol: modifiers, no Capability. The producer falls
            // back to its first device's modifiers without a device, upstream's implicit device.
            Outcome o = await StreamAsync(
                "pwnet-devid-oldsink",
                gbm,
                (output, memory) =>
                    output.ConnectDmaBuf(
                        memory,
                        [new DmaBufDeviceOffer(real, PixelFormat.Bgra, [Linear])],
                        cancellationToken: TestContext.CancellationToken
                    ),
                (capture, node) =>
                    capture.Connect(
                        PipeWireTarget.Id(node),
                        new() { PreferredFormats = [PixelFormat.Bgra], Modifiers = [Linear] },
                        TestContext.CancellationToken
                    )
            );

            Assert.IsGreaterThanOrEqualTo(
                10,
                o.DmaBufFrames,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"expected DMA-BUF frames, got {o.DmaBufFrames} of {o.Frames}"
                )
            );
            Assert.IsNull(
                o.OutputDevice,
                "no device can have been negotiated with a peer that does not negotiate"
            );
            Assert.IsNull(o.CaptureDevice);
            Assert.IsFalse(o.HandedToAllocator.IsEmpty, "the allocator was never called");
            Assert.IsTrue(
                o.HandedToAllocator.All(d => d is null),
                "the allocator is told the device is undefined"
            );
        }
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [TestCategory("RequiresGpu")]
    public async Task AProducerThatDoesNotNegotiate_StillStreams_WithTheDeviceUndefined()
    {
        (DrmDevice real, GbmAllocator gbm) = RealDevice();
        using (gbm)
        {
            // The consumer connects inactive and waits for the producer's capabilities; this producer
            // sends none, so what arrives is pw_stream's synthesised PeerCapability, and the consumer
            // must still activate and offer the first device's modifiers without a device.
            Outcome o = await StreamAsync(
                "pwnet-devid-oldsrc",
                gbm,
                (output, memory) =>
                    output.ConnectDmaBufWithoutDevice(
                        memory,
                        [Linear],
                        cancellationToken: TestContext.CancellationToken
                    ),
                (capture, node) =>
                    capture.Connect(
                        PipeWireTarget.Id(node),
                        new()
                        {
                            PreferredFormats = [PixelFormat.Bgra],
                            DeviceOffers =
                            [
                                new DmaBufDeviceOffer(real, PixelFormat.Bgra, [Linear]),
                            ],
                        },
                        TestContext.CancellationToken
                    )
            );

            Assert.IsGreaterThanOrEqualTo(
                10,
                o.DmaBufFrames,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"expected DMA-BUF frames, got {o.DmaBufFrames} of {o.Frames}"
                )
            );
            Assert.IsNull(o.OutputDevice);
            Assert.IsNull(o.CaptureDevice);
        }
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [TestCategory("RequiresGpu")]
    public async Task ExplicitSync_OverANegotiatedDevice_CarriesTimelinesAndTheDevice()
    {
        (DrmDevice real, GbmAllocator gbm) = RealDevice();
        if (!DrmSyncobj.IsAvailable)
        {
            Assert.Inconclusive("No render node supports syncobj timelines.");
        }

        using (gbm)
        {
            Outcome o = await StreamAsync(
                "pwnet-devid-sync",
                gbm,
                (output, memory) =>
                    output.ConnectDmaBuf(
                        memory,
                        [new DmaBufDeviceOffer(real, PixelFormat.Bgra, [Linear])],
                        explicitSync: true,
                        TestContext.CancellationToken
                    ),
                (capture, node) =>
                    capture.Connect(
                        PipeWireTarget.Id(node),
                        new()
                        {
                            PreferredFormats = [PixelFormat.Bgra],
                            DeviceOffers =
                            [
                                new DmaBufDeviceOffer(real, PixelFormat.Bgra, [Linear]),
                            ],
                            RequestExplicitSync = true,
                        },
                        TestContext.CancellationToken
                    ),
                explicitSync: true
            );

            Assert.IsGreaterThanOrEqualTo(
                10,
                o.DmaBufFrames,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"expected DMA-BUF frames, got {o.DmaBufFrames} of {o.Frames}"
                )
            );
            Assert.IsGreaterThanOrEqualTo(
                10,
                o.SyncFrames,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"expected frames carrying timelines, got {o.SyncFrames} of {o.Frames}"
                )
            );
            Assert.AreEqual(real, o.OutputDevice);
            Assert.AreEqual(real, o.CaptureDevice);
            Assert.IsTrue(
                o.HandedToAllocator.All(d => d == real),
                $"handed [{string.Join(", ", o.HandedToAllocator)}]"
            );
        }
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [TestCategory("RequiresGpu")]
    // Both streams report the failed negotiation as a stream error, which is the right outcome here.
    [ExpectsLibraryError("no more output formats")]
    public async Task EndsWithNoDeviceInCommon_DoNotSettleOnOne()
    {
        (DrmDevice real, GbmAllocator gbm) = RealDevice();
        using (gbm)
        {
            // Both negotiate and share nothing. The consumer's only remaining shape is host memory,
            // which a DMA-BUF-only producer cannot agree to, so nothing may stream - and above all no
            // device may be reported that neither end offered.
            Outcome o = await StreamAsync(
                "pwnet-devid-disjoint",
                gbm,
                (output, memory) =>
                    output.ConnectDmaBuf(
                        memory,
                        [new DmaBufDeviceOffer(real, PixelFormat.Bgra, [Linear])],
                        cancellationToken: TestContext.CancellationToken
                    ),
                (capture, node) =>
                    capture.Connect(
                        PipeWireTarget.Id(node),
                        new()
                        {
                            PreferredFormats = [PixelFormat.Bgra],
                            DeviceOffers =
                            [
                                new DmaBufDeviceOffer(Phantom(252), PixelFormat.Bgra, [Linear]),
                            ],
                        },
                        TestContext.CancellationToken
                    ),
                wantFrames: 1,
                budget: TimeSpan.FromSeconds(4)
            );

            Assert.AreEqual(0, o.DmaBufFrames, "a DMA-BUF frame arrived with no device in common");
            Assert.IsNull(o.OutputDevice);
            Assert.IsNull(o.CaptureDevice);
            Assert.IsTrue(
                o.HandedToAllocator.IsEmpty,
                "nothing was negotiated, so nothing should be allocated"
            );
        }
    }

    private static DrmDevice Phantom(uint minor) => DrmDevice.FromNumbers(226, minor);

    /// <summary>The render node the buffers are allocated on, and an allocator for it.</summary>
    private static (DrmDevice Device, GbmAllocator Gbm) RealDevice()
    {
        ImmutableArray<DrmDevice> nodes = DrmDevice.EnumerateRenderNodes();
        if (nodes.IsEmpty)
        {
            Assert.Inconclusive("No GPU render node - skipping device-ID negotiation.");
        }

        // ! A device from the list of render nodes has one.
        return (nodes[0], GbmAllocator.OpenOrSkip(nodes[0].RenderNodePath!));
    }

    /// <summary>
    /// A producer and a consumer on one context, connected however the test says, streamed until
    /// enough DMA-BUF frames arrived or the budget ran out.
    /// </summary>
    private static async Task<Outcome> StreamAsync(
        string name,
        GbmAllocator gbm,
        Action<PipeWireVideoOutput, IDmaBufAllocator> connectOutput,
        Action<PipeWireVideoCapture, uint> connectCapture,
        bool explicitSync = false,
        int wantFrames = 10,
        TimeSpan? budget = null
    )
    {
        var buffers = new List<GbmAllocator.Buffer>();
        var handed = new List<DrmDevice?>();
        int frames = 0,
            syncFrames = 0;
        var dmaBufFrames = new Tally();
        long stamped = 0;

        var memory = new TestAllocator(request =>
        {
            lock (handed)
            {
                handed.Add(request.Device);
            }

            if (request.BufferIndex >= PoolCap)
            {
                return null;
            }

            while (buffers.Count <= request.BufferIndex)
            {
                buffers.Add(gbm.CreateBgra(Width, Height));
            }

            GbmAllocator.Buffer b = buffers[request.BufferIndex];
            return new DmaBufAllocation([new VideoPlane((int)b.Fd, b.Offset, b.Stride, b.Size)]);
        });

        try
        {
            await using var ctx = new PipeWireContext(name, ConsoleTestLoggerFactory.Instance);
            await ctx.StartAsync();

            await using var output = new PipeWireVideoOutput(
                ctx,
                $"{name}-src",
                Width,
                Height,
                [PixelFormat.Bgra],
                30
            );
            output.FillDmaBuf = index =>
            {
                if (explicitSync)
                {
                    long point = Interlocked.Increment(ref stamped);
                    output.StampSyncPoints(index, (ulong)point, (ulong)point);
                }

                return true;
            };
            connectOutput(output, memory);

            using var idCts = new CancellationTokenSource(
                TimeSpan.FromSeconds(10),
                TimeProvider.System
            );
            uint nodeId = await output.WaitForNodeIdAsync(idCts.Token);

            await using var capture = new PipeWireVideoCapture(ctx, $"{name}-sink");
            capture.FrameReady += (_, frame) =>
            {
                Interlocked.Increment(ref frames);
                if (frame.BufferType == PipeWireBufferType.DmaBuf)
                {
                    dmaBufFrames.Increment();
                }

                if (frame.SyncTimeline is not null)
                {
                    Interlocked.Increment(ref syncFrames);
                }
            };
            connectCapture(capture, nodeId);

            _ = await dmaBufFrames
                .AtLeast(wantFrames)
                .Within(budget ?? TimeSpan.FromSeconds(10), CancellationToken.None);

            ImmutableArray<DrmDevice?> allocated;
            lock (handed)
            {
                allocated = [.. handed];
            }

            return new Outcome(
                Volatile.Read(ref frames),
                dmaBufFrames.Value,
                Volatile.Read(ref syncFrames),
                output.NegotiatedDevice,
                capture.NegotiatedDevice,
                allocated
            );
        }
        finally
        {
            foreach (GbmAllocator.Buffer b in buffers)
            {
                b.Dispose();
            }
        }
    }

    /// <summary>What one run saw.</summary>
    private sealed record Outcome(
        int Frames,
        int DmaBufFrames,
        int SyncFrames,
        DrmDevice? OutputDevice,
        DrmDevice? CaptureDevice,
        ImmutableArray<DrmDevice?> HandedToAllocator
    );
}
