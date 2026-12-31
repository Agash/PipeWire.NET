#pragma warning disable CA1308 // The names compared are lower case.
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;

namespace PipeWire.NET.Tests;

/// <summary>
/// The routing keys a node is created with, and the settings store's clock accessors.
/// </summary>
/// <remarks>
/// The key names are the whole risk here. They are strings the daemon either recognises or silently
/// ignores, and they have moved between releases - <c>node.target</c> was replaced by
/// <c>target.object</c> in 0.3.64. So these check the properties that actually reach the daemon
/// rather than only that a builder method exists.
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class RoutingAndSettingsTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(40);

    [TestMethod]
    public async Task ANodeCreatedWithATarget_CarriesTargetObjectAndNotTheDeprecatedKey()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-target",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;

        string sinkName = GraphSession.UniqueName("pwnet_target_sink");
        PipeWireNode sink = await registry.CreateVirtualSinkAsync(
            "Target sink",
            new() { Name = sinkName },
            cts.Token
        );

        PipeWireNode source = await registry.CreateVirtualSourceAsync(
            "Targeting source",
            new()
            {
                Name = GraphSession.UniqueName("pwnet_target_src"),
                Target = sink.Name,
                AutoConnect = false,
            },
            cts.Token
        );

        try
        {
            // Read back through pw-dump rather than through our own model: the question is what
            // the daemon received, and PipeWireNode carries a fixed set of properties rather than
            // the whole dictionary, so it cannot answer it.
            PwDump dump = await PwDump.CaptureAsync(cts.Token);
            PwDump.Entry? seen = dump.OfKind("Node").FirstOrDefault(e => e.Id == source.Id);

            Assert.IsNotNull(seen, "the node this test made is not in pw-dump's graph");
            Assert.AreEqual(
                sinkName,
                seen.Prop("target.object"),
                "target.object did not reach the daemon"
            );
            // Compared case-insensitively because the daemon stores this one as a JSON boolean
            // rather than a string, and the pw-dump oracle renders that through
            // JsonElement.ToString(), which spells it "False". What is under test is that the key
            // arrived and means false, not how the oracle prints it.
            Assert.AreEqual(
                "false",
                seen.Prop("node.autoconnect"),
                ignoreCase: true,
                "node.autoconnect did not reach the daemon"
            );

            // Deprecated since 0.3.64. Sending both leaves which one wins to the session manager.
            Assert.IsNull(
                seen.Prop("node.target"),
                "the deprecated node.target key was sent as well"
            );
        }
        finally
        {
            await registry.DestroyAsync(source.Id, cts.Token);
            await registry.DestroyAsync(sink.Id, cts.Token);
        }
    }

    [TestMethod]
    public async Task AVirtualSource_IsCreatedAsSomethingToCaptureFrom()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-vsource",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;

        PipeWireNode node = await registry.CreateVirtualSourceAsync(
            "A virtual microphone",
            new() { Name = GraphSession.UniqueName("pwnet_vsource") },
            cts.Token
        );

        try
        {
            PipeWireNode? seen = registry.Current.GetNode(node.Id);
            Assert.IsNotNull(seen);
            Assert.AreEqual("Audio/Source", seen.MediaClass);

            // The distinction the preset exists for: a source is read from, a sink is played into,
            // and the flow is what a caller routes on.
            Assert.AreEqual(PipeWireMediaFlow.Source, seen.Flow);
        }
        finally
        {
            await registry.DestroyAsync(node.Id, cts.Token);
        }
    }

    [TestMethod]
    public async Task TheSettingsStore_ReportsTheClockAsIntegersRatherThanJson()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-settings",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;

        PipeWireMetadataProxy? store = await registry.BindMetadataAsync("settings", cts.Token);
        if (store is null)
        {
            Assert.Inconclusive("this session has no settings store.");
        }

        await using (store)
        {
            var settings = new PipeWireClockSettings(store);
            // Unlike the default-device keys these are bare integers with no type, so a reader that
            // assumed JSON would return null for every one of them.
            Assert.IsNotNull(settings.Rate, "clock.rate did not parse as an integer");
            Assert.IsTrue(settings.Rate > 0, $"clock.rate reads {settings.Rate}");

            Assert.IsNotNull(settings.Quantum);
            Assert.IsTrue(settings.Quantum > 0);

            Assert.IsNotNull(settings.MinQuantum);
            Assert.IsNotNull(settings.MaxQuantum);
            Assert.IsTrue(
                settings.MinQuantum <= settings.MaxQuantum,
                "the quantum range is inverted"
            );

            // The store says 0 when nothing is forced.
            Assert.AreNotEqual(0, settings.ForcedRate);
            Assert.AreNotEqual(0, settings.ForcedQuantum);

            // Negative is not a value the daemon has a meaning for, and atoi would take it and
            // store it, so it is refused here rather than written.
            await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
                settings.ForceQuantumAsync(-1, cts.Token)
            );
            await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(() =>
                settings.ForceRateAsync(-1, cts.Token)
            );
        }
    }

    [TestMethod]
    public async Task PinningTheQuantumAndReleasingIt_LeavesTheGraphAsItWasFound()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-quantum",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;

        PipeWireMetadataProxy? store = await registry.BindMetadataAsync("settings", cts.Token);
        if (store is null)
        {
            Assert.Inconclusive("this session has no settings store.");
        }

        await using (store)
        {
            var settings = new PipeWireClockSettings(store);
            if (settings.ForcedQuantum is { } before)
            {
                Assert.Inconclusive(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"this session already pins its quantum at {before}."
                    )
                );
            }

            // Inside the daemon's own range, so the write is one it accepts. Affects every client on
            // the machine, so it is released again immediately.
            int min = settings.MinQuantum ?? 32;
            int max = settings.MaxQuantum ?? 8192;
            int want = Math.Clamp(1024, min, max);

            try
            {
                await settings.ForceQuantumAsync(want, cts.Token);
                Assert.AreEqual(want, settings.ForcedQuantum, "the quantum did not take");
            }
            finally
            {
                await settings.ReleaseQuantumAsync(CancellationToken.None);
            }

            Assert.IsNull(settings.ForcedQuantum, "the quantum was left pinned");
        }
    }

    [TestMethod]
    public async Task PinningTheRateAndReleasingIt_LeavesTheGraphAsItWasFound()
    {
        // Pin to the rate already running, so the graph never hears a change, then release.
        // Affects every client on the machine while pinned, so it is released again immediately.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-rate",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;

        PipeWireMetadataProxy? store = await registry.BindMetadataAsync("settings", cts.Token);
        if (store is null)
        {
            Assert.Inconclusive("this session has no settings store.");
        }

        await using (store)
        {
            var settings = new PipeWireClockSettings(store);
            if (settings.ForcedRate is not null)
            {
                Assert.Inconclusive("this session already pins its rate.");
            }

            int? rate = settings.Rate;
            if (rate is null or <= 0)
            {
                Assert.Inconclusive("this session reports no clock rate to pin.");
            }

            try
            {
                await settings.ForceRateAsync(rate.Value, cts.Token);
                Assert.AreEqual(rate, settings.ForcedRate, "the rate did not take");
            }
            finally
            {
                await settings.ReleaseRateAsync(CancellationToken.None);
            }

            Assert.IsNull(settings.ForcedRate, "the rate was left pinned");
        }
    }

    [TestMethod]
    public async Task AQuantumTheDaemonRejects_IsAcceptedAndIgnoredRatherThanRefused()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-badquantum",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;

        PipeWireMetadataProxy? store = await registry.BindMetadataAsync("settings", cts.Token);
        if (store is null)
        {
            Assert.Inconclusive("this session has no settings store.");
        }

        await using (store)
        {
            var settings = new PipeWireClockSettings(store);
            if (settings.ForcedQuantum is not null)
            {
                Assert.Inconclusive("this session already pins its quantum.");
            }

            int max = settings.MaxQuantum ?? 8192;

            // The behaviour the accessor's remarks warn about, pinned so it cannot change quietly.
            // Which way it goes depends on the session: the daemon range-checks only when
            // settings.check-quantum is on, and it is off by default. Either way the write reports
            // success, so reading it back is the only way to know what happened - which is the
            // point being pinned here.
            bool checks = string.Equals(
                store.Get("settings.check-quantum"),
                "true",
                StringComparison.OrdinalIgnoreCase
            );
            int absurd = max * 100;

            try
            {
                await settings.ForceQuantumAsync(absurd, cts.Token);

                Assert.AreEqual(
                    checks ? null : absurd,
                    settings.ForcedQuantum,
                    checks
                        ? "check-quantum is on, so an out-of-range quantum should have been dropped"
                        : "check-quantum is off, so the value should have been applied as written"
                );
            }
            finally
            {
                await settings.ReleaseQuantumAsync(CancellationToken.None);
            }

            Assert.IsNull(settings.ForcedQuantum, "the quantum was left pinned");
        }
    }
}
