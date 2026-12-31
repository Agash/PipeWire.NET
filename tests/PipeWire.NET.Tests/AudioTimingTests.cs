using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>
/// The timing an audio stream reports, which is what anything aligning audio with video depends on.
/// </summary>
/// <remarks>
/// PipeWire audio carries no per-buffer header PTS, so a consumer reading only the header sees no
/// timestamp on any audio frame ever. Everything here exists because that failure is invisible: the
/// audio plays, the frames arrive, and only the attempt to line them up against video shows that
/// there was never anything to line up with.
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class AudioTimingTests : PipeWireTestBase
{
    private const int Rate = 48000;
    private const int Channels = 2;
    private const AudioSampleFormat Format = AudioSampleFormat.F32Le;
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(40);

    /// <summary>
    /// Every audio frame carries the cycle time it was queued in, it advances, and the header
    /// timestamp the output wrote does not survive the converters in between.
    /// </summary>
    /// <remarks>
    /// The queued time is what an audio consumer aligns on, so a regression here does not throw - it
    /// reports null on every frame, and A/V sync silently becomes impossible. The header half pins why
    /// the two are separate properties: the output stamps every buffer, and still no audio consumer
    /// sees it, because audioconvert does not copy <c>spa_meta_header</c>.
    /// </remarks>
    [TestMethod]
    public async Task AudioFrames_CarryAdvancingQueuedTimesAndNoHeaderTimestamp()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-audiots",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry reg = session.Registry;

        string nodeName = string.Create(
            CultureInfo.InvariantCulture,
            $"pwnet-audiots-{Environment.ProcessId}"
        );
        await using var output = new PipeWireAudioOutput(ctx, nodeName, Rate, Channels, Format);
        output.FillSamples = buffer =>
        {
            buffer.Samples.Clear();
            return buffer.Samples.Length;
        };
        output.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        await reg.WaitUntilAsync(g => g.Nodes.Any(n => n.Name == nodeName), cts.Token);

        var stamps = new Collected<long>();
        int missing = 0;
        int headers = 0;

        await using var capture = new PipeWireAudioCapture(
            ctx,
            string.Create(
                CultureInfo.InvariantCulture,
                $"pwnet-audiots-sink-{Environment.ProcessId}"
            )
        );
        capture.FrameReady += (_, frame) =>
        {
            if (frame.Timing.PresentationTime.InNs() is not null)
            {
                Interlocked.Increment(ref headers);
            }

            if (frame.Timing.QueuedTime.InNs() is { } ts && ts > 0)
            {
                lock (stamps)
                {
                    if (stamps.Count < 32)
                    {
                        stamps.Add(ts);
                    }
                }
            }
            else
            {
                Interlocked.Increment(ref missing);
            }
        };

        capture.Connect(
            PipeWireTarget.Id(await output.WaitForNodeIdAsync(cts.Token)),
            cancellationToken: TestContext.CancellationToken
        );
        await capture.WaitForStreamingAsync(cts.Token);

        _ = await stamps.Reaching(8).Within(TimeSpan.FromMilliseconds(3000), cts.Token);

        long[] seen;
        lock (stamps)
        {
            seen = [.. stamps];
        }

        Assert.IsGreaterThanOrEqualTo(
            8,
            seen.Length,
            string.Create(
                CultureInfo.InvariantCulture,
                $"only {seen.Length} audio frames carried a timestamp ({missing} carried none)"
            )
        );

        // Monotonic and actually moving: a constant value would satisfy "has a timestamp" while
        // being just as useless for alignment.
        for (int i = 1; i < seen.Length; i++)
        {
            Assert.IsGreaterThan(
                seen[i - 1],
                seen[i],
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"timestamp went backwards or stalled at index {i}"
                )
            );
        }

        Assert.IsGreaterThan(
            1_000_000,
            seen[^1] - seen[0],
            "timestamps advanced by less than a millisecond across eight frames"
        );

        Assert.AreEqual(
            0,
            Volatile.Read(ref headers),
            "an audio frame arrived with a header timestamp; audioconvert copies spa_meta_header now, "
                + "and the PresentationTimestampNs docs that say audio consumers see null are wrong"
        );
    }

    /// <summary>
    /// An audio stream reports its queue depth, and an output that queues data reports a non-zero
    /// one.
    /// </summary>
    /// <remarks>
    /// The depth is only non-zero because the size is set on each buffer as it is queued. Leaving
    /// that unset makes a busy stream look permanently empty, which reads to a rate controller as a
    /// standing underrun and drives a correction in the wrong direction forever.
    /// </remarks>
    [TestMethod]
    public async Task AnAudioOutput_ReportsANonZeroQueueDepth()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-audioq",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry reg = session.Registry;

        string nodeName = string.Create(
            CultureInfo.InvariantCulture,
            $"pwnet-audioq-{Environment.ProcessId}"
        );
        int shortestAsk = int.MaxValue;

        await using var output = new PipeWireAudioOutput(ctx, nodeName, Rate, Channels, Format);
        output.FillSamples = buffer =>
        {
            // The span is already clamped to what the graph asked for, so its length is the
            // observable side of honouring pw_buffer.requested.
            shortestAsk = Math.Min(shortestAsk, buffer.Samples.Length);
            buffer.Samples.Clear();
            return buffer.Samples.Length;
        };
        output.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        await reg.WaitUntilAsync(g => g.Nodes.Any(n => n.Name == nodeName), cts.Token);

        await using var capture = new PipeWireAudioCapture(
            ctx,
            string.Create(
                CultureInfo.InvariantCulture,
                $"pwnet-audioq-sink-{Environment.ProcessId}"
            )
        );
        capture.Connect(
            PipeWireTarget.Id(await output.WaitForNodeIdAsync(cts.Token)),
            cancellationToken: TestContext.CancellationToken
        );
        await capture.WaitForStreamingAsync(cts.Token);

        // A few cycles through, so the queue has been filled and reported.
        for (int i = 0; i < 4; i++)
        {
            _ = await capture.NextFrame().Within(TimeSpan.FromSeconds(2), cts.Token);
        }

        PipeWireStreamQueue? queue = output.Queue;
        Assert.IsNotNull(queue, "a running output must report its queue");

        Assert.IsTrue(
            queue.Value.Queued > 0 || queue.Value.QueuedBuffers > 0,
            "the output queued audio but reported an empty queue, so the size was never set"
        );

        Assert.IsTrue(shortestAsk is > 0 and < int.MaxValue, "the fill callback never ran");
        Assert.IsNotNull(output.GraphClock, "a running output should see the graph clock");
    }

    /// <summary>
    /// A running output reports how long audio written now takes to reach the device: its delay to
    /// the hardware plus what is queued ahead of it.
    /// </summary>
    [TestMethod]
    public async Task AnAudioOutput_ReportsItsPlaybackLatency()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-audiolat",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        await using var output = new PipeWireAudioOutput(
            ctx,
            string.Create(CultureInfo.InvariantCulture, $"pwnet-audiolat-{Environment.ProcessId}"),
            Rate,
            Channels,
            Format
        );
        output.FillSamples = buffer =>
        {
            buffer.Samples.Clear();
            return buffer.Samples.Length;
        };
        output.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        await using var capture = new PipeWireAudioCapture(
            ctx,
            string.Create(
                CultureInfo.InvariantCulture,
                $"pwnet-audiolat-sink-{Environment.ProcessId}"
            )
        );
        capture.Connect(
            PipeWireTarget.Id(await output.WaitForNodeIdAsync(cts.Token)),
            cancellationToken: TestContext.CancellationToken
        );
        await capture.WaitForStreamingAsync(cts.Token);

        // The clock and queue fill in over the first cycles; poll for them rather than guess.
        using PeriodicTimer poll = new(TimeSpan.FromMilliseconds(20), TimeProvider.System);
        TimeSpan? latency = output.PlaybackLatency;
        while (
            (latency is null || latency == TimeSpan.Zero)
            && await poll.WaitForNextTickAsync(cts.Token)
        )
        {
            latency = output.PlaybackLatency;
        }

        Assert.IsNotNull(latency);
        Assert.IsTrue(
            latency > TimeSpan.Zero && latency < TimeSpan.FromSeconds(1),
            $"latency {latency}"
        );
        // ! Known once the stream runs.
        PipeWireStreamTime time = output.Time!.Value;
        Assert.IsTrue(time.GraphTime.InNs() > 0, "the graph time is on CLOCK_MONOTONIC");
        Assert.IsTrue(time.Rate > 0, "the graph rate is known once running");
    }
}
