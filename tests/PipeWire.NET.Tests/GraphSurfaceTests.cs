#pragma warning disable SA1300 // The C functions keep their own names.
#pragma warning disable CA1308 // The names compared are lower case.
#pragma warning disable MA0009 // The texts are our own files and the output of tools the test starts.
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// The creation builders, the clock's drift fields, and the screen-capture metadata.
/// </summary>
/// <remarks>
/// <para>
/// The audit put <c>PipeWireNodeBuilder</c> and <c>PipeWireLinkBuilder</c> at zero
/// strongly-asserted members. They are used constantly - almost every graph test builds objects
/// with them - but the assertions were always about the resulting graph, never about the builder.
/// A <c>With...</c> that dropped its argument would pass every one of them, because the property it
/// failed to set was never the property under test.
/// </para>
/// <para>
/// <c>PipeWireGraphClock.RateNumerator</c>, <c>RateDifference</c> and <c>NextTimeNs</c> were referenced nowhere at
/// all, and they are the clock's drift fields - the numbers a consumer reads to discover that its
/// idea of time is diverging from the graph's.
/// </para>
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class GraphSurfaceTests
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(45);

    public TestContext TestContext { get; set; }

    /// <summary>
    /// Every node-creation builder call reaches the node the daemon ends up holding.
    /// </summary>
    /// <remarks>
    /// Asserted against the created node's own properties rather than against whether creation
    /// succeeded. That is the difference this test exists for: creation succeeds whether or not the
    /// builder applied anything.
    /// </remarks>
    [TestMethod]
    public async Task EveryNodeCreationBuilder_ReachesTheCreatedNode()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        string nodeName = string.Create(
            CultureInfo.InvariantCulture,
            $"pwnet-builder-{Environment.ProcessId}"
        );
        const string Description = "a described node";

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-builder",
            cts.Token
        );
        PipeWireRegistry reg = session.Registry;

        PipeWireNode created = await reg.CreateVirtualSinkAsync(
            Description,
            new() { Name = nodeName, AutoConnect = false },
            cts.Token
        );

        Assert.IsNotNull(created, "the node was never created");

        // Read from the graph rather than from the returned object, so this is the daemon's view.
        PipeWireNode node = await WaitForNodeAsync(reg, nodeName, cts.Token);

        Assert.AreEqual(nodeName, node.Name, "WithName did not reach the node");
        Assert.AreEqual("Audio/Sink", node.MediaClass, "WithMediaClass did not reach the node");

        // Bound for its info: audio.position and node.autoconnect are not global keys, so the
        // registry event never carries them and only the node's own info reports what it holds.
        await using PipeWireNodeProxy control = await reg.BindAsync(node, cts.Token);
        PipeWireProperties props = await WaitForBoundPropertiesAsync(
            reg,
            g => g.Nodes.FirstOrDefault(n => n.Id == node.Id)?.Properties,
            PipeWireKeys.AudioPosition,
            cts.Token
        );

        Assert.AreEqual(
            Description,
            props.GetValueOrDefault(PipeWireKeys.NodeDescription),
            "WithProperty did not reach the node"
        );

        Assert.AreEqual(
            "[ FL FR ]",
            props.GetValueOrDefault(PipeWireKeys.AudioPosition),
            "WithChannelPositions did not reach the node"
        );

        Assert.AreEqual(
            "false",
            props.GetValueOrDefault(PipeWireKeys.NodeAutoconnect),
            ignoreCase: true,
            "WithAutoConnect did not reach the node"
        );
    }

    /// <summary>
    /// The link-creation builders reach the created link.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>Passive()</c> is the one with teeth: a passive link does not keep its nodes running, so a
    /// builder that dropped it produces a graph that never suspends and quietly holds hardware open.
    /// </para>
    /// <para>
    /// Whether it lands is the daemon's policy, not the builder's: <c>module-link-factory</c> removes
    /// <c>link.passive</c> from a request unless it was loaded with <c>allow.link.passive = true</c>
    /// (module-link-factory.c, "if (!d->allow_passive) pw_properties_set(properties,
    /// PW_KEY_LINK_PASSIVE, NULL)"), and the default is false. So the factory's own arguments are read
    /// and the expectation follows them: carried through when allowed, absent when not.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task TheLinkCreationBuilders_ReachTheCreatedLink()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        string name = string.Create(
            CultureInfo.InvariantCulture,
            $"pwnet-linkbuilder-{Environment.ProcessId}"
        );

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-linkbuilder",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry reg = session.Registry;

        // A producer and a sink of our own, so the link is between things this test controls.
        await using var output = new PipeWireAudioOutput(
            ctx,
            $"{name}-src",
            48000,
            2,
            AudioSampleFormat.F32Le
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
        await WaitForNodeAsync(reg, $"{name}-src", cts.Token);

        PipeWireNode sink = await reg.CreateVirtualSinkAsync(
            $"{name}-sink",
            new() { Name = $"{name}-sink" },
            cts.Token
        );

        PipeWireNode sinkNode = await WaitForNodeAsync(reg, $"{name}-sink", cts.Token);
        PipeWireNode srcNode = await WaitForNodeAsync(reg, $"{name}-src", cts.Token);

        PipeWirePort? outPort = await reg.WaitForAsync(
                g =>
                    g.Ports.FirstOrDefault(p =>
                        p.NodeId == srcNode.Id && p.Direction == SpaDirection.Output
                    ),
                cts.Token
            )
            .OrDefaultWithin(TimeSpan.FromSeconds(5), cts.Token);
        PipeWirePort? inPort = await reg.WaitForAsync(
                g =>
                    g.Ports.FirstOrDefault(p =>
                        p.NodeId == sinkNode.Id && p.Direction == SpaDirection.Input
                    ),
                cts.Token
            )
            .OrDefaultWithin(TimeSpan.FromSeconds(5), cts.Token);

        if (outPort is null || inPort is null)
        {
            Assert.Inconclusive("the two nodes never both exposed a port to link.");
        }

        PipeWireLink link = await reg.CreateLinkAsync(
            outPort,
            inPort,
            new()
            {
                IsPassive = true,
                Properties = new Dictionary<string, string> { ["pwnet.test.marker"] = name },
            },
            cts.Token
        );

        Assert.IsNotNull(link, "the link was never created");

        // Neither the marker nor link.passive is a global key - a link's registry event carries only
        // its endpoints and origin - so the link is found by id and bound for its full properties.
        await using PipeWireLinkProxy control = await reg.BindAsync(link, cts.Token);
        PipeWireProperties made = await WaitForBoundPropertiesAsync(
            reg,
            g => g.Links.FirstOrDefault(l => l.Id == link.Id)?.Properties,
            "pwnet.test.marker",
            cts.Token
        );

        Assert.AreEqual(
            name,
            made.GetValueOrDefault("pwnet.test.marker"),
            "WithProperty did not reach the created link"
        );

        PipeWireModule? factoryModule = reg.Current.Modules.FirstOrDefault(m =>
            m.Name == "libpipewire-module-link-factory"
        );
        Assert.IsNotNull(
            factoryModule,
            "no link-factory module, so the link could not have been created"
        );

        PipeWireModule details = await reg.ReadDetailsAsync(factoryModule, cts.Token);
        string args = details.Arguments ?? string.Empty;
        bool passiveAllowed = System.Text.RegularExpressions.Regex.IsMatch(
            args,
            @"allow\.link\.passive\s*[=:]\s*true",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase
        );

        string? passive = made.GetValueOrDefault(PipeWireKeys.LinkPassive)?.ToLowerInvariant();
        if (passiveAllowed)
        {
            Assert.AreEqual(
                "true",
                passive,
                "the link factory allows link.passive, but Passive() did not reach the created link"
            );
        }
        else
        {
            Assert.IsNull(
                passive,
                $"the link factory does not allow link.passive (args '{args}'), so the daemon should have removed it; it reads '{passive}'"
            );
        }
    }

    /// <summary>
    /// The graph clock's rate fields describe a real clock, and its drift stays bounded.
    /// </summary>
    /// <remarks>
    /// <c>RateNumerator</c>/<c>RateDenominator</c> are the graph's tick period as a fraction, and <c>RateDifference</c>
    /// is how far the driver's clock has drifted from the monotonic one. None had a test. A
    /// <c>RateDifference</c> read from the wrong offset would look like a wildly drifting clock and drive
    /// any resampler built on it straight into a correction it can never satisfy.
    /// </remarks>
    [TestMethod]
    public async Task TheGraphClock_DescribesARealRateAndABoundedDrift()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        string nodeName = string.Create(
            CultureInfo.InvariantCulture,
            $"pwnet-clockrate-{Environment.ProcessId}"
        );

        await using var ctx = new PipeWireContext(
            "pwnet-clockrate",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        await using var output = new PipeWireAudioOutput(
            ctx,
            nodeName,
            48000,
            2,
            AudioSampleFormat.F32Le
        );

        // A clock a running driver has published, not the first one readable. While a driver is
        // still coming up the daemon writes only clock.nsec (context.c, "if (n->info.state <
        // PW_NODE_STATE_RUNNING) ... clock.nsec = get_time_ns(...)") and leaves next_nsec from the
        // driver's previous run, so a snapshot taken then has next_nsec behind nsec by however long
        // the driver was suspended - upstream's behaviour, not a wrong read. A position that has
        // advanced between two cycles is a driver that is running and writing the whole clock.
        ulong? firstPosition = null;
        var running = new TaskCompletionSource<PipeWireGraphClock>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        output.FillSamples = buffer =>
        {
            if (output.GraphClock is { RateDenominator: > 0 } read)
            {
                firstPosition ??= read.Position;
                if (read.Position > firstPosition)
                {
                    running.TrySetResult(read);
                }
            }

            buffer.Samples.Clear();
            return buffer.Samples.Length;
        };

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

        PipeWireGraphClock? clock = await running.Task.Within(TimeSpan.FromSeconds(5), cts.Token)
            ? await running.Task
            : null;

        Assert.IsNotNull(
            clock,
            "the stream never saw a running driver's clock: the position never advanced"
        );

        PipeWireGraphClock c = clock.Value;

        Assert.AreNotEqual(
            0u,
            c.RateDenominator,
            "the clock's rate denominator is zero, so the period is undefined"
        );
        Assert.AreNotEqual(
            0u,
            c.RateNumerator,
            "the clock's rate numerator is zero, so the period is undefined"
        );

        // A graph tick is a fraction of a second, not seconds and not nanoseconds-as-an-integer.
        double period = (double)c.RateNumerator / c.RateDenominator;
        Assert.IsTrue(
            period is > 0 and < 1,
            $"the clock period reads {period}s, which is not a graph tick"
        );

        // RateDifference is a ratio around 1. Zero means it was never written; far from 1 means it was
        // read from the wrong place.
        Assert.IsTrue(
            c.RateDifference is > 0.5 and < 2.0,
            $"the clock's rate difference reads {c.RateDifference}, which is not a drift ratio"
        );

        // NextTimeNs is when the next cycle is due, so it is ahead of the current cycle's time.
        Assert.IsGreaterThanOrEqualTo(
            c.Time,
            c.NextTime,
            $"the next cycle ({c.NextTime}) is scheduled before the current one ({c.Time})"
        );
    }

    /// <summary>
    /// The screen-capture metadata is coherent on frames that are carrying real pixels.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The producer here writes a per-cycle pattern and the consumer verifies it, so the metadata is
    /// being read off frames known to be fully written rather than off whatever turned up - a frame
    /// that failed to arrive would otherwise make every metadata assertion vacuously true.
    /// </para>
    /// <para>
    /// A test source attaches no cursor, so the negative is what can be pinned here: a consumer that
    /// trusted a cursor a producer never sent would composite garbage over every frame. Producing
    /// cursor metadata needs a compositor portal, which a headless box does not have.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task TheCaptureMetadata_IsCoherentOnFramesCarryingRealPixels()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        const int FrameWidth = 64,
            FrameHeight = 32;

        await using var ctx = new PipeWireContext(
            "pwnet-cursor",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        int produced = 0;

        await using var output = new PipeWireVideoOutput(
            ctx,
            "pwnet-cursor-src",
            FrameWidth,
            FrameHeight,
            [PixelFormat.Bgra],
            30
        );

        output.FillFrame = buffer =>
        {
            byte tag = (byte)(Interlocked.Increment(ref produced) & 0xFF);
            for (int y = 0; y < buffer.Height; y++)
            {
                buffer.Pixels.Slice(y * buffer.Stride, buffer.Width * 4).Fill(tag);
            }

            return true;
        };

        output.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );

        uint? nodeId = await output.WaitForNodeIdAsync(cts.Token);

        var verified = new Tally();
        var failures = new List<string>();

        await using var capture = new PipeWireVideoCapture(ctx, "pwnet-cursor-sink");
        capture.FrameReady += (_, f) =>
        {
            if (f.Pixels.IsEmpty)
            {
                return;
            }

            // Only inspect metadata on a frame whose pixels are confirmed intact.
            byte tag = f.Pixels[0];
            for (int y = 0; y < f.Height; y++)
            {
                foreach (byte b in f.Pixels.Slice(y * f.Stride, f.Width * 4))
                {
                    if (b != tag)
                    {
                        return;
                    }
                }
            }

            if (f.TryGetCursor(out VideoCursor _))
            {
                failures.Add("a frame has a pointer that its producer did not send");
            }

            foreach (VideoRegion r in f.Damage)
            {
                if (r.Width == 0 || r.Height == 0)
                {
                    failures.Add("a damage region is degenerate");
                }

                if (r.X + r.Width > f.Width || r.Y + r.Height > f.Height)
                {
                    failures.Add("a damage region falls outside the frame");
                }
            }

            verified.Increment();
        };

        capture.Connect(
            PipeWireTarget.Id(nodeId.Value),
            new() { PreferredFormats = [PixelFormat.Bgra] },
            TestContext.CancellationToken
        );
        await capture.WaitForStreamingAsync(cts.Token);
        _ = await verified.AtLeast(6).Within(TimeSpan.FromSeconds(5), cts.Token);

        Assert.IsGreaterThan(
            5,
            verified.Value,
            string.Create(
                CultureInfo.InvariantCulture,
                $"only {verified.Value} intact frames arrived to inspect"
            )
        );

        Assert.IsEmpty(failures, string.Join("; ", failures.Distinct()));
    }

    /// <summary>
    /// Maps the frame's fd as upstream's pw_map_range_init would and compares it to the frame.
    /// </summary>
    /// <returns>Null when the mapped bytes are the frame's, otherwise what went wrong.</returns>
    internal static string? CompareMappedPixels(scoped in VideoFrame f)
    {
        const int ProtRead = 1,
            MapShared = 1;
        long pageSize = Environment.SystemPageSize;

        long pageStart = f.Planes[0].Offset - (f.Planes[0].Offset % pageSize);
        long within = f.Planes[0].Offset - pageStart;
        int length = f.Pixels.Length;
        nuint span = (nuint)(within + length);

        unsafe
        {
            void* p = mmap(addr: null, span, ProtRead, MapShared, f.Planes[0].Fd, pageStart);
            if (p == (void*)-1)
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"mmap at the rounded offset {pageStart} failed (errno {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()})"
                );
            }

            try
            {
                var mapped = new ReadOnlySpan<byte>((byte*)p + within, length);
                return mapped.SequenceEqual(f.Pixels)
                    ? null
                    : string.Create(
                        CultureInfo.InvariantCulture,
                        $"mapping fd {f.Planes[0].Fd} at offset {f.Planes[0].Offset} did not yield the frame's pixels"
                    );
            }
            finally
            {
                _ = munmap(p, span);
            }
        }
    }

    private static async Task<PipeWireNode> WaitForNodeAsync(
        PipeWireRegistry reg,
        string name,
        CancellationToken ct
    ) =>
        await reg.WaitForAsync(
                g =>
                    g.Nodes.FirstOrDefault(x =>
                        string.Equals(x.Name, name, StringComparison.Ordinal)
                    ),
                ct
            )
            .OrFail($"node {name} never appeared");

    /// <summary>
    /// The object's properties once binding it has merged its full info into the snapshot.
    /// </summary>
    /// <remarks>
    /// The registry event carries only the keys upstream whitelists as global - seventeen for a node
    /// (<c>impl-node.c</c> <c>global_keys</c>), eight for a link (<c>impl-link.c</c>) - so a key like
    /// <c>audio.position</c> or a caller's own marker is absent until the object is bound and its info
    /// arrives. Waiting on the key that proves the info landed keeps that race out of the assertions.
    /// </remarks>
    private static Task<PipeWireProperties> WaitForBoundPropertiesAsync(
        PipeWireRegistry reg,
        Func<PipeWireGraphSnapshot, PipeWireProperties?> read,
        string key,
        CancellationToken ct
    ) =>
        reg.WaitForAsync(
                g =>
                    read(g) is { } props && props.GetValueOrDefault(key) is not null ? props : null,
                ct
            )
            .OrFail($"binding never delivered '{key}'");

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern unsafe void* mmap(
        void* addr,
        nuint length,
        int prot,
        int flags,
        int fd,
        long offset
    );

    [System.Runtime.InteropServices.DllImport("libc")]
    private static extern unsafe int munmap(void* addr, nuint length);
}
