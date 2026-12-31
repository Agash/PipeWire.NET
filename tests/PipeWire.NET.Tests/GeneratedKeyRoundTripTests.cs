using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>
/// The generated keys, the graph clock and the drive timer, against a live daemon and a tool that
/// knows nothing about this library.
/// </summary>
/// <remarks>
/// <para>
/// The key tests here close a loop the unit tests cannot. <c>GeneratedKeysTests</c> proves the two
/// generated forms agree with each other; it cannot prove either of them is the name PipeWire
/// actually uses. Writing a property under a generated constant and reading it back out of
/// <c>pw-dump</c> - a separate process, holding its own connection, that was never told what this
/// library calls anything - is what makes that a fact rather than an internal consistency check.
/// </para>
/// <para>
/// A whole-namespace rename in a header bump would sail past every unit test in this repo. It
/// would fail here.
/// </para>
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class GeneratedKeyRoundTripTests
{
    private const int Rate = 48000;
    private const int Channels = 2;
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(40);

    public TestContext TestContext { get; set; }

    /// <summary>
    /// Properties this library writes under generated keys come back out of <c>pw-dump</c> under
    /// those exact names.
    /// </summary>
    /// <remarks>
    /// The values are deliberately unique per run, so a match cannot be some other node's property
    /// that happens to carry the same key.
    /// </remarks>
    [TestMethod]
    public async Task PropertiesWrittenUnderGeneratedKeys_AreReadBackByPwDumpUnderTheSameNames()
    {
        PwTools.Require();

        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        string nodeName = string.Create(
            CultureInfo.InvariantCulture,
            $"pwnet-keyroundtrip-{Environment.ProcessId}"
        );
        string description = $"description-{Guid.NewGuid():N}";
        const string Role = "Production";

        await using var ctx = new PipeWireContext(
            "pwnet-keyroundtrip",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        await using var output = new PipeWireAudioOutput(
            ctx,
            nodeName,
            Rate,
            Channels,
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

        await using var reg = new PipeWireRegistry(ctx);
        await reg.ReadyAsync(cts.Token);

        // Retag while running, which is the path that writes the keys through to the daemon.
        int changed = output.UpdateProperties(
            new Dictionary<string, string>
            {
                [PipeWireKeys.NodeDescription] = description,
                [PipeWireKeys.MediaRole] = Role,
            }
        );

        Assert.IsGreaterThan(0, changed, "the daemon accepted no property change");

        // The daemon holds the change once the graph reports it; pw-dump then reads it from there.
        _ = await reg.WaitUntilAsync(
                g =>
                    g.Nodes.Any(n =>
                        string.Equals(n.Name, nodeName, StringComparison.Ordinal)
                        && n.Properties.GetValueOrDefault(PipeWireKeys.NodeDescription)
                            == description
                    ),
                cts.Token
            )
            .Within(TimeSpan.FromSeconds(4), cts.Token);

        PwDump dump = await PwDump.CaptureAsync(cts.Token);
        PwDump.Entry? seen = dump.OfKind("Node")
            .FirstOrDefault(e =>
                string.Equals(e.Prop(PipeWireKeys.NodeName), nodeName, StringComparison.Ordinal)
            );

        Assert.IsNotNull(seen, $"pw-dump never reported a node named {nodeName}");

        // The assertion is on the key, not the value: pw-dump prints whatever the daemon holds, so
        // reading it under this name is what proves the name is PipeWire's.
        Assert.AreEqual(
            description,
            seen.Prop(PipeWireKeys.NodeDescription),
            $"'{PipeWireKeys.NodeDescription}' is not the name the daemon stored it under"
        );

        Assert.AreEqual(
            Role,
            seen.Prop(PipeWireKeys.MediaRole),
            $"'{PipeWireKeys.MediaRole}' is not the name the daemon stored it under"
        );

        Assert.AreEqual(
            nodeName,
            seen.Prop(PipeWireKeys.NodeName),
            $"'{PipeWireKeys.NodeName}' is not the name the daemon stored it under"
        );
    }

    /// <summary>
    /// The interface type names the registry classifies on are the ones <c>pw-dump</c> reports.
    /// </summary>
    /// <remarks>
    /// These replaced a hand-written block that built each name by concatenating a base constant
    /// with a suffix. Getting one wrong does not throw: the object simply never matches, and it
    /// silently disappears from the graph this library reports.
    /// </remarks>
    [TestMethod]
    public async Task TheGeneratedInterfaceTypeNames_AreTheOnesTheDaemonReports()
    {
        PwTools.Require();

        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        // A sink of our own, so the set below does not depend on the session having hardware. A
        // headless runner has no card and therefore no ports at all, which made this fail for a
        // reason that says nothing about whether the generated names match the wire.
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-typenames",
            cts.Token
        );
        PipeWireRegistry reg = ctxSession.Registry;

        PipeWireNode sink = await reg.CreateVirtualSinkAsync(
            "pwnet type names",
            cancellationToken: cts.Token
        );

        _ = await reg.WaitUntilAsync(g => g.Ports.Any(p => p.NodeId == sink.Id), cts.Token)
            .Within(TimeSpan.FromSeconds(5), cts.Token);

        Assert.IsTrue(
            reg.Current.Ports.Any(p => p.NodeId == sink.Id),
            "the virtual sink never published a port, so there is nothing to compare against"
        );

        PwDump dump = await PwDump.CaptureAsync(cts.Token);

        // pw-dump prints the full "PipeWire:Interface:Node" in each entry's type field.
        var types = dump
            .Entries.Select(e => e.Type)
            .Where(t => t.StartsWith("PipeWire:Interface:", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);

        Assert.IsNotEmpty(types, "pw-dump reported no interface types at all");

        // Only the ones a live session is certain to contain. A daemon with no security context or
        // profiler bound would make those absent for reasons that are not this library's fault.
        foreach (
            string expected in new[]
            {
                PipeWireInterfaces.Core,
                PipeWireInterfaces.Node,
                PipeWireInterfaces.Port,
                PipeWireInterfaces.Client,
                PipeWireInterfaces.Module,
                PipeWireInterfaces.Factory,
            }
        )
        {
            Assert.Contains(
                expected,
                types,
                $"the daemon reports no object of type '{expected}'; the generated name does not "
                    + $"match the wire. Present: {string.Join(", ", types.Order(StringComparer.Ordinal))}"
            );
        }

        await reg.DestroyAsync(sink.Id, cts.Token);
    }

    /// <summary>
    /// The graph clock advances while a stream runs, and advances monotonically.
    /// </summary>
    /// <remarks>
    /// Everything else asserts the clock is <em>present</em>. A clock that is delivered once and
    /// then frozen satisfies all of that while being useless: the whole point of it is to be the
    /// time base other media is aligned against, and a constant reads as "no time has passed" to
    /// anything computing a drift from it.
    /// </remarks>
    [TestMethod]
    public async Task TheGraphClock_AdvancesMonotonicallyWhileStreaming()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-clockadvance",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        string nodeName = string.Create(
            CultureInfo.InvariantCulture,
            $"pwnet-clockadvance-{Environment.ProcessId}"
        );

        await using var output = new PipeWireAudioOutput(
            ctx,
            nodeName,
            Rate,
            Channels,
            AudioSampleFormat.F32Le
        );

        // Read once a cycle, from the cycle itself: each reading is a clock the graph has just
        // published.
        var readings = new Collected<(long TimeNs, ulong Position)>();
        output.FillSamples = buffer =>
        {
            if (output.GraphClock is { } clock && clock.Time.InNs() > 0)
            {
                lock (readings)
                {
                    if (
                        readings.Count < 6
                        && (readings.Count == 0 || clock.Time.InNs() != readings[^1].TimeNs)
                    )
                    {
                        readings.Add((clock.Time.InNs(), clock.Position));
                    }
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

        _ = await readings.Reaching(6).Within(TimeSpan.FromSeconds(2), cts.Token);

        Assert.IsGreaterThanOrEqualTo(
            6,
            readings.Count,
            $"the graph clock produced only {readings.Count} distinct readings in two seconds"
        );

        for (int i = 1; i < readings.Count; i++)
        {
            Assert.IsGreaterThan(
                readings[i - 1].TimeNs,
                readings[i].TimeNs,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"the clock went backwards at reading {i}: "
                )
                    + string.Create(
                        CultureInfo.InvariantCulture,
                        $"{readings[i - 1].TimeNs} then {readings[i].TimeNs}"
                    )
            );

            Assert.IsGreaterThanOrEqualTo(
                readings[i - 1].Position,
                readings[i].Position,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"the graph position went backwards at reading {i}"
                )
            );
        }

        // Sampled over roughly two seconds of wall clock, so the reported time has to have moved
        // by a real amount rather than by a tick or two of jitter.
        Assert.IsGreaterThan(
            100_000_000,
            readings[^1].TimeNs - readings[0].TimeNs,
            "the graph clock advanced by under 100ms while streaming for two seconds"
        );
    }

    /// <summary>
    /// A driving output can be put on a timer, and the timer actually produces cycles.
    /// </summary>
    /// <remarks>
    /// <c>DriveInterval</c> is what a producer with no hardware clock of its own uses to pace the graph -
    /// a screen capture feeding a stream has nothing else telling it when a frame is due.
    /// </remarks>
    [TestMethod]
    public async Task ADrivingOutput_ProducesCyclesOnItsTimer()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-drivetimer",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        string nodeName = string.Create(
            CultureInfo.InvariantCulture,
            $"pwnet-drivetimer-{Environment.ProcessId}"
        );
        var cycles = new Tally();

        await using var output = new PipeWireAudioOutput(
            ctx,
            nodeName,
            Rate,
            Channels,
            AudioSampleFormat.F32Le
        );

        output.FillSamples = buffer =>
        {
            cycles.Increment();
            buffer.Samples.Clear();
            return buffer.Samples.Length;
        };

        output.Connect(
            options: new() { AutoConnect = false, Driver = true },
            cancellationToken: TestContext.CancellationToken
        );

        await using var capture = new PipeWireAudioCapture(ctx, $"{nodeName}-sink");

        capture.Connect(
            PipeWireTarget.Id(await output.WaitForNodeIdAsync(cts.Token)),
            cancellationToken: TestContext.CancellationToken
        );
        await capture.WaitForStreamingAsync(cts.Token);

        // The daemon assigns the driver without an event to wait on.
        for (int i = 0; i < 100 && !output.IsDriving; i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, cts.Token);
        }

        Assert.IsTrue(output.IsDriving, "the stream asked to drive the graph and does not");

        // Nothing else runs cycles, so all that come from here on are the timer's. Set while the output may still be
        // starting, as a producer would.
        var interval = TimeSpan.FromMilliseconds(20);
        output.DriveInterval = interval;
        const int Expected = 25;
        int before = cycles;
        long start = TimeProvider.System.GetTimestamp();
        await cycles
            .AtLeast(before + Expected)
            .WaitAsync(TimeSpan.FromSeconds(20), TimeProvider.System, cts.Token)
            .OrFail("the drive timer ran no 25 cycles");

        // A machine under load runs them late, never early.
        Assert.IsGreaterThan(
            interval * (Expected - 5),
            TimeProvider.System.GetElapsedTime(start),
            "the cycles came faster than the interval"
        );

        // And the stream survived being driven, rather than erroring out partway.
        Assert.IsNotNull(output.Queue, "the stream stopped answering after being put on a timer");
    }

    /// <summary>The interval is set at the very moment the stream starts running, and the timer runs all the same.</summary>
    [TestMethod]
    public async Task DriveInterval_SetWhileTheStreamStarts_StillDrives()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using var ctx = new PipeWireContext(
            "pwnet-driverace",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);
        string name = $"pwnet-driverace-{Guid.NewGuid():N}";
        var cycles = new Tally();
        await using var output = new PipeWireAudioOutput(
            ctx,
            name,
            Rate,
            Channels,
            AudioSampleFormat.F32Le
        );
        output.FillSamples = buffer =>
        {
            cycles.Increment();
            buffer.Samples.Clear();
            return buffer.Samples.Length;
        };
        bool running = false;
        output.StateChanged += (_, change) =>
            Volatile.Write(ref running, change.Current == PipeWireStreamState.Streaming);
        output.Connect(
            options: new() { AutoConnect = false, Driver = true },
            cancellationToken: TestContext.CancellationToken
        );
        uint node = await output.WaitForNodeIdAsync(cts.Token);

        // Setting it takes the lock the loop holds while it changes the state, so the last of these spans the change.
        var setting = Task.Run(
            () =>
            {
                while (!Volatile.Read(ref running))
                {
                    cts.Token.ThrowIfCancellationRequested();
                    output.DriveInterval = TimeSpan.FromMilliseconds(20);
                }
            },
            cts.Token
        );
        await using var capture = new PipeWireAudioCapture(ctx, $"{name}-sink");
        capture.Connect(PipeWireTarget.Id(node), cancellationToken: TestContext.CancellationToken);
        await setting;

        await cycles
            .AtLeast(cycles + 5)
            .WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System, cts.Token)
            .OrFail("the timer was switched off by the state from before");
    }
}
