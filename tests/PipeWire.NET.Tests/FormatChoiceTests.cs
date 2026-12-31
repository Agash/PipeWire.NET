using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>
/// An output offering several pixel formats lets the consumer pick one, as a camera node enumerates
/// every format it produces, and writes its frames in the one picked.
/// </summary>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class FormatChoiceTests : PipeWireTestBase
{
    private const int Width = 64;
    private const int Height = 32;
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task Constructor_UnknownOrRepeatedFormat_Throws()
    {
        await using var ctx = new PipeWireContext(
            "pwnet-formats",
            ConsoleTestLoggerFactory.Instance
        );
        Assert.ThrowsExactly<ArgumentException>(() =>
            new PipeWireVideoOutput(ctx, "pwnet-formats-empty", Width, Height, [])
        );
        Assert.ThrowsExactly<ArgumentException>(() =>
            new PipeWireVideoOutput(
                ctx,
                "pwnet-formats-unknown",
                Width,
                Height,
                [PixelFormat.Unknown]
            )
        );
        Assert.ThrowsExactly<ArgumentException>(() =>
            new PipeWireVideoOutput(
                ctx,
                "pwnet-formats-twice",
                Width,
                Height,
                [PixelFormat.Bgra, PixelFormat.Nv12, PixelFormat.Bgra]
            )
        );

        await using var bgra = new PipeWireVideoOutput(ctx, "pwnet-formats-default", Width, Height);
        Assert.AreSequenceEqual([PixelFormat.Bgra], [.. bgra.Formats]);
    }

    [TestMethod]
    [DataRow(PixelFormat.Bgra)]
    [DataRow(PixelFormat.Nv12)]
    public async Task MemoryOutput_ConsumerPicksAnOfferedFormat_WritesInIt(PixelFormat wanted)
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using var ctx = new PipeWireContext(
            "pwnet-formats",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        int filled = (int)PixelFormat.Unknown;
        await using var output = new PipeWireVideoOutput(
            ctx,
            string.Create(
                CultureInfo.InvariantCulture,
                $"pwnet-formats-src-{Environment.ProcessId}"
            ),
            Width,
            Height,
            [PixelFormat.Nv12, PixelFormat.Bgra]
        );
        output.FillFrame = buffer =>
        {
            Volatile.Write(ref filled, (int)buffer.Format);
            buffer.Pixels.Fill(0x5A);
            return true;
        };
        output.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );
        uint node = await output.WaitForNodeIdAsync(cts.Token);

        TaskCompletionSource<(PixelFormat Format, byte First)> seen = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var capture = new PipeWireVideoCapture(
            ctx,
            string.Create(
                CultureInfo.InvariantCulture,
                $"pwnet-formats-sink-{Environment.ProcessId}"
            )
        );
        capture.FrameReady += (_, frame) =>
        {
            if (frame.Pixels.Length >= Width * Height)
            {
                seen.TrySetResult((frame.Format, frame.Pixels[0]));
            }
        };
        capture.Connect(
            PipeWireTarget.Id(node),
            new()
            {
                PreferredFormats = [wanted],
                PreferredWidth = Width,
                PreferredHeight = Height,
            },
            TestContext.CancellationToken
        );

        (PixelFormat format, byte first) = await seen.Task.WaitAsync(cts.Token);
        Assert.AreEqual(wanted, format, "the consumer reads the format it asked for");
        Assert.IsNotNull(output.NegotiatedFormat);
        Assert.AreEqual(wanted, output.NegotiatedFormat.Value.PixelFormat);
        Assert.AreEqual(
            wanted,
            (PixelFormat)Volatile.Read(ref filled),
            "the fill handler writes it"
        );
        Assert.AreEqual((byte)0x5A, first);
    }

    [TestMethod]
    public async Task DmaBufOutput_MemoryConsumerPicksASecondFormat_GetsItThroughTheFallback()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using var ctx = new PipeWireContext(
            "pwnet-formats",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        int shared = 0;
        int filled = (int)PixelFormat.Unknown;
        await using var output = new PipeWireVideoOutput(
            ctx,
            string.Create(
                CultureInfo.InvariantCulture,
                $"pwnet-formats-gpu-{Environment.ProcessId}"
            ),
            Width,
            Height,
            [PixelFormat.Nv12, PixelFormat.Bgra]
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
            Volatile.Write(ref filled, (int)buffer.Format);
            for (int y = 0; y < buffer.Height; y++)
            {
                buffer.Pixels.Slice(y * buffer.Stride, buffer.Width * 4).Fill(0x33);
            }

            return true;
        };
        output.ConnectDmaBufWithoutDevice(
            outputMemory,
            [DrmFormatModifier.Linear],
            cancellationToken: TestContext.CancellationToken
        );
        uint node = await output.WaitForNodeIdAsync(cts.Token);

        TaskCompletionSource<(PixelFormat Format, PipeWireBufferType Type, byte First)> seen = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var capture = new PipeWireVideoCapture(
            ctx,
            string.Create(
                CultureInfo.InvariantCulture,
                $"pwnet-formats-gpu-sink-{Environment.ProcessId}"
            )
        );
        capture.FrameReady += (_, frame) =>
        {
            if (frame.Pixels.Length >= frame.Stride * Height)
            {
                seen.TrySetResult((frame.Format, frame.BufferType, frame.Pixels[0]));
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

        (PixelFormat format, PipeWireBufferType type, byte first) = await seen.Task.WaitAsync(
            cts.Token
        );
        Assert.AreEqual(PixelFormat.Bgra, format);
        Assert.AreNotEqual(PipeWireBufferType.DmaBuf, type, "the consumer took memory");
        Assert.IsNotNull(output.NegotiatedFormat);
        Assert.AreEqual(PixelFormat.Bgra, output.NegotiatedFormat.Value.PixelFormat);
        Assert.AreEqual(PixelFormat.Bgra, (PixelFormat)Volatile.Read(ref filled));
        Assert.AreEqual((byte)0x33, first);
        Assert.AreEqual(0, Volatile.Read(ref shared), "no shared buffer was asked for");
    }

    [TestMethod]
    public async Task Output_WithoutADescription_IsListedByItsName()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using var ctx = new PipeWireContext(
            "pwnet-formats",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);
        string name = string.Create(
            CultureInfo.InvariantCulture,
            $"pwnet-described-{Environment.ProcessId}"
        );
        await using var output = new PipeWireVideoOutput(ctx, name, Width, Height);
        output.FillFrame = buffer => false;
        output.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );
        uint node = await output.WaitForNodeIdAsync(cts.Token);

        await using var registry = new PipeWireRegistry(ctx);
        await registry.ReadyAsync(cts.Token);
        PipeWireNode listed = registry.Nodes.Single(n => n.Id == node);
        Assert.AreEqual(name, listed.Description);
    }
}
