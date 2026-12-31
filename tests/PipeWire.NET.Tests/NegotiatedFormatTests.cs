using System.Runtime.Versioning;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>What a producer says about its pictures reaches the consumer: rate, colour and rotation.</summary>
[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
public sealed class NegotiatedFormatTests : PipeWireTestBase
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NegotiatedFormat_OfAStream_IsTheOneOfItsProducer(bool isVariable)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30), TimeProvider.System);
        await using var context = new PipeWireContext(
            "pwnet-format",
            ConsoleTestLoggerFactory.Instance
        );
        await context.StartAsync(cts.Token);
        var color = new VideoColorInfo(
            VideoColorRange.Limited,
            VideoColorMatrix.Bt601,
            VideoTransferFunction.Bt709,
            VideoColorPrimaries.Bt709
        );
        var rate = new VideoFrameRate(30000, 1001);
        await using var output = new PipeWireVideoOutput(
            context,
            "pwnet-format-src",
            64,
            32,
            [PixelFormat.Nv12],
            rate,
            color
        )
        {
            HasVariableFrameRate = isVariable,
            Transform = VideoTransform.Rotate90,
            FillFrame = buffer =>
            {
                buffer.Pixels.Clear();
                return true;
            },
        };
        Assert.IsNull(output.NegotiatedFormat);
        output.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        var seen = new TaskCompletionSource<VideoTransform>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var capture = new PipeWireVideoCapture(context, "pwnet-format-sink");
        capture.FrameReady += (_, frame) => seen.TrySetResult(frame.Transform);
        capture.Connect(
            PipeWireTarget.Id(await output.WaitForNodeIdAsync(cts.Token)),
            cancellationToken: TestContext.CancellationToken
        );

        Assert.AreEqual(VideoTransform.Rotate90, await seen.Task.WaitAsync(cts.Token));
        Assert.IsNotNull(capture.NegotiatedFormat);
        VideoFormat format = capture.NegotiatedFormat.Value;
        Assert.AreEqual(PixelFormat.Nv12, format.PixelFormat);
        Assert.AreEqual(64, format.Width);
        Assert.AreEqual(32, format.Height);
        Assert.AreEqual(isVariable ? VideoFrameRate.Variable : rate, format.FrameRate);
        Assert.AreEqual(isVariable ? rate : null, format.MaxFrameRate);
        Assert.AreEqual(color.Range, format.Color.Range);
        Assert.AreEqual(color.Matrix, format.Color.Matrix);
        Assert.AreEqual(color.Transfer, format.Color.Transfer);
        Assert.AreEqual(color.Primaries, format.Color.Primaries);
    }

    [TestMethod]
    [DataRow(30000, 1001, "30000/1001")]
    [DataRow(60, 1, "60")]
    [DataRow(0, 1, "variable")]
    public void ToString_OfAFrameRate_SaysItExactly(
        int numerator,
        int denominator,
        string expected
    ) => Assert.AreEqual(expected, new VideoFrameRate(numerator, denominator).ToString());
}
