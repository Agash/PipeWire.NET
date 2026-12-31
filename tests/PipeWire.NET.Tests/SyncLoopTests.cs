using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// The sync loop end to end: announce a latency, read it back, apply a rate correction, and check
/// the graph did not starve to keep up.
/// </summary>
/// <remarks>
/// <para>
/// The pieces compose as measure -> compute -> apply -> announce. Until now each end was checked in
/// isolation and the joins were not checked at all: <c>AnnounceLatency</c>, <c>SetRate</c> and
/// <c>RateMatch</c> were all reachable from tests without a single assertion on what they did.
/// </para>
/// <para>
/// Every failure in this loop is silent. An unannounced latency is drift by construction - the rest
/// of the graph compensates for a delay it cannot see, which is to say it does not. A rate
/// correction that never reaches the daemon leaves the caller believing it is correcting. Both
/// present as audio sliding away from video over minutes, with nothing in any log.
/// </para>
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class SyncLoopTests
{
    private const int Rate = 48000;
    private const int Channels = 2;
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(45);

    public TestContext TestContext { get; set; }

    /// <summary>
    /// A latency announced by a stream is the latency the daemon then reports for its node.
    /// </summary>
    /// <remarks>
    /// The call this closes the loop on is the one a queued transport must make. Anything holding a
    /// buffer - an encoder, a network send queue - adds delay nothing else in the graph can observe,
    /// and <c>SPA_PARAM_ProcessLatency</c> is how it is published. Reading it back off the bound
    /// node is the only way to know the announcement left the process.
    /// </remarks>
    [TestMethod]
    public async Task AnAnnouncedProcessLatency_IsWhatTheDaemonReportsForTheNode()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        // Deliberately odd, so a match cannot be a default the daemon already held.
        const long AnnouncedNs = 17_000_000;

        string nodeName = string.Create(
            CultureInfo.InvariantCulture,
            $"pwnet-latency-{Environment.ProcessId}"
        );

        await using var ctx = new PipeWireContext(
            "pwnet-latency",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        await using PipeWireAudioOutput output = SilentOutput(ctx, nodeName);
        output.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        await using var capture = new PipeWireAudioCapture(ctx, $"{nodeName}-sink");
        capture.Connect(
            PipeWireTarget.Id(await output.WaitForNodeIdAsync(cts.Token)),
            cancellationToken: TestContext.CancellationToken
        );
        await capture.WaitForStreamingAsync(cts.Token);

        output.AnnounceLatency(
            new PipeWireLatency(
                SpaDirection.Output,
                0,
                0,
                0,
                0,
                Ns.Time(AnnouncedNs),
                Ns.Time(AnnouncedNs)
            ),
            new PipeWireProcessLatency(Time: Ns.Time(AnnouncedNs)),
            TestContext.CancellationToken
        );

        await using var reg = new PipeWireRegistry(ctx);
        await reg.ReadyAsync(cts.Token);
        PipeWireNode node = await reg.WaitForAsync(
                g =>
                    g.Nodes.FirstOrDefault(x =>
                        string.Equals(x.Name, nodeName, StringComparison.Ordinal)
                    ),
                cts.Token
            )
            .OrFail($"node {nodeName} never appeared");

        await using PipeWireNodeProxy control = await reg.BindAsync(node, cts.Token);

        // The announcement may still be on its way: the daemon reports each change to a subscriber.
        var announced = new TaskCompletionSource<PipeWireProcessLatency>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        control.ParameterChanged += (_, param) =>
        {
            if (
                PipeWireProcessLatency.From(param) is { } latency
                && latency.Time.InNs() == AnnouncedNs
            )
            {
                announced.TrySetResult(latency);
            }
        };
        control.SubscribeParameters(SpaParamType.ProcessLatency);

        PipeWireProcessLatency? reported = await control.GetProcessLatencyAsync(cts.Token);
        if (reported?.Time.InNs() != AnnouncedNs)
        {
            reported = await announced.Task.OrDefaultWithin(TimeSpan.FromSeconds(4), cts.Token)
                ?? reported;
        }

        Assert.IsNotNull(
            reported,
            "the daemon reported no process latency for a node that announced one"
        );

        Assert.AreEqual(
            AnnouncedNs,
            reported.Time.InNs(),
            "the announced latency never reached the daemon, so the graph is compensating for a "
                + "delay it cannot see"
        );
    }

    /// <summary>
    /// A resampling stream is told its rate match, and the values are usable.
    /// </summary>
    /// <remarks>
    /// <c>SPA_IO_RateMatch</c> is the area the daemon writes a resampler's delay and rate into, and
    /// the whole <see cref="PipeWireRateMatch"/> type had no test mentioning it. A stream whose
    /// sample rate differs from the graph's gets one; asking for a rate the graph is unlikely to be
    /// running at is what makes the resampler appear.
    /// </remarks>
    [TestMethod]
    public async Task AResamplingStream_IsGivenARateMatchArea()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        // 44100 against a graph that almost always runs at 48000, so a resampler is inserted.
        const int OffRate = 44100;

        string nodeName = string.Create(
            CultureInfo.InvariantCulture,
            $"pwnet-ratematch-{Environment.ProcessId}"
        );

        await using var ctx = new PipeWireContext(
            "pwnet-ratematch",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        await using var output = new PipeWireAudioOutput(
            ctx,
            nodeName,
            OffRate,
            Channels,
            AudioSampleFormat.F32Le
        );

        // Real samples, so the resampler has something to resample and the flow can be asserted.
        uint n = 0;
        output.FillSamples = buffer =>
        {
            unsafe
            {
                Span<float> floats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(
                    buffer.Samples
                );
                for (int i = 0; i < floats.Length; i++)
                {
                    floats[i] = ++n;
                }
            }

            return buffer.Samples.Length;
        };

        output.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        var receivedSamples = new Tally();
        await using var capture = new PipeWireAudioCapture(ctx, $"{nodeName}-sink");
        capture.FrameReady += (_, f) => receivedSamples.Add(f.Samples.Length / 4);
        capture.Connect(
            PipeWireTarget.Id(await output.WaitForNodeIdAsync(cts.Token)),
            cancellationToken: TestContext.CancellationToken
        );
        await capture.WaitForStreamingAsync(cts.Token);

        // The area is set up with the link, before the first cycle delivers anything.
        _ = await receivedSamples.AtLeast(1).Within(TimeSpan.FromSeconds(5), cts.Token);
        PipeWireRateMatch? match = output.RateMatch ?? capture.RateMatch;

        // Not a skip: the sessions this runs in fix the graph at 48000 (clock.allowed-rates), so a
        // 44100 stream is always resampled and a missing area is the reader failing, not the graph.
        Assert.IsNotNull(match, "a 44100 stream in a 48000 graph was offered no rate-match area");

        Assert.IsTrue(
            match.Value.Rate is > 0.5 and < 2.0,
            string.Create(
                CultureInfo.InvariantCulture,
                $"the rate-match ratio reads {match.Value.Rate}, which is not a resampling ratio - the "
            ) + "io area is being read at the wrong offset"
        );

        Assert.IsLessThan(
            1_000_000L,
            match.Value.Size,
            $"the rate-match size reads {match.Value.Size}, which is not a quantum"
        );

        // And the resampler was actually carrying audio while it reported that.
        Assert.IsGreaterThan(
            0,
            receivedSamples.Value,
            "the rate-match area was reported on a stream through which nothing flowed"
        );
    }

    /// <summary>
    /// A correction on a playback stream changes how many frames its producer is asked for.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The apply step, shown by its effect rather than by the stream surviving, on the stream kind
    /// upstream's tunnels correct (module-pipe-tunnel, module-rtp: <c>pw_stream_set_rate</c> on their
    /// playback stream). audioconvert asks the application for <c>resample_in_len</c> of the quantum,
    /// and resample-native divides the input rate by the correction, so below 1.0 the producer is
    /// asked for more frames per cycle and above it for fewer.
    /// </para>
    /// <para>
    /// This test used to set the rate on the capture and count what the producer was asked for. A
    /// capture's correction scales only what that capture is handed; the producer's side of the graph
    /// never sees it, so the count could not move.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task ARateCorrectionOnAPlaybackStream_ScalesWhatItsProducerIsAskedFor()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        RateSweep r = await SweepAsync("pwnet-setrate-out", correctTheOutput: true, cts.Token);

        // 15% either way, so a real effect is far outside cycle-to-cycle jitter.
        Assert.IsGreaterThan(
            r.Neutral * 1.05,
            r.Below,
            $"0.85 did not ask the producer for more [{r}]"
        );
        Assert.IsLessThan(
            r.Neutral * 0.95,
            r.Above,
            $"1.15 did not ask the producer for less [{r}]"
        );
    }

    /// <summary>
    /// A correction on a capture stream changes how many frames it is handed.
    /// </summary>
    /// <remarks>
    /// The other direction of the same resampler: a capture's audioconvert produces
    /// <c>resample_out_len</c> of what the graph gives it, so below 1.0 it is handed fewer frames and
    /// above it more. What a receiver draining a jitter buffer through a capture relies on.
    /// </remarks>
    [TestMethod]
    public async Task ARateCorrectionOnACaptureStream_ScalesWhatItIsHanded()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        RateSweep r = await SweepAsync("pwnet-setrate-in", correctTheOutput: false, cts.Token);

        Assert.IsLessThan(
            r.Neutral * 0.95,
            r.Below,
            $"0.85 did not hand the capture fewer frames [{r}]"
        );
        Assert.IsGreaterThan(
            r.Neutral * 1.05,
            r.Above,
            $"1.15 did not hand the capture more frames [{r}]"
        );
    }

    /// <summary>
    /// A streaming pair runs without the graph accumulating xruns, per <c>pw-top</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The independent check on everything else here. Every other assertion is made from inside this
    /// process, about data this library handed itself. <c>pw-top</c> is the daemon's own account,
    /// and its <c>ERR</c> column counts the cycles a node missed its deadline.
    /// </para>
    /// <para>
    /// That matters because starvation does not look like failure from the consumer side: frames
    /// still arrive, still carry ordered timestamps, and still line up. A test that only reads
    /// frames cannot tell a healthy graph from one that is silently dropping cycles to stay
    /// apparently on time.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task AStreamingPair_RunsWithoutAccumulatingXruns()
    {
        PwTop.Require();

        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        string nodeName = string.Create(
            CultureInfo.InvariantCulture,
            $"pwnet-xrun-{Environment.ProcessId}"
        );

        await using var ctx = new PipeWireContext("pwnet-xrun", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(cts.Token);

        await using PipeWireAudioOutput output = SilentOutput(ctx, nodeName);
        output.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        await using var capture = new PipeWireAudioCapture(ctx, $"{nodeName}-sink");
        capture.Connect(
            PipeWireTarget.Id(await output.WaitForNodeIdAsync(cts.Token)),
            cancellationToken: TestContext.CancellationToken
        );
        await capture.WaitForStreamingAsync(cts.Token);

        uint nodeId = await output.WaitForNodeIdAsync(cts.Token);

        // Settle, then take a baseline: a node's counter is cumulative and the first cycles after a
        // connect legitimately miss while the graph re-negotiates its quantum.
        await Task.Delay(TimeSpan.FromMilliseconds(700), TimeProvider.System, cts.Token);
        long? baseline = await PwTop.ErrorsForAsync(nodeId, cts.Token);

        Assert.IsNotNull(baseline, $"pw-top did not report node {nodeId}, which is streaming");

        await Task.Delay(TimeSpan.FromMilliseconds(2000), TimeProvider.System, cts.Token);
        long? after = await PwTop.ErrorsForAsync(nodeId, cts.Token);

        Assert.IsNotNull(after, "pw-top stopped reporting the node while it was still streaming");

        Assert.AreEqual(
            baseline.Value,
            after.Value,
            string.Create(
                CultureInfo.InvariantCulture,
                $"the node accumulated {after.Value - baseline.Value} xruns over two seconds of steady "
            )
                + "streaming; frames may line up, but the graph is missing its deadline to make that happen"
        );
    }

    /// <summary>
    /// Draining plays out what was queued instead of dropping it.
    /// </summary>
    /// <remarks>
    /// The difference between stopping and ending. The producer writes a finite ramp and then stops
    /// producing; draining must deliver the tail of that ramp to the consumer. Asserting only that
    /// <c>DrainAsync</c> returns would pass if it dropped everything still queued, which is exactly
    /// the truncation it exists to prevent.
    /// </remarks>
    [TestMethod]
    public async Task DrainingAnOutput_DeliversTheTailRatherThanDroppingIt()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        string nodeName = string.Create(
            CultureInfo.InvariantCulture,
            $"pwnet-drain-{Environment.ProcessId}"
        );

        await using var ctx = new PipeWireContext("pwnet-drain", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(cts.Token);

        // A finite ramp: the producer emits values 1..N and then silence.
        const long Total = 40000;
        long produced = 0;
        var rampDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tailSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var output = new PipeWireAudioOutput(
            ctx,
            nodeName,
            Rate,
            1,
            AudioSampleFormat.F32Le
        );

        output.FillSamples = buffer =>
        {
            unsafe
            {
                Span<float> floats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(
                    buffer.Samples
                );
                for (int i = 0; i < floats.Length; i++)
                {
                    long n = Interlocked.Increment(ref produced);
                    floats[i] = n <= Total ? n : 0f;
                    if (n == Total)
                    {
                        rampDone.TrySetResult();
                    }
                }
            }

            return buffer.Samples.Length;
        };

        output.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        float highestSeen = 0;
        await using var capture = new PipeWireAudioCapture(ctx, $"{nodeName}-sink");
        capture.FrameReady += (_, f) =>
        {
            unsafe
            {
                ReadOnlySpan<float> floats = System.Runtime.InteropServices.MemoryMarshal.Cast<
                    byte,
                    float
                >(f.Samples);

                foreach (float v in floats)
                {
                    if (v > Volatile.Read(ref highestSeen))
                    {
                        Volatile.Write(ref highestSeen, v);
                    }

                    if (v >= Total - 4096)
                    {
                        tailSeen.TrySetResult();
                    }
                }
            }
        };

        capture.Connect(
            PipeWireTarget.Id(await output.WaitForNodeIdAsync(cts.Token)),
            new()
            {
                SampleRate = Rate,
                Channels = 1,
                Format = AudioSampleFormat.F32Le,
            },
            TestContext.CancellationToken
        );

        await capture.WaitForStreamingAsync(cts.Token);

        // Wait until the producer has emitted the whole ramp, then drain.
        _ = await rampDone.Task.Within(TimeSpan.FromSeconds(4), cts.Token);

        Assert.IsGreaterThanOrEqualTo(
            Total,
            Interlocked.Read(ref produced),
            "the producer never got through the ramp, so there was no tail to drain"
        );

        await output
            .DrainAsync(cts.Token)
            .WaitAsync(TimeSpan.FromSeconds(15), TimeProvider.System, cts.Token);

        // The consumer is handed what the drain flushed on its next cycles.
        _ = await tailSeen.Task.Within(TimeSpan.FromSeconds(2), cts.Token);

        float seen = Volatile.Read(ref highestSeen);

        Assert.IsGreaterThan(0, seen, "the consumer received none of the ramp at all");

        // The tail: within one quantum of the end of the ramp. A drain that dropped the queue
        // would leave the consumer short by however much was still buffered.
        Assert.IsGreaterThanOrEqualTo(
            Total - 4096,
            seen,
            string.Create(
                CultureInfo.InvariantCulture,
                $"the consumer's last sample was {seen} of {Total}; the drain dropped the tail"
            )
        );

        Assert.IsNotNull(output.Queue, "the stream stopped answering after being drained");
    }

    private static PipeWireAudioOutput SilentOutput(PipeWireContext ctx, string nodeName)
    {
        var output = new PipeWireAudioOutput(ctx, nodeName, Rate, Channels, AudioSampleFormat.F32Le)
        {
            FillSamples = buffer =>
            {
                buffer.Samples.Clear();
                return buffer.Samples.Length;
            },
        };

        return output;
    }

    /// <summary>
    /// Runs an off-rate pair, applies 1.0, 0.85 and 1.15 to one of its streams, and counts what that
    /// stream's application side handled in a fixed window at each.
    /// </summary>
    /// <remarks>
    /// Off the graph rate so a resampler is in the path: <c>pw_stream_set_rate</c> only sets
    /// <c>rate_match->rate</c> (stream.c), and without a resampler there is nothing to read it.
    /// </remarks>
    private static async Task<RateSweep> SweepAsync(
        string name,
        bool correctTheOutput,
        CancellationToken ct
    )
    {
        const int OffRate = 44100;
        string nodeName = string.Create(
            CultureInfo.InvariantCulture,
            $"{name}-{Environment.ProcessId}"
        );

        await using var ctx = new PipeWireContext(name, ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(ct);

        long framesAsked = 0,
            framesHanded = 0;

        await using var output = new PipeWireAudioOutput(
            ctx,
            nodeName,
            OffRate,
            Channels,
            AudioSampleFormat.F32Le
        );
        output.FillSamples = buffer =>
        {
            Interlocked.Add(ref framesAsked, buffer.Samples.Length / (4 * Channels));
            buffer.Samples.Clear();
            return buffer.Samples.Length;
        };
        output.Connect(options: new() { AutoConnect = false }, cancellationToken: ct);

        await using var capture = new PipeWireAudioCapture(ctx, $"{nodeName}-sink");
        capture.FrameReady += (_, f) => Interlocked.Add(ref framesHanded, f.SamplesPerChannel);
        capture.Connect(
            PipeWireTarget.Id(await output.WaitForNodeIdAsync(ct)),
            new()
            {
                SampleRate = OffRate,
                Channels = Channels,
                Format = AudioSampleFormat.F32Le,
            },
            ct
        );

        await capture.WaitForStreamingAsync(ct);
        await Task.Delay(TimeSpan.FromMilliseconds(400), TimeProvider.System, ct);

        if ((correctTheOutput ? output.RateMatch : capture.RateMatch) is null)
        {
            Assert.Fail(
                "no resampler on the corrected stream, although it runs off the graph rate"
            );
        }

        long Read() => Interlocked.Read(ref correctTheOutput ? ref framesAsked : ref framesHanded);

        async Task<long> MeasureAt(double rate)
        {
            if (correctTheOutput)
            {
                _ = output.TrySetRate(rate, ct);
            }
            else
            {
                _ = capture.TrySetRate(rate, ct);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, ct);
            long before = Read();
            await Task.Delay(TimeSpan.FromMilliseconds(900), TimeProvider.System, ct);
            return Read() - before;
        }

        long neutral = await MeasureAt(1.0);
        long below = await MeasureAt(0.85);
        long above = await MeasureAt(1.15);
        if (correctTheOutput)
        {
            _ = output.TrySetRate(1.0, ct);
        }
        else
        {
            _ = capture.TrySetRate(1.0, ct);
        }

        Assert.IsGreaterThan(0, neutral, "nothing flowed at the neutral rate");
        return new RateSweep(neutral, below, above);
    }

    /// <summary>The frames one stream handled over a window, at each of three corrections.</summary>
    private sealed record RateSweep(long Neutral, long Below, long Above)
    {
        public override string ToString() => $"0.85: {Below}, 1.0: {Neutral}, 1.15: {Above}";
    }
}
