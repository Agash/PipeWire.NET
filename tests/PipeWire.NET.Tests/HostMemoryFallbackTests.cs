using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>
/// A DMA-BUF output that also offers host memory serves a consumer that cannot import a shared
/// buffer: the stream backs its pool with memfd memory and fills it through FillFrame.
/// </summary>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class HostMemoryFallbackTests : PipeWireTestBase
{
    private const int Width = 64;
    private const int Height = 32;
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task ADmaBufOutput_ServesAMemoryConsumerThroughItsFallback()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using var ctx = new PipeWireContext(
            "pwnet-fallback",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        int shared = 0;
        await using var output = new PipeWireVideoOutput(
            ctx,
            string.Create(
                CultureInfo.InvariantCulture,
                $"pwnet-fallback-src-{Environment.ProcessId}"
            ),
            Width,
            Height,
            [PixelFormat.Bgra]
        )
        {
            HostMemoryFallback = true,
        };
        var outputMemory = new TestAllocator(request =>
        {
            Interlocked.Increment(ref shared);
            return null;
        });
        output.FillFrame = buffer =>
        {
            for (int y = 0; y < buffer.Height; y++)
            {
                buffer
                    .Pixels.Slice(y * buffer.Stride, buffer.Width * 4)
                    .Fill((byte)(0x20 + (y % 7)));
            }

            return true;
        };
        output.ConnectDmaBufWithoutDevice(
            outputMemory,
            [DrmFormatModifier.Linear],
            cancellationToken: TestContext.CancellationToken
        );
        uint node = await output.WaitForNodeIdAsync(cts.Token);

        TaskCompletionSource<(byte First, byte Last, PipeWireBufferType Type)> seen = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var capture = new PipeWireVideoCapture(
            ctx,
            string.Create(
                CultureInfo.InvariantCulture,
                $"pwnet-fallback-sink-{Environment.ProcessId}"
            )
        );
        capture.FrameReady += (_, frame) =>
        {
            if (frame.Pixels.Length >= frame.Stride * Height)
            {
                seen.TrySetResult(
                    (frame.Pixels[0], frame.Pixels[(Height - 1) * frame.Stride], frame.BufferType)
                );
            }
        };
        capture.Connect(
            PipeWireTarget.Id(node),
            new()
            {
                PreferredFormats = [PixelFormat.Bgra],
                PreferredWidth = Width,
                PreferredHeight = Height,
            },
            TestContext.CancellationToken
        );

        (byte first, byte last, PipeWireBufferType type) = await seen.Task.WaitAsync(cts.Token);
        Assert.AreEqual((byte)0x20, first);
        Assert.AreEqual((byte)(0x20 + ((Height - 1) % 7)), last);
        Assert.AreNotEqual(PipeWireBufferType.DmaBuf, type, "the consumer took memory");
        Assert.AreEqual(0, Volatile.Read(ref shared), "no shared buffer was asked for");
    }
}
