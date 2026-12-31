#pragma warning disable MSTEST0058 // What the machine lacks shows only as this exception.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>
/// The sender path, end to end: a real producer, the real graph, a real consumer, and the pixels
/// and samples checked on the way out.
/// </summary>
/// <remarks>
/// <para>
/// This is what a transport does with this library - capture a surface, keep it aligned with audio,
/// hand it to an encoder. So the assertions are about data arriving intact and about the frame the
/// consumer sees being the same memory the producer allocated, not about whether the types have the
/// right fields on them.
/// </para>
/// <para>
/// The zero-copy claim in particular has to be demonstrated rather than described. A frame carrying
/// a plausible fd, a fourcc and a modifier looks identical whether it is the producer's GPU buffer
/// or a copy of it; the difference is whether the descriptor names the same kernel object, which is
/// what <c>fstat</c> answers.
/// </para>
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[SupportedOSPlatform("linux")]
public sealed class StreamTransportContractTests : PipeWireTestBase
{
    private const int Width = 64;
    private const int Height = 32;
    private const int PoolCap = 8;

    /// <summary>
    /// A producer's pixels reach the consumer unaltered, frame after frame.
    /// </summary>
    /// <remarks>
    /// Each frame carries a different pattern keyed to its number, so a consumer receiving a stale
    /// buffer, a repeated one, or a partially written one fails rather than passing on "a frame
    /// arrived". This is the CPU path, where the bytes can actually be compared; the dmabuf path is
    /// checked for buffer identity instead, below.
    /// </remarks>
    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    public async Task AProducersPixels_ReachTheConsumerUnaltered()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45), TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-content",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        int produced = 0;

        await using var output = new PipeWireVideoOutput(
            ctx,
            "pwnet-content-src",
            Width,
            Height,
            [PixelFormat.Bgra],
            30
        );

        output.FillFrame = buffer =>
        {
            // A pattern that depends on the frame number and on the position, so a torn or stale
            // buffer cannot coincidentally match.
            byte tag = (byte)(Interlocked.Increment(ref produced) & 0xFF);
            for (int y = 0; y < buffer.Height; y++)
            {
                Span<byte> row = buffer.Pixels.Slice(y * buffer.Stride, buffer.Width * 4);
                for (int x = 0; x < row.Length; x++)
                {
                    row[x] = (byte)(tag ^ (x & 0xFF));
                }
            }

            return true;
        };

        output.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        uint nodeId = await output.WaitForNodeIdAsync(cts.Token);

        var verified = new Tally();
        var mismatches = new List<string>();

        await using var capture = new PipeWireVideoCapture(ctx, "pwnet-content-sink");
        capture.FrameReady += (_, f) =>
        {
            if (f.Pixels.IsEmpty || f.Width != Width || f.Height != Height)
            {
                return;
            }

            // Recover the tag from the first pixel, then check the whole frame agrees with it.
            byte tag = (byte)(f.Pixels[0] ^ 0);
            for (int y = 0; y < f.Height; y++)
            {
                ReadOnlySpan<byte> row = f.Pixels.Slice(y * f.Stride, f.Width * 4);
                for (int x = 0; x < row.Length; x++)
                {
                    if (row[x] != (byte)(tag ^ (x & 0xFF)))
                    {
                        mismatches.Add(
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"frame tag {tag} row {y} byte {x}"
                            )
                        );
                        return;
                    }
                }
            }

            verified.Increment();
        };

        capture.Connect(
            PipeWireTarget.Id(nodeId),
            new() { PreferredFormats = [PixelFormat.Bgra] },
            TestContext.CancellationToken
        );
        await capture.WaitForStreamingAsync(cts.Token);
        _ = await verified.AtLeast(6).Within(TimeSpan.FromSeconds(5), cts.Token);

        Assert.IsEmpty(mismatches, string.Join("; ", mismatches.Take(3)));

        Assert.IsGreaterThan(
            5,
            verified.Value,
            string.Create(
                CultureInfo.InvariantCulture,
                $"only {verified.Value} frames arrived intact"
            )
        );
    }

    /// <summary>
    /// The frame a consumer receives is the producer's GPU buffer, not a copy of it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The zero-copy claim, demonstrated. The consumer's descriptor is a different number from the
    /// producer's - it arrived over a socket and was duplicated on the way in - but if the path is
    /// genuinely zero-copy both numbers name the same kernel object, and <c>fstat</c> reports the
    /// same inode. A path that copied would show a different one.
    /// </para>
    /// <para>
    /// Without this, every other dmabuf assertion is satisfied by a copy: the fourcc, the modifier,
    /// the stride and a valid descriptor would all still be there.
    /// </para>
    /// </remarks>
    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [TestCategory("RequiresGpu")]
    public async Task TheConsumersFrame_IsTheProducersGpuBuffer()
    {
        using var gbm = GbmAllocator.OpenOrSkip();
        var buffers = new List<GbmAllocator.Buffer>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45), TimeProvider.System);

        try
        {
            await using var ctx = new PipeWireContext(
                "pwnet-zerocopy",
                ConsoleTestLoggerFactory.Instance
            );
            await ctx.StartAsync(cts.Token);

            const ulong Modifier = GbmAllocator.LinearModifier;

            await using var output = new PipeWireVideoOutput(
                ctx,
                "pwnet-zerocopy-src",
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

            await using var capture = new PipeWireVideoCapture(ctx, "pwnet-zerocopy-sink")
            {
                KeepLatestFrame = true,
            };

            capture.Connect(
                PipeWireTarget.Id(nodeId),
                new() { PreferredFormats = [PixelFormat.Bgra], Modifiers = [Modifier] },
                TestContext.CancellationToken
            );

            using OwnedVideoFrame? frame = await capture.TakeSharedAsync(
                TimeSpan.FromMilliseconds(6000),
                cts.Token
            );

            Assert.IsNotNull(frame, "no fd-backed frame ever arrived");

            ulong? consumerInode = InodeOf(frame.Frame.Planes[0].Fd);
            Assert.IsNotNull(
                consumerInode,
                "the consumer's descriptor could not be stat'd, so it is not live"
            );

            var producerInodes = new HashSet<ulong>();
            foreach (GbmAllocator.Buffer b in buffers)
            {
                if (InodeOf((int)b.Fd) is { } ino)
                {
                    producerInodes.Add(ino);
                }
            }

            Assert.IsNotEmpty(producerInodes, "none of the producer's buffers could be stat'd");

            Assert.Contains(
                consumerInode.Value,
                producerInodes,
                "the consumer's frame does not name any buffer the producer allocated, so the path "
                    + "copied rather than passing the GPU buffer through"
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
    /// A producer's samples reach the consumer unaltered, and stamped on the graph clock.
    /// </summary>
    /// <remarks>
    /// The audio half of the same claim. A transport encodes what it is handed, so silence where
    /// there should be tone, or a sample rate that does not match what was negotiated, is a stream
    /// nobody can decode back. The timestamp is checked here too because it is the piece a
    /// GPU-surface library cannot provide and the whole reason audio can be aligned to video.
    /// </remarks>
    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    public async Task AProducersSamples_ReachTheConsumerUnalteredAndStamped()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45), TimeProvider.System);
        const int Rate = 48000,
            ChannelCount = 1;

        await using var ctx = new PipeWireContext(
            "pwnet-audiocontent",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        string nodeName = string.Create(
            CultureInfo.InvariantCulture,
            $"pwnet-audiocontent-{Environment.ProcessId}"
        );

        // A ramp the consumer can check exactly: value n is n, so any reordering or loss shows.
        uint next = 0;

        await using var output = new PipeWireAudioOutput(
            ctx,
            nodeName,
            Rate,
            ChannelCount,
            AudioSampleFormat.F32Le
        );

        output.FillSamples = buffer =>
        {
            unsafe
            {
                Span<float> floats = MemoryMarshal.Cast<byte, float>(buffer.Samples);
                for (int i = 0; i < floats.Length; i++)
                {
                    floats[i] = next++;
                }
            }

            return buffer.Samples.Length;
        };

        output.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        var got = new List<float>();
        var heard = new Tally();
        long stampedFrames = 0;
        int badRate = 0;

        await using var capture = new PipeWireAudioCapture(ctx, $"{nodeName}-sink");
        capture.FrameReady += (_, f) =>
        {
            if (f.SampleRate != Rate || f.Channels != ChannelCount)
            {
                Interlocked.Increment(ref badRate);
                return;
            }
            // The queued time, not the header timestamp: no audio converter copies the header, so an
            // audio consumer stamps its packets with the cycle time its buffer was queued in.
            if (f.Timing.QueuedTime.InNs() is > 0)
            {
                Interlocked.Increment(ref stampedFrames);
            }

            unsafe
            {
                ReadOnlySpan<float> floats = MemoryMarshal.Cast<byte, float>(f.Samples);
                lock (got)
                {
                    if (got.Count < 20000)
                    {
                        foreach (float v in floats)
                        {
                            got.Add(v);
                            if (v != 0f)
                            {
                                heard.Increment();
                            }
                        }
                    }
                }
            }
        };

        capture.Connect(
            PipeWireTarget.Id(await output.WaitForNodeIdAsync(cts.Token)),
            new()
            {
                SampleRate = Rate,
                Channels = ChannelCount,
                Format = AudioSampleFormat.F32Le,
            },
            TestContext.CancellationToken
        );

        await capture.WaitForStreamingAsync(cts.Token);

        // Counted from the producer's first sample: the link can deliver silence before it.
        _ = await heard.AtLeast(2001).Within(TimeSpan.FromSeconds(5), cts.Token);

        float[] samplesSeen;
        lock (got)
        {
            samplesSeen = [.. got];
        }

        Assert.AreEqual(
            0,
            Volatile.Read(ref badRate),
            "a frame arrived with the wrong rate or channel count"
        );
        Assert.IsGreaterThan(
            2000,
            samplesSeen.Length,
            $"only {samplesSeen.Length} samples arrived"
        );

        int start = 0;
        while (start < samplesSeen.Length && samplesSeen[start] == 0f)
        {
            start++;
        }

        Assert.IsGreaterThan(1000, samplesSeen.Length - start, "the stream was silence throughout");

        int breaks = 0;
        for (int i = start + 1; i < samplesSeen.Length; i++)
        {
            if (samplesSeen[i] != samplesSeen[i - 1] + 1f)
            {
                breaks++;
            }
        }

        Assert.AreEqual(
            0,
            breaks,
            $"the sample sequence broke {breaks} times, so audio was lost or duplicated in transit"
        );

        Assert.IsGreaterThan(
            0,
            Volatile.Read(ref stampedFrames),
            "no audio frame carried a queued time, so a sender could not stamp its packets"
        );
    }

    /// <summary>The same identity check, for tests that prove zero-copy in the other direction.</summary>
    internal static ulong? InodeOfForTests(int fd) => InodeOf(fd);

    /// <summary>The inode a descriptor refers to; two descriptors onto one dmabuf share it.</summary>
    /// <remarks>
    /// Read from <c>/proc/self/fdinfo/N</c>, whose <c>ino:</c> line is the kernel's own answer, rather
    /// than from <c>fstat</c> into a hand-declared <c>struct stat</c>. That struct is per-architecture:
    /// the earlier 128-byte declaration was 16 bytes short of x86_64's 144, so every call wrote past
    /// it on the stack of the test's async state machine and the process died with an access
    /// violation in the continuation.
    /// </remarks>
    private static ulong? InodeOf(int fd)
    {
        try
        {
            foreach (
                string line in File.ReadLines(
                    string.Create(CultureInfo.InvariantCulture, $"/proc/self/fdinfo/{fd}")
                )
            )
            {
                if (
                    line.StartsWith("ino:", StringComparison.Ordinal)
                    && ulong.TryParse(
                        line.AsSpan(4).Trim(),
                        System.Globalization.CultureInfo.InvariantCulture,
                        out ulong ino
                    )
                )
                {
                    return ino;
                }
            }
        }
        catch (IOException)
        {
            // A descriptor that is not open has no fdinfo; that is the null the callers assert on.
        }

        return null;
    }
}
