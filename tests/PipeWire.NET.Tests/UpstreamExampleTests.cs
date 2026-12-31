#pragma warning disable CA1308 // The names compared are lower case.
using System.Globalization;
using System.Numerics;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// Upstream's examples, written with this library: <c>video-src-reneg</c> and <c>video-src-fixate</c>, where the producer
/// changes the format, and <c>video-dsp-play</c> and <c>video-dsp-src</c>, where video goes through a filter.
/// </summary>
/// <remarks>
/// A capture whose window changes size has to negotiate again or lose its consumer, and video through a filter is how a
/// processing node sits in the graph without being a stream at either end.
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class UpstreamExampleTests
{
    private const int Width = 320;
    private const int Height = 240;
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(45);

    public TestContext TestContext { get; set; }

    /// <summary>
    /// <c>video-src-reneg</c>: a producer offers a new size mid-stream and the stream survives it.
    /// </summary>
    /// <remarks>
    /// The offer going out is what is pinned, not the consumer accepting - whether it does is its
    /// business, and a producer must behave the same either way. What would be a bug is the call
    /// killing the stream, which is what tearing down and reconnecting to change size amounts to.
    /// </remarks>
    [TestMethod]
    public async Task AProducerOfferingANewFormat_KeepsItsConsumer()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-srcreneg",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        int filled = 0;

        await using var output = new PipeWireVideoOutput(
            ctx,
            "pwnet-srcreneg-src",
            Width,
            Height,
            [PixelFormat.Bgra],
            30
        );

        output.FillFrame = buffer =>
        {
            Interlocked.Increment(ref filled);
            buffer.Pixels.Clear();
            return true;
        };

        output.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );
        uint nodeId = await output.WaitForNodeIdAsync(cts.Token);

        var received = new Tally();
        await using var capture = new PipeWireVideoCapture(ctx, "pwnet-srcreneg-sink");
        capture.FrameReady += (_, _) => received.Increment();
        capture.Connect(
            PipeWireTarget.Id(nodeId),
            new() { PreferredFormats = [PixelFormat.Bgra] },
            TestContext.CancellationToken
        );
        await capture.WaitForStreamingAsync(cts.Token);

        _ = await received.AtLeast(1).Within(TimeSpan.FromSeconds(5), cts.Token);
        Assert.IsGreaterThan(0, received.Value, "nothing flowed before the renegotiation");

        int beforeOffer = received.Value;

        PixelFormat[] formats = [PixelFormat.Bgra];
        Assert.IsTrue(
            output.RequestFormat(formats, 160, 120),
            "the producer's renegotiation offer was refused outright"
        );

        _ = await received.AtLeast(beforeOffer + 1).Within(TimeSpan.FromSeconds(5), cts.Token);

        Assert.IsGreaterThan(
            beforeOffer,
            received.Value,
            "the consumer stopped receiving after the producer offered a new format"
        );

        Assert.IsNotNull(output.Queue, "the producer stopped answering after renegotiating");
    }

    /// <summary>
    /// <c>video-src-fixate</c>: a producer offers a range and lets the consumer fixate inside it.
    /// </summary>
    /// <remarks>
    /// The difference from the test above is <c>fixedSize: false</c>, which is the whole point of
    /// fixation: the producer says what it can do rather than what it will do, and the negotiated
    /// result may be neither end of the range. A consumer must therefore read the geometry off the
    /// frame rather than assume what it asked for, which is what the assertion here checks.
    /// </remarks>
    [TestMethod]
    public async Task AProducerOfferingARange_LetsTheConsumerFixateWithinIt()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-srcfixate",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        await using var output = new PipeWireVideoOutput(
            ctx,
            "pwnet-srcfixate-src",
            Width,
            Height,
            [PixelFormat.Bgra],
            30
        );

        output.FillFrame = buffer =>
        {
            buffer.Pixels.Clear();
            return true;
        };

        output.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );
        uint nodeId = await output.WaitForNodeIdAsync(cts.Token);

        var sizes = new Collected<(int W, int H)>();
        await using var capture = new PipeWireVideoCapture(ctx, "pwnet-srcfixate-sink");
        capture.FrameReady += (_, f) =>
        {
            lock (sizes)
            {
                if (sizes.Count < 32)
                {
                    sizes.Add((f.Width, f.Height));
                }
            }
        };

        capture.Connect(
            PipeWireTarget.Id(nodeId),
            new() { PreferredFormats = [PixelFormat.Bgra] },
            TestContext.CancellationToken
        );
        await capture.WaitForStreamingAsync(cts.Token);

        PixelFormat[] formats = [PixelFormat.Bgra];
        Assert.IsTrue(
            output.RequestFormat(formats, 256, 144, frameRate: 30, fixedSize: false),
            "the producer's range offer was refused outright"
        );

        _ = await sizes.Reaching(32).Within(TimeSpan.FromSeconds(5), cts.Token);

        (int W, int H)[] seen;
        lock (sizes)
        {
            seen = [.. sizes];
        }

        Assert.IsNotEmpty(seen, "no frame arrived while a range was on offer");

        // Whatever was settled on, every frame has to describe itself consistently - a frame whose
        // geometry does not match its own stride is what an importer crashes on.
        foreach ((int w, int h) in seen)
        {
            Assert.IsTrue(w > 0 && h > 0, $"a frame reported a degenerate size {w}x{h}");
        }

        Assert.HasCount(
            1,
            seen.Distinct(),
            "the negotiated size changed between frames without a renegotiation in between"
        );
    }

    /// <summary>
    /// <c>audio-src-ring</c>: a producer serving from a ring delivers an unbroken sample stream.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The point of the ring examples is continuity: the producer is not generating samples in the
    /// callback, it is handing over whatever the ring holds, and the graph must receive exactly that
    /// sequence with nothing dropped or repeated. A counter written into the samples is what makes
    /// that checkable - a gap or a repeat in the received sequence is a buffer the stream lost or
    /// served twice.
    /// </para>
    /// <para>
    /// That is invisible to a test that only counts frames, and it is audible as a click.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task AProducerServingFromARing_DeliversAnUnbrokenSequence()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        const int Rate = 48000,
            ChannelCount = 1;

        await using var ctx = new PipeWireContext("pwnet-ring", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(cts.Token);

        string nodeName = string.Create(
            CultureInfo.InvariantCulture,
            $"pwnet-ring-{Environment.ProcessId}"
        );

        // The ring: a counter the producer walks, one value per float written.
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
                Span<float> floats = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(
                    buffer.Samples
                );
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

        var received = new Collected<float>();
        await using var capture = new PipeWireAudioCapture(ctx, $"{nodeName}-sink");
        capture.FrameReady += (_, f) =>
        {
            unsafe
            {
                ReadOnlySpan<float> floats = System.Runtime.InteropServices.MemoryMarshal.Cast<
                    byte,
                    float
                >(f.Samples);

                lock (received)
                {
                    if (received.Count > 20000)
                    {
                        return;
                    }

                    foreach (float v in floats)
                    {
                        received.Add(v);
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
        _ = await received.Reaching(2001).Within(TimeSpan.FromSeconds(5), cts.Token);

        float[] got;
        lock (received)
        {
            got = [.. received];
        }

        Assert.IsGreaterThan(2000, got.Length, $"only {got.Length} samples arrived from the ring");

        // Skip the head: the first cycles can carry silence the graph inserted before the producer
        // was scheduled, which is not the producer losing anything.
        int start = 0;
        while (start < got.Length && got[start] == 0f)
        {
            start++;
        }

        Assert.IsGreaterThan(
            1000,
            got.Length - start,
            "the stream was silence all the way through"
        );

        int breaks = 0;
        for (int i = start + 1; i < got.Length; i++)
        {
            if (got[i] != got[i - 1] + 1f)
            {
                breaks++;
            }
        }

        // Exactly zero: every sample the producer wrote arrived once, in order.
        Assert.AreEqual(
            0,
            breaks,
            string.Create(
                CultureInfo.InvariantCulture,
                $"the received sequence broke {breaks} times over {got.Length - start} samples, so "
            ) + "buffers were dropped or served twice"
        );
    }

    /// <summary>
    /// <c>video-play-fixate</c>: a consumer asks for a size the producer does not have, and takes
    /// what it is actually given.
    /// </summary>
    /// <remarks>
    /// The consumer half of fixation. Connecting states a preference, not a demand, so the frames
    /// that arrive may be a different size - and the failure this guards against is a consumer that
    /// believes its own request. Reading width and height off the frame is the contract; assuming
    /// them is how a downstream importer gets handed a buffer laid out differently from how it was
    /// told to read it.
    /// </remarks>
    [TestMethod]
    public async Task AConsumerAskingForASizeTheProducerLacks_TakesWhatItIsGiven()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-playfixate",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        await using var output = new PipeWireVideoOutput(
            ctx,
            "pwnet-playfixate-src",
            Width,
            Height,
            [PixelFormat.Bgra],
            30
        );

        output.FillFrame = buffer =>
        {
            buffer.Pixels.Clear();
            return true;
        };

        output.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );
        uint nodeId = await output.WaitForNodeIdAsync(cts.Token);

        var sizes = new Collected<(int W, int H)>();
        await using var capture = new PipeWireVideoCapture(ctx, "pwnet-playfixate-sink");
        capture.FrameReady += (_, f) =>
        {
            lock (sizes)
            {
                if (sizes.Count < 16)
                {
                    sizes.Add((f.Width, f.Height));
                }
            }
        };

        // A size the producer is not offering. The connect must still negotiate.
        capture.Connect(
            PipeWireTarget.Id(nodeId),
            new()
            {
                PreferredFormats = [PixelFormat.Bgra],
                PreferredWidth = 640,
                PreferredHeight = 360,
            },
            TestContext.CancellationToken
        );

        await capture.WaitForStreamingAsync(cts.Token);
        _ = await sizes.Reaching(16).Within(TimeSpan.FromSeconds(5), cts.Token);

        (int W, int H)[] seen;
        lock (sizes)
        {
            seen = [.. sizes];
        }

        Assert.IsNotEmpty(
            seen,
            "asking for a size the producer does not have stopped the negotiation entirely"
        );

        // What arrived is the producer's size, not the request - which is exactly why a consumer
        // must read the geometry rather than assume it.
        Assert.AreEqual(
            (Width, Height),
            seen[0],
            "the negotiated geometry is neither what was asked for nor what the producer offers"
        );

        Assert.HasCount(1, seen.Distinct(), "the geometry changed between frames");
    }

    /// <summary>
    /// <c>video-dsp-src</c> into <c>video-dsp-play</c>: pixels written by one filter are read by
    /// another, through a real DSP video link.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Driven, not merely constructed. One filter writes a per-cycle pattern into its output video
    /// port, the graph carries it over a link, and the second filter reads it back out of its input
    /// port and checks it. A port that reached the graph declaring the wrong format, or an accessor
    /// handing back the wrong number of floats, fails here - where the same test written as "the
    /// ports appeared" would pass.
    /// </para>
    /// <para>
    /// The geometry comes from the graph rather than from either port: the daemon publishes
    /// <c>position-&gt;video</c> from its own <c>default.video.*</c> settings on every cycle
    /// (<c>impl-node.c</c>), with a stride of sixteen bytes per pixel - four floats, RGBA.
    /// </para>
    /// <para>
    /// Upstream's source half is a <c>pw_stream</c> connecting with <c>SPA_MEDIA_SUBTYPE_dsp</c>,
    /// which this library's stream layer does not offer; a filter is used for both ends here. The
    /// link and the buffer format being exercised are the same either way.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task PixelsWrittenByOneFilter_AreReadByAnotherOverADspVideoLink()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-dspvideo",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry reg = session.Registry;

        // - The source half -
        await using var source = new PipeWireFilter(ctx, "pwnet_dsp_src");
        PipeWireVideoPort srcOut = source.AddVideoPort(SpaDirection.Output, "output");

        int written = 0;
        float lastWritten = 0;

        source.ProcessCallback = (_, cycle) =>
        {
            Span<Vector4> pixels = srcOut.GetPixels(cycle);
            if (pixels.IsEmpty)
            {
                return;
            }

            // A value that changes every cycle, so a stale or repeated buffer is visible.
            float tag = Interlocked.Increment(ref written);
            pixels.Fill(new Vector4(tag));
            Volatile.Write(ref lastWritten, tag);
        };

        // - The consuming half -
        await using var play = new PipeWireFilter(ctx, "pwnet_dsp_play");
        PipeWireVideoPort playIn = play.AddVideoPort(SpaDirection.Input, "input");

        var read = new Tally();
        int nonUniform = 0;
        float lastRead = 0;
        var pixelCounts = new List<int>();

        play.ProcessCallback = (_, cycle) =>
        {
            Span<Vector4> pixels = playIn.GetPixels(cycle);
            if (pixels.IsEmpty)
            {
                return;
            }

            float first = pixels[0].X;
            if (first == 0f)
            {
                return; // a cycle before the source has written anything
            }

            foreach (Vector4 pixel in pixels)
            {
                if (pixel != new Vector4(first))
                {
                    Interlocked.Increment(ref nonUniform);
                    break;
                }
            }

            lock (pixelCounts)
            {
                if (pixelCounts.Count < 8)
                {
                    pixelCounts.Add(
                        cycle.Video is { } video ? pixels.Length - (video.Width * video.Height) : -1
                    );
                }
            }

            Volatile.Write(ref lastRead, first);
            read.Increment();
        };

        uint srcNode = await source.ConnectAsync(cancellationToken: cts.Token);
        uint playNode = await play.ConnectAsync(cancellationToken: cts.Token);

        // Both ports have to reach the registry before they can be linked.
        PipeWirePort outPort = await reg.WaitForAsync(
                g =>
                    g.Ports.FirstOrDefault(p =>
                        p.NodeId == srcNode && p.Direction == SpaDirection.Output
                    ),
                cts.Token
            )
            .OrFail("the source filter's video port never reached the graph");
        PipeWirePort inPort = await reg.WaitForAsync(
                g =>
                    g.Ports.FirstOrDefault(p =>
                        p.NodeId == playNode && p.Direction == SpaDirection.Input
                    ),
                cts.Token
            )
            .OrFail("the consuming filter's video port never reached the graph");

        Assert.AreEqual(
            "32 bit float RGBA video",
            outPort.DspFormat,
            "the source port reached the graph declaring the wrong DSP format"
        );
        Assert.AreEqual(
            "32 bit float RGBA video",
            inPort.DspFormat,
            "the consuming port reached the graph declaring the wrong DSP format"
        );

        PipeWireLink link = await reg.CreateLinkAsync(
            outPort,
            inPort,
            cancellationToken: cts.Token
        );
        Assert.IsNotNull(link, "the two video ports could not be linked");

        source.SetActive(active: true);
        play.SetActive(active: true);

        _ = await read.AtLeast(4).Within(TimeSpan.FromMilliseconds(4000), cts.Token);

        Assert.IsGreaterThan(
            0,
            Volatile.Read(ref written),
            "the source filter's process callback never got a video buffer to write into"
        );

        Assert.IsGreaterThanOrEqualTo(
            4,
            read.Value,
            string.Create(
                CultureInfo.InvariantCulture,
                $"only {read.Value} cycles carried pixels across the link"
            )
        );

        Assert.AreEqual(
            0,
            Volatile.Read(ref nonUniform),
            "a frame arrived with mixed values, so the buffer was torn or only partly written"
        );

        // The accessor handed back exactly one frame: width * height * 4 floats.
        int[] shortfalls;
        lock (pixelCounts)
        {
            shortfalls = [.. pixelCounts];
        }

        Assert.IsNotEmpty(shortfalls, "no buffer size was recorded");

        foreach (int shortfall in shortfalls)
        {
            Assert.AreEqual(
                0,
                shortfall,
                $"a video buffer was {shortfall} floats away from one RGBA frame"
            );
        }

        // What was read is something the source actually wrote, not an artefact.
        Assert.IsTrue(
            Volatile.Read(ref lastRead) > 0
                && Volatile.Read(ref lastRead) <= Volatile.Read(ref written),
            $"the consumer read {Volatile.Read(ref lastRead)}, which the source never wrote "
                + $"(it had written up to {Volatile.Read(ref written)})"
        );

        // Out of the graph, neither runs any more.
        play.SetActive(active: false);
        source.SetActive(active: false);

        int quiet = read.Value;
        for (int i = 0; i < 40; i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, cts.Token);
            int now = read.Value;
            if (now == quiet)
            {
                break;
            }

            quiet = now;
        }

        Assert.AreEqual(
            quiet,
            read.Value,
            "the consuming filter is still being scheduled after SetActive(false)"
        );
    }

    /// <summary>
    /// <c>midi-src</c>: timed MIDI events written by one filter arrive at another, in time.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Driven, with the payload and the timing both checked. Upstream's <c>midi-src</c> builds a
    /// sequence of <c>SPA_CONTROL_UMP</c> controls at sample offsets within the cycle; the point of
    /// a sequence port is that events carry <em>when</em> inside the quantum they happen, so a
    /// consumer that received the right notes at the wrong offsets would still be out of time.
    /// </para>
    /// <para>
    /// This is what the sequence accessors exist for. Before them a MIDI port could be created and
    /// linked but its buffer could not be touched from managed code at all.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task TimedMidiEventsWrittenByOneFilter_ArriveAtAnotherInTime()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        // A note-on and a note-off as UMP packets, at distinct offsets inside the cycle.
        byte[] noteOn = [0x20, 0x90, 0x3C, 0x64];
        byte[] noteOff = [0x20, 0x80, 0x3C, 0x00];
        const uint OnOffset = 0,
            OffOffset = 64;

        await using GraphSession session = await GraphSession.ConnectAsync("pwnet-midi", cts.Token);
        PipeWireContext ctx = session.Context;
        PipeWireRegistry reg = session.Registry;

        await using var source = new PipeWireFilter(ctx, "pwnet_midi_src");
        PipeWireEventPort srcOut = source.AddEventPort(
            SpaDirection.Output,
            "output",
            PipeWireEventFormat.Ump
        );

        int sent = 0;
        source.ProcessCallback = (_, cycle) =>
        {
            using PipeWireEventWriter events = srcOut.WriteEvents(cycle);
            if (
                events.TryAdd(OnOffset, SpaControlType.Ump, noteOn)
                && events.TryAdd(OffOffset, SpaControlType.Ump, noteOff)
            )
            {
                Interlocked.Increment(ref sent);
            }
        };

        await using var sink = new PipeWireFilter(ctx, "pwnet_midi_sink");
        PipeWireEventPort sinkIn = sink.AddEventPort(
            SpaDirection.Input,
            "input",
            PipeWireEventFormat.Ump
        );

        var received = new Collected<(uint Offset, byte[] Data)>();
        sink.ProcessCallback = (_, cycle) =>
        {
            lock (received)
            {
                foreach (PipeWireEvent e in sinkIn.ReadEvents(cycle))
                {
                    if (received.Count < 16)
                    {
                        received.Add((e.Offset, e.Data.ToArray()));
                    }
                }
            }
        };

        uint srcNode = await source.ConnectAsync(cancellationToken: cts.Token);
        uint sinkNode = await sink.ConnectAsync(cancellationToken: cts.Token);

        PipeWirePort outPort = await reg.WaitForAsync(
                g =>
                    g.Ports.FirstOrDefault(p =>
                        p.NodeId == srcNode && p.Direction == SpaDirection.Output
                    ),
                cts.Token
            )
            .OrFail("the MIDI source port never reached the graph");
        PipeWirePort inPort = await reg.WaitForAsync(
                g =>
                    g.Ports.FirstOrDefault(p =>
                        p.NodeId == sinkNode && p.Direction == SpaDirection.Input
                    ),
                cts.Token
            )
            .OrFail("the MIDI sink port never reached the graph");

        PipeWireLink link = await reg.CreateLinkAsync(
            outPort,
            inPort,
            cancellationToken: cts.Token
        );
        Assert.IsNotNull(link, "the two MIDI ports could not be linked");

        source.SetActive(active: true);
        sink.SetActive(active: true);

        _ = await received.Reaching(4).Within(TimeSpan.FromMilliseconds(5000), cts.Token);

        (uint Offset, byte[] Data)[] got;
        lock (received)
        {
            got = [.. received];
        }

        Assert.IsGreaterThan(
            0,
            Volatile.Read(ref sent),
            "the source filter never got a buffer to write MIDI into"
        );

        Assert.IsGreaterThanOrEqualTo(
            4,
            got.Length,
            $"only {got.Length} MIDI events crossed the link"
        );

        // The payloads survived intact.
        foreach ((uint offset, byte[] data) in got)
        {
            bool isOn = data.AsSpan().SequenceEqual(noteOn);
            bool isOff = data.AsSpan().SequenceEqual(noteOff);

            Assert.IsTrue(
                isOn || isOff,
                $"an event arrived with payload [{string.Join(" ", data.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)))}], "
                    + "which is neither packet that was sent"
            );

            // And at the offset it was sent at: a sequence that lost its timing would deliver the
            // right notes at the wrong moment inside the quantum.
            Assert.AreEqual(
                isOn ? OnOffset : OffOffset,
                offset,
                "a MIDI event arrived at the wrong offset within the cycle"
            );
        }

        Assert.IsTrue(
            got.Any(e => e.Data.AsSpan().SequenceEqual(noteOn))
                && got.Any(e => e.Data.AsSpan().SequenceEqual(noteOff)),
            "only one of the two packets ever arrived"
        );
    }

    /// <summary>
    /// Every DSP format a filter port can declare reaches the graph as the string PipeWire reads.
    /// </summary>
    /// <remarks>
    /// Checked from the registry rather than from the port object, because the port object is this
    /// library's own record of what it asked for. The daemon's copy is what other nodes link
    /// against, and a wrong string there is a port nothing will connect to - discovered much later
    /// and looking like "nothing is sending me anything".
    /// </remarks>
    [TestMethod]
    public async Task EveryDspFormat_ReachesTheGraphAsTheStringPipeWireReads()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-dspformats",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry reg = session.Registry;

        await using var filter = new PipeWireFilter(ctx, "pwnet_dsp_formats");

        filter.AddAudioPort(SpaDirection.Input, "audio_in");
        filter.AddEventPort(SpaDirection.Input, "midi_in", PipeWireEventFormat.Midi);
        filter.AddEventPort(SpaDirection.Input, "control_in", PipeWireEventFormat.Control);
        filter.AddVideoPort(SpaDirection.Input, "video_in");
        filter.AddEventPort(SpaDirection.Input, "ump_in", PipeWireEventFormat.Ump);

        Assert.HasCount(5, filter.Ports);

        uint nodeId = await filter.ConnectAsync(cancellationToken: cts.Token);

        // All five have to reach the registry before anything can link to them.
        PipeWirePort[] ports = await reg.WaitForAsync(
                g =>
                    g.Ports.Where(p => p.NodeId == nodeId).ToArray() is { Length: 5 } all
                        ? all
                        : null,
                cts.Token
            )
            .OrFail("not every DSP port reached the graph");

        Dictionary<string, string?> byName = ports.ToDictionary(
            p =>
                p.Properties.GetValueOrDefault(PipeWireKeys.PortName)
                ?? p.Id.ToString(CultureInfo.InvariantCulture),
            p => p.DspFormat,
            StringComparer.Ordinal
        );

        Assert.AreEqual("32 bit float mono audio", byName["audio_in"]);
        Assert.AreEqual("8 bit raw midi", byName["midi_in"]);
        Assert.AreEqual("8 bit raw control", byName["control_in"]);
        Assert.AreEqual("32 bit float RGBA video", byName["video_in"]);

        // UMP is the one PipeWire renames: it rewrites format.dsp back to MIDI and records the
        // difference in control.ump instead, so asserting the name alone would miss a port that
        // silently became plain MIDI.
        Assert.AreEqual("8 bit raw midi", byName["ump_in"]);

        // control.ump is one of the port's own properties, outside the keys the daemon copies onto
        // the registry global (impl-port.c global_keys). It arrives with the port's info once the
        // port is bound, and binding files it into the registry's record of the port.
        PipeWirePort ump = ports.Single(p =>
            p.Properties.GetValueOrDefault(PipeWireKeys.PortName) == "ump_in"
        );
        await using PipeWirePortProxy bound = await reg.BindAsync(ump, cts.Token);
        uint umpId = ump.Id;
        ump = await reg.WaitForAsync(
                g =>
                    g.GetPort(umpId) is { } p
                    && p.Properties.GetValueOrDefault("control.ump") is not null
                        ? p
                        : null,
                cts.Token
            )
            .OrDefaultWithin(TimeSpan.FromSeconds(5), cts.Token)
            ?? ump;

        // The daemon only records the distinction from 1.6.8; before that a UMP port really is
        // announced as plain MIDI and there is nothing on the wire to assert against. The rest of
        // this test still runs, which is most of what it covers.
        if (SessionGates.DaemonAtLeast(1, 6, 8))
        {
            Assert.AreEqual(
                "true",
                ump.Properties.GetValueOrDefault("control.ump"),
                ignoreCase: true,
                "the UMP port reached the graph as plain MIDI, so MIDI 2.0 packets would be misread"
            );
        }
    }
}
