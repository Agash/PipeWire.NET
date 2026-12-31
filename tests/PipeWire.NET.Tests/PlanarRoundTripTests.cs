using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>
/// Planar video from this library's output to its capture, through the daemon: every plane arrives,
/// and a copy keeps every plane.
/// </summary>
/// <remarks>
/// The output lays a planar image out in one block and the capture used to ask for a block per plane,
/// the shape GStreamer's sink uses, so the daemon failed the buffer allocation between the two and
/// no planar frame ever crossed. The capture now takes either shape.
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class PlanarRoundTripTests : PipeWireTestBase
{
    private const int Width = 64;
    private const int Height = 32;
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(30);

    [TestMethod]
    [DataRow(PixelFormat.Nv12)]
    [DataRow(PixelFormat.Yuv420)]
    public async Task PlanarVideo_ArrivesWithEveryPlane(PixelFormat format)
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using var ctx = new PipeWireContext(
            "pwnet-planar",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        await using var output = new PipeWireVideoOutput(
            ctx,
            string.Create(
                CultureInfo.InvariantCulture,
                $"pwnet-planar-src-{format}-{Environment.ProcessId}"
            ),
            Width,
            Height,
            [format],
            30,
            new VideoColorInfo(
                VideoColorRange.Limited,
                VideoColorMatrix.Bt709,
                VideoTransferFunction.Bt709,
                VideoColorPrimaries.Bt709,
                VideoChromaSite.CositedHorizontally
            )
        );
        output.FillFrame = buffer =>
        {
            // Each plane a value of its own, so a plane read from the wrong place shows.
            int at = 0;
            for (int plane = 0; plane < Planes(buffer.Format); plane++)
            {
                (int planeStride, int rows) = Layout(
                    buffer.Format,
                    plane,
                    buffer.Stride,
                    buffer.Height
                );
                buffer.Pixels.Slice(at, planeStride * rows).Fill((byte)(0x10 + (plane * 0x30)));
                at += planeStride * rows;
            }

            return true;
        };
        output.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );
        uint node = await output.WaitForNodeIdAsync(cts.Token);

        TaskCompletionSource<(
            int Planes,
            byte[] Samples,
            OwnedVideoFrame Copy,
            VideoColorInfo Color
        )> seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var capture = new PipeWireVideoCapture(
            ctx,
            string.Create(
                CultureInfo.InvariantCulture,
                $"pwnet-planar-sink-{format}-{Environment.ProcessId}"
            )
        );
        capture.FrameReady += (_, frame) =>
        {
            if (seen.Task.IsCompleted)
            {
                return;
            }

            byte[] samples = new byte[frame.PixelPlaneCount];
            for (int plane = 0; plane < frame.PixelPlaneCount; plane++)
            {
                // The last row of each plane: the part a luma-only view would get wrong.
                ReadOnlySpan<byte> bytes = frame.GetPixels(plane);
                int stride = frame.GetStride(plane);
                samples[plane] = bytes[((bytes.Length / stride) - 1) * stride];
            }

            seen.TrySetResult((frame.PixelPlaneCount, samples, frame.Copy(), frame.Color));
        };
        capture.Connect(
            PipeWireTarget.Id(node),
            new()
            {
                PreferredFormats = [format],
                PreferredWidth = Width,
                PreferredHeight = Height,
            },
            TestContext.CancellationToken
        );

        (int planes, byte[] samples, OwnedVideoFrame copy, VideoColorInfo color) =
            await seen.Task.WaitAsync(cts.Token);

        Assert.AreEqual(Planes(format), planes, "every plane of the format is readable");
        for (int plane = 0; plane < planes; plane++)
        {
            Assert.AreEqual((byte)(0x10 + (plane * 0x30)), samples[plane], $"plane {plane}");
        }

        // A copy keeps every plane, at the strides that follow from the first.
        using OwnedVideoFrame owned = copy;
        Assert.AreEqual(planes, owned.Frame.PixelPlaneCount);
        for (int plane = 0; plane < planes; plane++)
        {
            (int stride, int rows) = Layout(format, plane, owned.Frame.Stride, Height);
            ReadOnlySpan<byte> pixels = owned.Frame.GetPixels(plane);
            Assert.AreEqual(stride, owned.Frame.GetStride(plane));
            Assert.HasCount(stride * rows, pixels);
            Assert.AreEqual((byte)(0x10 + (plane * 0x30)), pixels[^1]);
        }

        Assert.AreEqual(
            VideoChromaSite.CositedHorizontally,
            color.ChromaSite,
            "the declared colour arrives"
        );
        Assert.AreEqual(VideoColorMatrix.Bt709, color.Matrix);
    }

    private static int Planes(PixelFormat format) => format == PixelFormat.Yuv420 ? 3 : 2;

    private static (int Stride, int Rows) Layout(
        PixelFormat format,
        int plane,
        int stride,
        int height
    )
    {
        if (plane == 0)
        {
            return (stride, height);
        }

        return format == PixelFormat.Nv12
            ? (stride, (height + 1) / 2)
            : ((stride + 1) / 2, (height + 1) / 2);
    }
}
