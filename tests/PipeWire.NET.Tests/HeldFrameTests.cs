using System.Runtime.Versioning;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>What a frame that is kept without a copy goes on to be while its stream moves on or ends.</summary>
[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
public sealed class HeldFrameTests : PipeWireTestBase
{
    private const int Width = 64;
    private const int Height = 32;

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Hold_WhileTheStreamRunsAndAfterItEnds_KeepsThePixels(bool bringsMemory)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30), TimeProvider.System);
        await using var context = new PipeWireContext(
            "pwnet-held",
            ConsoleTestLoggerFactory.Instance
        );
        await context.StartAsync(cts.Token);
        await using PipeWireVideoOutput output = await StartSourceAsync(
            context,
            bringsMemory,
            cts.Token
        );

        var kept = new TaskCompletionSource<(OwnedVideoFrame Frame, byte Value)>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var frames = new Tally();
        var capture = new PipeWireVideoCapture(context, "pwnet-held-sink");
        try
        {
            capture.FrameReady += (_, frame) =>
            {
                if (!kept.Task.IsCompleted)
                {
                    OwnedVideoFrame held = frame.Hold();
                    if (!kept.TrySetResult((held, frame.Pixels[0])))
                    {
                        held.Dispose();
                    }
                }

                _ = frames.Increment();
            };
            capture.Connect(
                PipeWireTarget.Id(await output.WaitForNodeIdAsync(cts.Token)),
                new() { PreferredFormats = [PixelFormat.Bgra] },
                TestContext.CancellationToken
            );

            (OwnedVideoFrame frame, byte value) = await kept.Task.WaitAsync(cts.Token);
            using (frame)
            {
                Assert.AreEqual(bringsMemory, !frame.Frame.Planes.IsEmpty);

                // More than the pool has, so that every other buffer was written again.
                Assert.IsTrue(
                    await frames.AtLeast(40).Within(TimeSpan.FromSeconds(10), cts.Token),
                    "the stream stood still while a frame was kept"
                );
                AssertIntact(frame, value);

                await capture.DisposeAsync();
                AssertIntact(frame, value);
            }
        }
        finally
        {
            await capture.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task Hold_OfTheSameBufferTwice_HasTheSameDescriptor()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30), TimeProvider.System);
        await using var context = new PipeWireContext(
            "pwnet-held-fd",
            ConsoleTestLoggerFactory.Instance
        );
        await context.StartAsync(cts.Token);
        await using PipeWireVideoOutput output = await StartSourceAsync(
            context,
            bringsMemory: true,
            cts.Token
        );

        // By the descriptor of the stream, which is the same for a buffer as long as the pool lives.
        var descriptors = new Dictionary<int, HashSet<int>>();
        var frames = new Tally();
        await using (var capture = new PipeWireVideoCapture(context, "pwnet-held-fd-sink"))
        {
            capture.FrameReady += (_, frame) =>
            {
                using OwnedVideoFrame held = frame.Hold();
                int own = held.Frame.Planes[0].Fd;
                if (!descriptors.TryGetValue(frame.Planes[0].Fd, out HashSet<int>? seen))
                {
                    descriptors.Add(frame.Planes[0].Fd, seen = []);
                }

                _ = seen.Add(own);
                _ = frames.Increment();
            };
            capture.Connect(
                PipeWireTarget.Id(await output.WaitForNodeIdAsync(cts.Token)),
                new() { PreferredFormats = [PixelFormat.Bgra] },
                TestContext.CancellationToken
            );
            Assert.IsTrue(
                await frames.AtLeast(40).Within(TimeSpan.FromSeconds(10), cts.Token),
                "a frame that was kept and released did not go back to the producer"
            );
        }

        foreach ((int stream, HashSet<int> own) in descriptors)
        {
            Assert.HasCount(1, own, "a GPU import could not be kept for the buffer");
            Assert.DoesNotContain(stream, own, "a kept frame has the descriptor of the stream");
        }
    }

    // Every frame has one value in all its bytes, so a frame that was written over shows. Its memory is shared by the
    // output, or by the daemon, which gives the consumer no descriptor.
    private static async Task<PipeWireVideoOutput> StartSourceAsync(
        PipeWireContext context,
        bool bringsMemory,
        CancellationToken cancellationToken
    )
    {
        byte value = 0;
        var output = new PipeWireVideoOutput(
            context,
            "pwnet-held-src",
            Width,
            Height,
            [PixelFormat.Bgra],
            30
        )
        {
            HostMemoryFallback = bringsMemory,
            FillFrame = buffer =>
            {
                buffer.Pixels.Fill(++value);
                return true;
            },
        };
        if (bringsMemory)
        {
            output.ConnectDmaBufWithoutDevice(
                new TestAllocator(_ => null),
                [DrmFormatModifier.Linear],
                cancellationToken: cancellationToken
            );
        }
        else
        {
            output.Connect(
                options: new() { AutoConnect = false },
                cancellationToken: cancellationToken
            );
        }

        _ = await output.WaitForNodeIdAsync(cancellationToken);
        return output;
    }

    private static void AssertIntact(OwnedVideoFrame kept, byte value)
    {
        VideoFrame frame = kept.Frame;
        Assert.HasCount(Width * Height * 4, frame.Pixels);
        Assert.IsFalse(
            frame.Pixels.ContainsAnyExcept(value),
            "the producer wrote into a frame that was kept"
        );
        if (frame.Planes.IsEmpty)
        {
            return;
        }

        Assert.IsNull(
            GraphSurfaceTests.CompareMappedPixels(frame),
            "the descriptor of the kept frame is not its memory"
        );
    }
}
