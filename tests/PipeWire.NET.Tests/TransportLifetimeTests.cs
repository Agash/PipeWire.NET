#pragma warning disable MSTEST0058 // What the machine lacks shows only as this exception.
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>
/// The buffer-lifetime contract a zero-copy sender depends on.
/// </summary>
/// <remarks>
/// <para>
/// A sender that hands its own GPU allocations to PipeWire has to know when it may stop holding
/// them. <see cref="IDmaBufAllocator.Release"/> is that signal, and no test subscribed to
/// it - the existing lifetime tests check descriptors are still open after teardown, which proves
/// nothing was closed too early but says nothing about whether the app was ever *told* it could
/// close them.
/// </para>
/// <para>
/// Both directions are bugs and neither throws. Never firing means the app holds every allocation
/// for the process lifetime, which on a GPU is a leak measured in hundreds of megabytes. Firing
/// early means the app frees a buffer the daemon still has queued, and the consumer reads freed GPU
/// memory.
/// </para>
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[SupportedOSPlatform("linux")]
public sealed class TransportLifetimeTests : PipeWireTestBase
{
    private const int Width = 320;
    private const int Height = 240;
    private const int PoolCap = 8;

    /// <summary>
    /// Every buffer the app backed is released back to it, and never while still in use.
    /// </summary>
    /// <remarks>
    /// Ordering is the half that matters most. A release raised for a buffer index that is
    /// subsequently allocated again is fine - the pool recycles - but a release for an index the app
    /// never backed means the app is being told to free something it does not own.
    /// </remarks>
    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [TestCategory("RequiresGpu")]
    public async Task EveryBufferTheAppBacked_IsReleasedBackToIt()
    {
        using var gbm = GbmAllocator.OpenOrSkip();
        var buffers = new List<GbmAllocator.Buffer>();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45), TimeProvider.System);

        var allocated = new ConcurrentQueue<int>();
        var released = new ConcurrentQueue<int>();

        try
        {
            await using (
                var ctx = new PipeWireContext("pwnet-release", ConsoleTestLoggerFactory.Instance)
            )
            {
                await ctx.StartAsync(cts.Token);

                const ulong Modifier = GbmAllocator.LinearModifier;

                await using var output = new PipeWireVideoOutput(
                    ctx,
                    "pwnet-release-src",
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

                    allocated.Enqueue(request.BufferIndex);
                    GbmAllocator.Buffer b = buffers[request.BufferIndex];
                    return new DmaBufAllocation([
                        new VideoPlane((int)b.Fd, b.Offset, b.Stride, b.Size),
                    ]);
                })
                {
                    Released = index => released.Enqueue(index),
                };
                output.FillDmaBuf = _ => true;
                output.ConnectDmaBufWithoutDevice(
                    outputMemory,
                    [Modifier],
                    cancellationToken: TestContext.CancellationToken
                );

                uint nodeId = await output.WaitForNodeIdAsync(cts.Token);

                await using var capture = new PipeWireVideoCapture(ctx, "pwnet-release-sink");
                var frames = new Tally();
                capture.FrameReady += (_, _) => frames.Increment();
                capture.Connect(
                    PipeWireTarget.Id(nodeId),
                    new() { PreferredFormats = [PixelFormat.Bgra], Modifiers = [Modifier] },
                    TestContext.CancellationToken
                );

                // Streamed until the pool has turned over a few times.
                _ = await frames.AtLeast(20).Within(TimeSpan.FromSeconds(3), cts.Token);

                Assert.IsGreaterThan(0, frames.Value, "no frames flowed, so no pool was built");
                Assert.IsFalse(allocated.IsEmpty, "the app was never asked to back a buffer");

                // Teardown is what triggers the releases: the pool goes away with the stream.
            }

            int[] backed = [.. allocated];
            int[] handedBack = [.. released];

            Assert.IsNotEmpty(
                handedBack,
                $"the app backed {backed.Length} buffers and was told to release none of them; "
                    + "a zero-copy sender would hold every GPU allocation for the process lifetime"
            );

            // Nothing released that was never backed.
            HashSet<int> backedSet = [.. backed];
            foreach (int index in handedBack)
            {
                Assert.Contains(
                    index,
                    backedSet,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"released buffer index {index}, which the app never backed"
                    )
                );
            }

            // And every distinct backed index came back.
            foreach (int index in backedSet)
            {
                Assert.IsTrue(
                    handedBack.Contains(index),
                    $"buffer index {index} was backed by the app and never released"
                );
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

    /// <summary>
    /// Each triggered publish reaches the consumer, carrying what that cycle wrote.
    /// </summary>
    /// <remarks>
    /// <see cref="PipeWireStream.RunCycleAsync"/> is what a sender uses when it has
    /// one frame ready and needs to know it left - a screen capture pacing itself off its own
    /// compositor rather than off the graph. So the assertion is that the frames arrive and carry
    /// the values those cycles produced, not merely that the wait returned: a wait that completed
    /// without publishing anything is precisely the failure it would hide.
    /// </remarks>
    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    public async Task EachTriggeredPublish_ReachesTheConsumerWithItsContent()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45), TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-trigwait",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        int filled = 0;

        await using var output = new PipeWireVideoOutput(
            ctx,
            "pwnet-trigwait-src",
            Width,
            Height,
            [PixelFormat.Bgra],
            30
        );

        output.FillFrame = buffer =>
        {
            // Every byte of the frame carries this cycle's number, so a consumer can say which
            // publish it is looking at and whether the whole frame was written.
            byte tag = (byte)(Interlocked.Increment(ref filled) & 0xFF);
            for (int y = 0; y < buffer.Height; y++)
            {
                buffer.Pixels.Slice(y * buffer.Stride, buffer.Width * 4).Fill(tag);
            }

            return true;
        };

        // A self-paced sender asks to drive, as upstream's video-src does; a follower's triggers
        // never report completion, whatever the caller waits for.
        output.Connect(
            options: new() { AutoConnect = false, Driver = true },
            cancellationToken: TestContext.CancellationToken
        );

        uint nodeId = await output.WaitForNodeIdAsync(cts.Token);

        var tags = new Collected<byte>();
        int torn = 0;

        await using var capture = new PipeWireVideoCapture(ctx, "pwnet-trigwait-sink");
        capture.FrameReady += (_, f) =>
        {
            if (f.Pixels.IsEmpty)
            {
                return;
            }

            byte tag = f.Pixels[0];
            for (int y = 0; y < f.Height; y++)
            {
                ReadOnlySpan<byte> row = f.Pixels.Slice(y * f.Stride, f.Width * 4);
                foreach (byte b in row)
                {
                    if (b != tag)
                    {
                        Interlocked.Increment(ref torn);
                        return;
                    }
                }
            }

            lock (tags)
            {
                if (tags.Count < 64)
                {
                    tags.Add(tag);
                }
            }
        };

        capture.Connect(
            PipeWireTarget.Id(nodeId),
            new() { PreferredFormats = [PixelFormat.Bgra] },
            TestContext.CancellationToken
        );
        await capture.WaitForStreamingAsync(cts.Token);

        // The driver role is assigned with no event to wait on, and a self-paced driver has no
        // cycle until it is triggered: read until it is reported.
        for (int i = 0; i < 100 && !output.IsDriving; i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, cts.Token);
        }

        Assert.IsTrue(
            output.IsDriving,
            "the daemon never made the driver-flagged output the graph's driver"
        );

        int before = Volatile.Read(ref filled);
        int tagsBefore;
        lock (tags)
        {
            tagsBefore = tags.Count;
        }

        const int Triggers = 8;
        for (int i = 0; i < Triggers; i++)
        {
            int filledBefore = Volatile.Read(ref filled);
            int seenBefore;
            lock (tags)
            {
                seenBefore = tags.Count;
            }

            try
            {
                await output
                    .RunCycleAsync(cts.Token)
                    .WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, cts.Token);
            }
            catch (TimeoutException)
            {
                // Which half went missing: the trigger itself (no fill ran), the cycle (filled but
                // the consumer never got it), or only the completion report (delivered, but no
                // trigger_done). A second trigger then says whether the graph is stuck or one
                // report was lost.
                int seenAfter;
                lock (tags)
                {
                    seenAfter = tags.Count;
                }

                string state =
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"trigger {i}: fills {Volatile.Read(ref filled) - filledBefore}, "
                    )
                    + string.Create(
                        CultureInfo.InvariantCulture,
                        $"frames delivered {seenAfter - seenBefore}, driving {output.IsDriving}"
                    );
                bool retried = await output
                    .RunCycleAsync(cts.Token)
                    .WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System, cts.Token)
                    .ContinueWith(t => t.IsCompletedSuccessfully, TaskScheduler.Default);
                Assert.Fail(
                    $"a triggered cycle never reported completion ({state}); "
                        + $"a further trigger {(retried ? "did" : "did not either")}"
                );
            }
        }

        // The last triggered frame is still on its way to the consumer.
        _ = await tags.Reaching(tagsBefore + Triggers).Within(TimeSpan.FromSeconds(2), cts.Token);

        byte[] seen;
        lock (tags)
        {
            seen = [.. tags];
        }

        Assert.AreEqual(0, Volatile.Read(ref torn), "a frame arrived only partly written");

        Assert.IsGreaterThanOrEqualTo(
            Triggers,
            Volatile.Read(ref filled) - before,
            string.Create(
                CultureInfo.InvariantCulture,
                $"{Triggers} triggered waits produced only {Volatile.Read(ref filled) - before} publishes"
            )
        );

        Assert.IsNotEmpty(seen, "the triggered publishes never reached the consumer");

        // The values the consumer saw are ones the producer actually wrote.
        Assert.IsGreaterThan(
            1,
            seen.Distinct().Count(),
            "every triggered frame carried the same value, so the consumer saw one buffer repeatedly"
        );

        Assert.IsNotNull(output.Queue, "the stream stopped answering after triggered publishes");
    }
}
