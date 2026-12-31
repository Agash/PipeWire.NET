#pragma warning disable MSTEST0058 // What the machine lacks shows only as this exception.
#pragma warning disable CA1031 // Whatever is thrown is what the test reports.
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>
/// End-to-end DMA-BUF zero-copy round-trip that depends on neither GStreamer nor any VAAPI
/// code: a <see cref="PipeWireVideoOutput"/> dmabuf producer is backed by a real dmabuf allocated through
/// libgbm on the render node, and a <see cref="PipeWireVideoCapture"/> consumer connects with the matching
/// DRM modifier and must receive frames whose <see cref="PipeWireBufferType"/> is <c>DmaBuf</c> with a valid
/// fd. This is the regression guard for the dmabuf path (modifier negotiation + fixation, plane layout, fd
/// passing) - gst's <c>pipewiresink</c> dmabuf export is unreliable across distro/driver builds (some
/// advertise no modifier at all), so the capability is exercised in-process instead.
/// Skips where there is no render node or libgbm (e.g. GPU-less CI runners).
/// </summary>
[TestClass]
[TestCategory("RequiresGStreamer")]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class DmaBufRoundTripTests : PipeWireTestBase
{
    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [TestCategory("RequiresGpu")]
    public async Task DmaBufProducer_ToConsumer_DeliversDmaBufFrames()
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
            int framesConsumed = 0;
            var dmaBufConsumed = new Tally();
            long firstFd = -1;

            await using var output = new PipeWireVideoOutput(
                ctx,
                "stx-dmabuf-roundtrip",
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
            output.FillDmaBuf = _ => true;
            output.StateChanged += (_, s) => streaming = s.Current == PipeWireStreamState.Streaming;
            output.ConnectDmaBufWithoutDevice(
                outputMemory,
                [Modifier],
                cancellationToken: TestContext.CancellationToken
            );

            uint nodeId = await output
                .WaitForNodeIdAsync(TestContext.CancellationToken)
                .WaitAsync(
                    TimeSpan.FromSeconds(10),
                    TimeProvider.System,
                    TestContext.CancellationToken
                );

            await using var capture = new PipeWireVideoCapture(ctx, "stx-dmabuf-roundtrip-sink");
            capture.FrameReady += (_, frame) =>
            {
                Interlocked.Increment(ref framesConsumed);
                if (frame.BufferType == PipeWireBufferType.DmaBuf)
                {
                    dmaBufConsumed.Increment();
                    Interlocked.CompareExchange(ref firstFd, frame.Planes[0].Fd, -1);
                }
            };
            capture.Connect(
                PipeWireTarget.Id(nodeId),
                new() { PreferredFormats = [PixelFormat.Bgra], Modifiers = [Modifier] },
                TestContext.CancellationToken
            );

            // Not driven from here. This node is not the graph's driver, and pw_stream_trigger_process
            // on a node that is not one reaches the real driver as RequestProcess, which an audio
            // adapter refuses - once per call, logged as an error. The consumer drives the graph.
            _ = await dmaBufConsumed
                .AtLeast(10)
                .Within(TimeSpan.FromSeconds(4), CancellationToken.None);

            Assert.IsGreaterThanOrEqualTo(
                10,
                dmaBufConsumed.Value,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"expected >=10 DMA-BUF frames through the dmabuf path, got {dmaBufConsumed} dmabuf of {framesConsumed} total"
                )
            );
            Assert.IsGreaterThanOrEqualTo(
                0,
                firstFd,
                "a delivered DMA-BUF frame must expose a valid fd for zero-copy import"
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
    /// Another size asked for while DMA-BUFs flow is allocated in that size and stays on the GPU.
    /// </summary>
    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [TestCategory("RequiresGpu")]
    public async Task RequestFormat_WhileSharing_AllocatesTheNewSizeAndKeepsSharing()
    {
        using var gbm = GbmAllocator.OpenOrSkip();
        var live = new Dictionary<int, GbmAllocator.Buffer>();
        var sizes = new ConcurrentQueue<(int Width, int Height)>();
        var small = new Tally();
        var large = new Tally();
        int inMemory = 0;
        await using (
            var ctx = new PipeWireContext("pwnet-resize", ConsoleTestLoggerFactory.Instance)
        )
        {
            await ctx.StartAsync(TestContext.CancellationToken);
            await using var output = new PipeWireVideoOutput(ctx, "pwnet-resize-src", 320, 240)
            {
                HostMemoryFallback = true,
            };
            var memory = new TestAllocator(request =>
            {
                sizes.Enqueue((request.Width, request.Height));
                GbmAllocator.Buffer b = gbm.CreateBgra(request.Width, request.Height);
                live.Add(request.BufferIndex, b);
                return new DmaBufAllocation([
                    new VideoPlane((int)b.Fd, b.Offset, b.Stride, b.Size),
                ]);
            })
            {
                Released = index =>
                {
                    live[index].Dispose();
                    live.Remove(index);
                },
            };
            output.FillDmaBuf = _ => true;
            output.FillFrame = _ => true;
            const ulong Linear = GbmAllocator.LinearModifier;
            output.ConnectDmaBufWithoutDevice(
                memory,
                [Linear],
                cancellationToken: TestContext.CancellationToken
            );

            await using var capture = new PipeWireVideoCapture(ctx, "pwnet-resize-sink");
            capture.FrameReady += (_, frame) =>
            {
                if (frame.BufferType != PipeWireBufferType.DmaBuf)
                {
                    Interlocked.Increment(ref inMemory);
                }
                else if (frame.Width == 320)
                {
                    small.Increment();
                }
                else if (frame.Width == 640)
                {
                    large.Increment();
                }
            };
            capture.Connect(
                PipeWireTarget.Id(await output.WaitForNodeIdAsync(TestContext.CancellationToken)),
                new() { PreferredFormats = [PixelFormat.Bgra], Modifiers = [Linear] },
                TestContext.CancellationToken
            );
            await small
                .AtLeast(5)
                .WaitAsync(
                    TimeSpan.FromSeconds(10),
                    TimeProvider.System,
                    TestContext.CancellationToken
                )
                .OrFail("no shared frame of the first size arrived");

            Assert.IsTrue(output.RequestFormat([PixelFormat.Bgra], 640, 480, fixedSize: true));

            await large
                .AtLeast(5)
                .WaitAsync(
                    TimeSpan.FromSeconds(10),
                    TimeProvider.System,
                    TestContext.CancellationToken
                )
                .OrFail("no shared frame of the new size arrived");
        }

        Assert.AreEqual(0, inMemory, "frames left the GPU");
        Assert.Contains((320, 240), sizes);
        Assert.Contains((640, 480), sizes);
        Assert.IsEmpty(live, "an allocation was never released");
    }

    /// <summary>Points stamped while a frame is rendered are the points of that frame.</summary>
    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [TestCategory("RequiresGpu")]
    public async Task StampSyncPoints_WhileRendering_BelongsToThatFrame()
    {
        if (!PipeWireVideoOutput.ExplicitSyncAvailable)
        {
            Assert.Inconclusive("There is no render node to create timelines on.");
        }

        using var gbm = GbmAllocator.OpenOrSkip();
        var buffers = new ConcurrentBag<GbmAllocator.Buffer>();
        var seen = new ConcurrentQueue<(ulong Point, long? Time)>();
        var frames = new Tally();
        try
        {
            await using var producer = new PipeWireContext(
                "pwnet-stamps-src",
                ConsoleTestLoggerFactory.Instance
            );
            await using var consumer = new PipeWireContext(
                "pwnet-stamps-sink",
                ConsoleTestLoggerFactory.Instance
            );
            await producer.StartAsync(TestContext.CancellationToken);
            await consumer.StartAsync(TestContext.CancellationToken);
            await using var output = new PipeWireVideoOutput(producer, "pwnet-stamps", 320, 240);
            var memory = new TestAllocator(request =>
            {
                GbmAllocator.Buffer b = gbm.CreateBgra(request.Width, request.Height);
                buffers.Add(b);
                return new DmaBufAllocation([
                    new VideoPlane((int)b.Fd, b.Offset, b.Stride, b.Size),
                ]);
            });
            ulong point = 100;
            output.FillDmaBuf = index =>
            {
                point++;
                output.StampSyncPoints(index, point, point);
                output.NextPresentationTime = Ns.Time((long)point * 100);
                return true;
            };
            const ulong Linear = GbmAllocator.LinearModifier;
            output.ConnectDmaBufWithoutDevice(
                memory,
                [Linear],
                explicitSync: true,
                TestContext.CancellationToken
            );

            await using var capture = new PipeWireVideoCapture(consumer, "pwnet-stamps-in");
            capture.FrameReady += (_, frame) =>
            {
                if (frame.SyncTimeline is not { } timeline)
                {
                    return;
                }

                seen.Enqueue((timeline.AcquirePoint, frame.Timing.PresentationTime.InNs()));
                frames.Increment();
            };
            capture.Connect(
                PipeWireTarget.Id(await output.WaitForNodeIdAsync(TestContext.CancellationToken)),
                new()
                {
                    PreferredFormats = [PixelFormat.Bgra],
                    Modifiers = [Linear],
                    RequestExplicitSync = true,
                },
                TestContext.CancellationToken
            );
            await frames
                .AtLeast(10)
                .WaitAsync(
                    TimeSpan.FromSeconds(10),
                    TimeProvider.System,
                    TestContext.CancellationToken
                )
                .OrFail("no synchronised frames arrived");
        }
        finally
        {
            foreach (GbmAllocator.Buffer b in buffers)
            {
                b.Dispose();
            }
        }

        foreach ((ulong point, long? time) in seen)
        {
            Assert.AreEqual((long)point * 100, time, "a frame carries the points of another one");
        }
    }
}
