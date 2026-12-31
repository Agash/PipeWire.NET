#pragma warning disable MSTEST0058 // What the machine lacks shows only as this exception.
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using PipeWire.NET.Interop;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>
/// Frames that are kept without a copy while they are in the memory of a real GPU: an importer needs a live descriptor, the
/// fourcc and the modifier together.
/// </summary>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[SupportedOSPlatform("linux")]
public sealed class KeptFrameGpuTests : PipeWireTestBase
{
    private const int Width = 320;
    private const int Height = 240;
    private const int PoolCap = 8;

    /// <summary>
    /// A borrowed frame off a real dmabuf carries the descriptor, fourcc and modifier an importer
    /// binds with, and the descriptor is a live one.
    /// </summary>
    /// <remarks>
    /// Liveness is checked by duplicating it. A borrowed frame holds the pool's descriptor number
    /// rather than a handle, so a number left behind after the pool recycled or closed the buffer
    /// still reads as a plausible non-negative integer. Duplicating it is what separates a real
    /// descriptor from a remembered one - <c>fcntl</c> fails with <c>EBADF</c> on the latter.
    /// </remarks>
    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [TestCategory("RequiresGpu")]
    public async Task AKeptFrame_OverARealDmaBuf_CarriesALiveImportTriple()
    {
        using var gbm = GbmAllocator.OpenOrSkip();
        var buffers = new List<GbmAllocator.Buffer>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40), TimeProvider.System);

        try
        {
            await using var ctx = new PipeWireContext(
                "pwnet-borrow-gpu",
                ConsoleTestLoggerFactory.Instance
            );
            await ctx.StartAsync(cts.Token);

            const ulong LinearModifier = GbmAllocator.LinearModifier;

            await using var output = new PipeWireVideoOutput(
                ctx,
                "pwnet-borrow-gpu-src",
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
            output.ConnectDmaBufWithoutDevice(
                outputMemory,
                [LinearModifier],
                cancellationToken: TestContext.CancellationToken
            );

            uint nodeId = await output.WaitForNodeIdAsync(cts.Token);

            await using var capture = new PipeWireVideoCapture(ctx, "pwnet-borrow-gpu-sink")
            {
                KeepLatestFrame = true,
            };

            int sawDmaBuf = 0;
            capture.FrameReady += (_, frame) =>
            {
                if (frame.BufferType == PipeWireBufferType.DmaBuf)
                {
                    Interlocked.Increment(ref sawDmaBuf);
                }
            };

            capture.Connect(
                PipeWireTarget.Id(nodeId),
                new() { PreferredFormats = [PixelFormat.Bgra], Modifiers = [LinearModifier] },
                TestContext.CancellationToken
            );

            using OwnedVideoFrame? kept = await capture.TakeSharedAsync(
                TimeSpan.FromMilliseconds(6000),
                cts.Token
            );

            Assert.IsGreaterThan(
                0,
                Volatile.Read(ref sawDmaBuf),
                "no DMA-BUF frame ever arrived, so the capture was never given a GPU buffer"
            );

            Assert.IsNotNull(kept, "no frame with a descriptor was kept");
            VideoFrame borrowed = kept.Frame;

            Assert.AreEqual(Width, borrowed.Width);
            Assert.AreEqual(Height, borrowed.Height);
            Assert.IsFalse(
                borrowed.Planes.IsEmpty,
                "an fd-backed frame with no planes cannot be imported"
            );

            Assert.AreEqual(
                DrmFormat.FromPixelFormat(PixelFormat.Bgra),
                borrowed.DrmFourcc,
                "the fourcc does not describe the format that was negotiated"
            );

            Assert.AreEqual(
                LinearModifier,
                borrowed.Modifier,
                "the modifier does not match the one the producer and consumer agreed on"
            );

            VideoPlane plane = borrowed.Planes[0];
            Assert.IsGreaterThanOrEqualTo(0, plane.Fd, "the plane carries no descriptor");
            Assert.IsGreaterThan(
                0,
                plane.Stride,
                "the plane carries no stride, so an import cannot lay it out"
            );

            // The liveness check. A stale number survives every assertion above.
            using SafeFileHandle duplicate = FdInterop.DuplicateWithCloseOnExec(plane.Fd);
            Assert.IsFalse(
                duplicate.IsInvalid,
                "the kept descriptor could not be duplicated, so it is not a live dmabuf"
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

    /// <summary>
    /// The latest frame is handed out once: a consumer that got it twice would take the same picture for a new one.
    /// </summary>
    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [TestCategory("RequiresGpu")]
    public async Task AKeptGpuFrame_IsHandedOutOnlyOnce()
    {
        using var gbm = GbmAllocator.OpenOrSkip();
        var buffers = new List<GbmAllocator.Buffer>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40), TimeProvider.System);

        try
        {
            await using var ctx = new PipeWireContext(
                "pwnet-borrow-once",
                ConsoleTestLoggerFactory.Instance
            );
            await ctx.StartAsync(cts.Token);

            const ulong Modifier = GbmAllocator.LinearModifier;

            await using var output = new PipeWireVideoOutput(
                ctx,
                "pwnet-borrow-once-src",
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
            output.ConnectDmaBufWithoutDevice(
                outputMemory,
                [Modifier],
                cancellationToken: TestContext.CancellationToken
            );

            uint nodeId = await output.WaitForNodeIdAsync(cts.Token);

            await using var capture = new PipeWireVideoCapture(ctx, "pwnet-borrow-once-sink")
            {
                KeepLatestFrame = true,
            };

            capture.Connect(
                PipeWireTarget.Id(nodeId),
                new() { PreferredFormats = [PixelFormat.Bgra], Modifiers = [Modifier] },
                TestContext.CancellationToken
            );

            using OwnedVideoFrame? first = await capture.TakeSharedAsync(
                TimeSpan.FromMilliseconds(6000),
                cts.Token
            );

            Assert.IsNotNull(first, "no frame with a descriptor was kept");

            // Taken immediately after, before the producer's next cycle can refill the slot.
            if (capture.TryGetLatestFrame(out OwnedVideoFrame? again))
            {
                using (again)
                {
                    Assert.AreNotEqual(
                        first.Frame.SequenceNumber,
                        again.Frame.SequenceNumber,
                        "the same GPU frame was handed out twice"
                    );
                }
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
}
