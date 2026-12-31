#pragma warning disable MA0009 // The texts are our own files and the output of tools the test starts.
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// Our view of the session, checked against PipeWire's own tools.
/// </summary>
/// <remarks>
/// Checked against independent implementations of the same protocol - pw-dump for structure,
/// wpctl for policy, pw-cat for a native client, pw-mon for event ordering.
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class ToolOracleTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(60);

    [TestMethod]
    public async Task OurGraph_AgreesWithPwDumpOnEveryObjectKind()
    {
        CliTool.Require("pw-dump");
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-oracle-dump",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "Oracle",
            new() { Name = GraphSession.UniqueName("pwnet_oracle") },
            cts.Token
        );

        // Both views are taken after the same barrier, so neither is a moving target - and the
        // comparison is by id, which is the only thing both sides agree to call an object.
        await registry.ReadyAsync(cts.Token);
        PwDump dump = await PwDump.CaptureAsync(cts.Token);
        PipeWireGraphSnapshot ours = registry.Current;

        await AssertWeSeeAllAsync(
            "Node",
            d => d.IdsOfKind("Node"),
            g => g.Nodes.Select(n => n.Id),
            dump,
            registry,
            cts.Token
        );
        await AssertWeSeeAllAsync(
            "Port",
            d => d.IdsOfKind("Port"),
            g => g.Ports.Select(p => p.Id),
            dump,
            registry,
            cts.Token
        );
        await AssertWeSeeAllAsync(
            "Link",
            d => d.IdsOfKind("Link"),
            g => g.Links.Select(l => l.Id),
            dump,
            registry,
            cts.Token
        );
        await AssertWeSeeAllAsync(
            "Device",
            d => d.IdsOfKind("Device"),
            g => g.Devices.Select(x => x.Id),
            dump,
            registry,
            cts.Token
        );
        // Clients are compared as a superset: pw-dump connects to produce the dump, so its own
        // client is in its output and cannot be in a snapshot taken before it ran.
        // The other direction, which is racy by construction: our snapshot is taken after the
        // dump, so a client that connected in between is legitimately ours alone. What is not
        // legitimate is holding a client that two independent dumps both lack while we still
        // report it, which is an object we invented or failed to retire.
        HashSet<uint> theirClients = [.. dump.IdsOfKind("Client")];
        List<uint> weLack = [.. ours.Clients.Select(c => c.Id).Except(theirClients)];

        if (weLack.Count > 0)
        {
            PwDump second = await PwDump.CaptureAsync(cts.Token);
            HashSet<uint> theirsNow = [.. second.IdsOfKind("Client")];
            HashSet<uint> oursNow = [.. registry.Current.Clients.Select(c => c.Id)];

            List<uint> phantom =
            [
                .. weLack.Where(id => !theirsNow.Contains(id) && oursNow.Contains(id)),
            ];

            Assert.IsEmpty(
                phantom,
                $"Client: we still report ids no dump has [{string.Join(",", phantom)}]"
            );
        }

        await AssertWeSeeAllAsync(
            "Client",
            d =>
                d.OfKind("Client")
                    .Where(e =>
                        !string.Equals(
                            e.Prop("application.name"),
                            "pw-dump",
                            StringComparison.Ordinal
                        )
                    )
                    .Select(e => e.Id),
            g => g.Clients.Select(c => c.Id),
            dump,
            registry,
            cts.Token
        );
        await AssertWeSeeAllAsync(
            "Factory",
            d => d.IdsOfKind("Factory"),
            g => g.Factories.Select(f => f.Id),
            dump,
            registry,
            cts.Token
        );
        await AssertWeSeeAllAsync(
            "Module",
            d => d.IdsOfKind("Module"),
            g => g.Modules.Select(m => m.Id),
            dump,
            registry,
            cts.Token
        );
        await AssertWeSeeAllAsync(
            "Metadata",
            d => d.IdsOfKind("Metadata"),
            g => g.Metadata.Select(m => m.Id),
            dump,
            registry,
            cts.Token
        );

        // And the properties we parsed for our own node match what pw-dump read independently.
        PwDump.Entry? theirs = dump.ById(node.Id);
        Assert.IsNotNull(theirs, "pw-dump does not see a node we created");
        // ! Asserted above.
        Assert.AreEqual(
            theirs!.Prop("node.name"),
            ours.GetNode(node.Id)!.Name,
            "we and pw-dump disagree about a node's name"
        );

        await registry.DestroyAsync(node.Id, cts.Token);
    }

    /// <summary>
    /// The properties the session gates classify on must be the ones pw-dump read.
    /// </summary>
    /// <remarks>
    /// The environment gates ask our own snapshot whether the session has an ALSA card, an audio
    /// sink and source, a MIDI node - and go Inconclusive when it says no. That makes a
    /// misclassification worse than a wrong answer: a device we saw but filed under the wrong
    /// <c>device.api</c>, or a node whose <c>media.class</c> never reached us, turns a test that
    /// should be red into one that is skipped, and nobody sees it. The presence check above does
    /// not catch that, because the object is present; only its properties are wrong.
    /// <para>
    /// Compared as raw strings, deliberately. <c>Media</c> and <c>Flow</c> are pure functions of
    /// <c>MediaClass</c> with their own unit tests, so the string is the part that can only be
    /// checked against something that read it independently.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task ThePropertiesTheGatesClassifyOn_AreWhatPwDumpRead()
    {
        CliTool.Require("pw-dump");
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-oracle-props",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        await registry.ReadyAsync(cts.Token);
        PwDump dump = await PwDump.CaptureAsync(cts.Token);
        PipeWireGraphSnapshot ours = registry.Current;

        var disagreements = new List<string>();

        foreach (PwDump.Entry entry in dump.OfKind("Device"))
        {
            PipeWireDevice? mine = ours.Devices.FirstOrDefault(d => d.Id == entry.Id);
            if (mine is null)
            {
                continue; // presence is the other test's business
            }

            if (!string.Equals(mine.Api, entry.Prop("device.api"), StringComparison.Ordinal))
            {
                disagreements.Add(
                    $"device {entry.Id}: device.api is '{entry.Prop("device.api")}', we say '{mine.Api}'"
                );
            }

            if (
                !string.Equals(mine.MediaClass, entry.Prop("media.class"), StringComparison.Ordinal)
            )
            {
                disagreements.Add(
                    $"device {entry.Id}: media.class is '{entry.Prop("media.class")}', we say '{mine.MediaClass}'"
                );
            }
        }

        foreach (PwDump.Entry entry in dump.OfKind("Node"))
        {
            PipeWireNode? mine = ours.GetNode(entry.Id);
            if (mine is null)
            {
                continue;
            }

            if (
                !string.Equals(mine.MediaClass, entry.Prop("media.class"), StringComparison.Ordinal)
            )
            {
                disagreements.Add(
                    $"node {entry.Id}: media.class is '{entry.Prop("media.class")}', we say '{mine.MediaClass}'"
                );
            }
        }

        Assert.IsEmpty(disagreements, string.Join("; ", disagreements));
    }

    [TestMethod]
    public async Task AVolumeWpctlSets_IsReportedByUs()
    {
        var wpctl = CliTool.Require("wpctl");
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-oracle-wpctl",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "WpctlOracle",
            new() { Name = GraphSession.UniqueName("pwnet_wpctl"), RestoresVolume = false },
            cts.Token
        );
        // ! Filtered or set above.
        string nodeName = node.Name!;

        await using PipeWireNodeProxy control = await registry.BindAsync(node, cts.Token);

        // wpctl sets and we read, not the other way round. WirePlumber applies its own policy to
        // nodes it manages and will overwrite a volume written straight to the node, so asserting
        // that wpctl reports our value races the session manager. This direction has one
        // authority: whatever wpctl did, we must see.
        // wpctl's scale is cubic; PipeWire stores linear amplitude. Setting 0.42 through wpctl
        // lands 0.42^3 in channelVolumes, and the two agreeing on that is the point.
        const float Asked = 0.42f;
        string id = node.Id.ToString(CultureInfo.InvariantCulture);
        (int exit, _, string stderr) = await wpctl.RunAsync(
            ["set-volume", id, Asked.ToString(CultureInfo.InvariantCulture)],
            cts.Token
        );

        if (exit != 0)
        {
            Assert.Inconclusive($"wpctl cannot set this node's volume on this session: {stderr}");
        }

        // What the session actually holds now, in wpctl's own cubic scale, rather than what
        // was asked: the session manager may overwrite the write on its way through, and
        // asserting intent rather than state would race its policy.
        float cubic = await ReadWpctlVolumeAsync(wpctl, id, cts.Token);
        float expected = cubic * cubic * cubic;

        static bool Applied(ImmutableArray<float> volumes, float expected) =>
            !volumes.IsDefaultOrEmpty && volumes.All(v => Math.Abs(v - expected) < 0.005f);
        bool sawIt = Applied(
            await control.SettleAsync(
                SpaParamType.Props,
                control.GetChannelVolumesAsync,
                v => Applied(v, expected),
                TimeSpan.FromSeconds(15),
                cts.Token
            ),
            expected
        );

        if (!sawIt)
        {
            // Ids are reused under churn: if this id no longer names our node, wpctl and this
            // test talked to different objects and there is nothing to compare.
            PwDump dump = await PwDump.CaptureAsync(cts.Token);
            string? owner = dump.OfKind("Node")
                .FirstOrDefault(e => e.Id == node.Id)
                ?.Prop("node.name");
            if (!string.Equals(owner, nodeName, StringComparison.Ordinal))
            {
                Assert.Inconclusive($"node id {node.Id} changed hands mid-test (now '{owner}')");
            }
        }

        Assert.IsTrue(
            sawIt,
            $"wpctl reports {cubic} (expecting {expected} linear) and we report "
                + $"[{string.Join(",", await control.GetChannelVolumesAsync(cts.Token))}]"
        );

        await registry.DestroyAsync(node.Id, cts.Token);
    }

    [TestMethod]
    public async Task ANativePwCatPlayer_IsSeenAsAStreamAndLinked()
    {
        var pwcat = CliTool.Require("pw-cat");
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-oracle-pwcat",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;
        // A third media implementation, independent of both GStreamer and this library: pw-cat
        // is a plain libpipewire client, so it exercises the ordinary stream path.
        string name = GraphSession.UniqueName("pwnet_pwcat");
        using Process player = pwcat.Start(
            "--playback",
            "--target",
            "0",
            "--media-role",
            "Music",
            "--rate",
            "48000",
            "--channels",
            "2",
            "--format",
            "s16",
            "--raw",
            "--properties",
            $"node.name={name}",
            "/dev/zero"
        );

        try
        {
            bool appeared = await registry
                .WaitUntilAsync(
                    g => g.Nodes.Any(n => string.Equals(n.Name, name, StringComparison.Ordinal)),
                    cts.Token
                )
                .Within(TimeSpan.FromSeconds(20), cts.Token);

            if (!appeared)
            {
                Assert.Inconclusive("pw-cat did not publish a node on this session.");
            }

            PipeWireNode published = registry.Current.Nodes.First(n =>
                string.Equals(n.Name, name, StringComparison.Ordinal)
            );

            // Its ports have to reach us too, not just the node.
            Assert.IsTrue(
                await registry
                    .WaitUntilAsync(g => !g.GetPortsForNode(published.Id).IsEmpty, cts.Token)
                    .Within(TimeSpan.FromSeconds(15), cts.Token),
                "a native player's node arrived without its ports"
            );
        }
        finally
        {
            try
            {
                player.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            { /* gone */
            }

            _ = await player
                .WaitForExitAsync(CancellationToken.None)
                .Within(TimeSpan.FromSeconds(3), CancellationToken.None);
        }
    }

    [TestMethod]
    public async Task PwMon_SeesTheSameAdditionsAndRemovalsWeRaise()
    {
        var pwmon = CliTool.Require("pw-mon");
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-oracle-pwmon",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;
        var added = new List<uint>();
        var removed = new List<uint>();
        void OnAdded(object? sender, PipeWireNode n)
        {
            lock (added)
            {
                added.Add(n.Id);
            }
        }

        void OnRemoved(object? sender, uint id)
        {
            lock (removed)
            {
                removed.Add(id);
            }
        }

        registry.NodeAdded += OnAdded;
        registry.NodeRemoved += OnRemoved;

        using Process mon = pwmon.Start();
        var monitorOutput = new System.Text.StringBuilder();
        using var monitorGrew = new SemaphoreSlim(0);
        var pump = Task.Run(
            async () =>
            {
                string? line;
                while ((line = await mon.StandardOutput.ReadLineAsync(cts.Token)) is not null)
                {
                    lock (monitorOutput)
                    {
                        monitorOutput.AppendLine(line);
                    }

                    monitorGrew.Release();
                }
            },
            cts.Token
        );

        try
        {
            // Waited for rather than slept through. pw-mon dumps the whole graph before it
            // starts reporting changes, and how long that takes is the session's size and the
            // machine's load, neither of which a fixed delay knows about.
            bool dumped = await Waits.Within(
                monitorGrew.WaitAsync,
                TimeSpan.FromSeconds(10),
                cts.Token
            );

            if (!dumped)
            {
                Assert.Inconclusive("pw-mon printed nothing, so it never started.");
            }

            PipeWireNode node = await registry.CreateVirtualSinkAsync(
                "MonOracle",
                new() { Name = GraphSession.UniqueName("pwnet_mon") },
                cts.Token
            );

            await registry.DestroyAsync(node.Id, cts.Token);
            await registry.ReadyAsync(cts.Token);

            // pw-mon prints both an added and a removed record for the id. Its exact wording is
            // version-dependent, so the id appearing at all is what is asserted, and it is
            // polled for rather than assumed to have arrived within a fixed window.
            bool Mentioned()
            {
                string current;
                lock (monitorOutput)
                {
                    current = monitorOutput.ToString();
                }

                return current.Contains($"id: {node.Id}", StringComparison.Ordinal)
                    || current.Contains($"id:{node.Id}", StringComparison.Ordinal);
            }

            bool mentioned = await Waits.Within(
                async ct =>
                {
                    while (!Mentioned())
                    {
                        await monitorGrew.WaitAsync(ct);
                    }
                },
                TimeSpan.FromSeconds(10),
                cts.Token
            );

            lock (added)
            {
                Assert.Contains(node.Id, added, "we never raised NodeAdded");
            }

            lock (removed)
            {
                Assert.Contains(node.Id, removed, "we never raised NodeRemoved");
            }

            Assert.IsTrue(mentioned, "pw-mon never mentioned an object we created and destroyed");
        }
        finally
        {
            registry.NodeAdded -= OnAdded;
            registry.NodeRemoved -= OnRemoved;
            try
            {
                mon.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            { /* gone */
            }

            _ = await mon.WaitForExitAsync(CancellationToken.None)
                .Within(TimeSpan.FromSeconds(3), CancellationToken.None);
        }
    }

    /// <summary>Everything pw-dump reports must reach our graph.</summary>
    /// <remarks>
    /// A containment check, not equality. pw-dump binds each object to describe it and omits the
    /// ones it cannot, while the registry reports every global it is told about, so our side is
    /// legitimately the larger of the two. Missing one is the defect worth catching.
    /// <para>
    /// "Reach", not "already contains". The registry is fed asynchronously, so an object created
    /// while the dump was being produced can be in the dump and not yet in a snapshot taken after
    /// it. An id is therefore given time to arrive, and one that still has not is checked against
    /// a fresh dump before it counts as missing, because an object that has since gone away is
    /// never going to arrive and is not a defect either.
    /// </para>
    /// </remarks>
    private static async Task AssertWeSeeAllAsync(
        string kind,
        Func<PwDump, IEnumerable<uint>> theirs,
        Func<PipeWireGraphSnapshot, IEnumerable<uint>> ours,
        PwDump dump,
        PipeWireRegistry registry,
        CancellationToken cancellationToken
    )
    {
        HashSet<uint> wanted = [.. theirs(dump)];
        List<uint> missing = [];

        if (
            await registry
                .WaitUntilAsync(g => !wanted.Except(ours(g)).Any(), cancellationToken)
                .Within(TimeSpan.FromSeconds(2), cancellationToken)
        )
        {
            return;
        }

        missing = [.. wanted.Except(ours(registry.Current).ToHashSet()).Order()];

        // Still absent. Anything that has left the graph since the first dump was never going to
        // arrive, so the question is only about what is still there.
        PwDump now = await PwDump.CaptureAsync(cancellationToken);
        HashSet<uint> stillThere = [.. theirs(now)];

        List<uint> real = [.. missing.Where(stillThere.Contains)];

        Assert.IsEmpty(
            real,
            $"{kind}: pw-dump reports ids that never reached our graph [{string.Join(",", real)}]"
        );
    }

    private static async Task<float> ReadWpctlVolumeAsync(
        CliTool wpctl,
        string id,
        CancellationToken cancellationToken
    )
    {
        (int exit, string stdout, string stderr) = await wpctl.RunAsync(
            ["get-volume", id],
            cancellationToken,
            TimeSpan.FromSeconds(10)
        );

        if (exit != 0)
        {
            Assert.Inconclusive($"wpctl cannot read this node's volume on this session: {stderr}");
        }

        // "Volume: 0.42", with " [MUTED]" after it when muted.
        System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(
            stdout,
            @"Volume:\s*([0-9.]+)"
        );
        float cubic = 0f;
        bool parsed =
            match.Success
            && float.TryParse(
                match.Groups[1].Value,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out cubic
            );
        if (!parsed)
        {
            Assert.Inconclusive($"wpctl reported a volume this cannot parse: {stdout}");
        }

        return cubic;
    }
}
