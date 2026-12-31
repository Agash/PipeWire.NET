#pragma warning disable CA2219 // A machine left on another profile or volume must fail the test, whatever else went wrong.
#pragma warning disable MSTEST0058 // What the machine lacks shows only as this exception.
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// The write paths that change something real: device routes and profiles, metadata entries, and a
/// node's latency offset.
/// </summary>
/// <remarks>
/// These put the session back as they found it. A test that leaves a card on a different profile or
/// the default sink pointing somewhere else is a test that breaks the machine it runs on.
/// </remarks>
[TestClass]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class DeviceAndMetadataWriteTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(25);

    [TestMethod]
    public async Task APropertyANodeDoesNotSupport_IsReportedAbsentRatherThanGuessedAt()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-latency",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;
        // A unique name: a session manager restores properties by node.name, so reusing one
        // would read back whatever a previous run left rather than what this one wrote.
        string name = string.Create(
            CultureInfo.InvariantCulture,
            $"pwnet_latency_{Environment.ProcessId}_{Random.Shared.Next():x}"
        );
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "Latency",
            new() { Name = name },
            cts.Token
        );

        await using PipeWireNodeProxy control = await registry.BindAsync(node, cts.Token);

        // A null-audio-sink has no latency offset: it is absent from PropInfo, and pw-cli cannot
        // set it either. Writing one is accepted and silently dropped, which is what makes this
        // worth pinning - the API must report the absence rather than invent a value.
        System.Collections.Immutable.ImmutableArray<SpaObject> info =
            await control.EnumeratePropertyInfoAsync(cts.Token);

        bool advertised = info.Select(o => o[SpaPropInfo.Id])
            .OfType<SpaId>()
            .Any(id => id.Value.As<SpaProp>() == SpaProp.LatencyOffsetNanoseconds);

        Assert.IsFalse(advertised, "this node kind does not advertise a latency offset");
        Assert.IsNull(await control.GetLatencyOffsetAsync(cts.Token));

        // Writing it is not an error - the daemon accepts and ignores it - and it stays absent.
        await control.SetLatencyOffsetAsync(TimeSpan.FromMilliseconds(2), cts.Token);
        Assert.IsNull(
            await control.GetLatencyOffsetAsync(cts.Token),
            "an unsupported property must not appear to have been set"
        );

        await registry.DestroyAsync(node.Id, cts.Token);
    }

    [TestMethod]
    public async Task ReapplyingTheActiveRoute_IsAcceptedAndChangesNothing()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-setroute",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;
        PipeWireDeviceProxy? found = await BindCardWithRoutesAsync(registry, cts.Token);
        if (found is null)
        {
            Assert.Inconclusive("no ALSA card on this session reports an active route.");
        }

        await using PipeWireDeviceProxy control = found;
        ImmutableArray<PipeWireRoute> active = await control.GetActiveRoutesAsync(cts.Token);

        PipeWireRoute route = active[0];
        Assert.IsNotNull(route.Device, "a route in use must say which device it serves");

        // Selecting the route that is already selected: it exercises the write without changing
        // what the machine is doing, so it is safe to run against a real card.
        //
        // ENOENT here is the card going away underneath the test, not a refusal: a session
        // manager that cannot open a busy ALSA device destroys and recreates the device object,
        // and a binding made before that is talking to a resource the daemon no longer has.
        // Whether the card stays put is the session's business; what is under test is that
        // re-selecting an active route is accepted.
        ImmutableArray<PipeWireRoute> after;
        try
        {
            await control.SetRouteAsync(route, cancellationToken: cts.Token);
            after = await control.GetActiveRoutesAsync(cts.Token);
        }
        catch (PipeWireException e) when (e.IsObjectGone)
        {
            Assert.Inconclusive($"the card was destroyed while the test held it: {e.Message}");
            return;
        }

        Assert.IsFalse(after.IsEmpty, "the card lost its active route");
        Assert.AreEqual(
            route.Index,
            after[0].Index,
            "re-selecting the active route must leave it selected"
        );
    }

    [TestMethod]
    public async Task ADevicesRoutes_CarryTheirOwnVolumeAndSurviveBeingReadBack()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-routes",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;
        // Lowest id, not "whichever came first". Enumeration order is not stable across
        // processes, so an unordered pick makes two runs exercise different cards, and a
        // machine with more than one ALSA card then passes or fails on which it landed on.
        PipeWireDevice? card = registry
            .Current.Devices.Where(d => string.Equals(d.Api, "alsa", StringComparison.Ordinal))
            .OrderBy(d => d.Id)
            .FirstOrDefault();

        if (card is null)
        {
            Assert.Inconclusive("this session has no ALSA card.");
        }

        await using PipeWireDeviceProxy control = await registry.BindAsync(card, cts.Token);

        ImmutableArray<PipeWireRoute> routes = await control.EnumerateRoutesAsync(cts.Token);
        if (routes.IsEmpty)
        {
            Assert.Inconclusive("this card exposes no routes in its current profile.");
        }

        // Both are what a mixer shows.
        foreach (PipeWireRoute route in routes)
        {
            Assert.IsNotNull(route.Name, "a route must have a name");
            Assert.IsFalse(route.Devices.IsEmpty, "a route must say which devices it can serve");
        }

        // Read-only here: changing a card's routing would outlast the test.
        foreach (PipeWireRoute route in await control.GetActiveRoutesAsync(cts.Token))
        {
            Assert.IsNotNull(route.Device, "a route in use must say which device it serves");
            Assert.Contains(route.Index, routes.Select(offered => offered.Index));
        }
    }

    [TestMethod]
    public async Task ADevicesProfiles_AreEnumerableAndTheCurrentOneIsAmongThem()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-profiles",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;
        // Lowest id, not "whichever came first". Enumeration order is not stable across
        // processes, so an unordered pick makes two runs exercise different cards, and a
        // machine with more than one ALSA card then passes or fails on which it landed on.
        PipeWireDevice? card = registry
            .Current.Devices.Where(d => string.Equals(d.Api, "alsa", StringComparison.Ordinal))
            .OrderBy(d => d.Id)
            .FirstOrDefault();

        if (card is null)
        {
            Assert.Inconclusive("this session has no ALSA card.");
        }

        await using PipeWireDeviceProxy control = await registry.BindAsync(card, cts.Token);

        ImmutableArray<PipeWireProfile> profiles = await control.EnumerateProfilesAsync(cts.Token);
        Assert.IsNotEmpty(profiles);

        PipeWireProfile? current = await control.GetProfileAsync(cts.Token);
        Assert.IsNotNull(current);

        // The current profile has to be one the card offers, or the index a UI shows as selected
        // would match nothing in the list it shows.
        Assert.Contains(
            current.Index,
            profiles.Select(offered => offered.Index),
            "the active profile must be one of the enumerated ones"
        );
    }

    [TestMethod]
    public async Task AMetadataEntry_CanBeWrittenReadBackAndRemoved()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-metawrite",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;
        PipeWireMetadataProxy? store = await registry.BindMetadataAsync("default", cts.Token);
        if (store is null)
        {
            Assert.Inconclusive("no session manager, so no default store.");
        }

        await using (store)
        {
            // A key of our own, so nothing the session relies on is touched.
            string key = string.Create(
                CultureInfo.InvariantCulture,
                $"pwnet.test.{Environment.ProcessId}"
            );
            var changes = new List<PipeWireMetadataEntry>();
            var removalSeen = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            store.EntryChanged += (_, entry) =>
            {
                if (entry.Key != key)
                {
                    return;
                }

                lock (changes)
                {
                    changes.Add(entry);
                }

                if (entry.Value is null)
                {
                    removalSeen.TrySetResult();
                }
            };

            try
            {
                await store.SetAsync(
                    key,
                    "hello",
                    subject: PipeWireMetadataProxy.SubjectCore,
                    cancellationToken: cts.Token
                );
            }
            catch (PipeWireException e)
            {
                Assert.Inconclusive(
                    $"this client may not write metadata on this daemon: {e.Message}"
                );
            }

            Assert.AreEqual("hello", store.Get(key));

            // Removal is a set with a null value, and arrives as an entry whose Value is null -
            // the one shape of the event a consumer has to special-case.
            await store.SetAsync(key, value: null, cancellationToken: cts.Token);
            Assert.IsNull(store.Get(key), "the entry must be gone after a null write");

            // Reports arrive asynchronously - a write does not wait for its own - and how many
            // the daemon emits for a set followed quickly by a removal is its business. What has
            // to hold is that the removal is reported, and that it is reported as a null value:
            // that is the one shape of the event a consumer must special-case.
            await removalSeen.Task.WaitAsync(
                TimeSpan.FromSeconds(5),
                TimeProvider.System,
                cts.Token
            );

            lock (changes)
            {
                Assert.IsNotEmpty(changes, "the change must be reported at all");
                Assert.IsNull(changes[^1].Value, "a removal is reported as a null value");
                Assert.IsTrue(
                    changes.Exists(c => c.Value == "hello"),
                    "the value that was written must have been reported too"
                );
            }
        }
    }

    [TestMethod]
    public async Task TheDefaultSinkCanBeSetToWhatItAlreadyIs_WithoutDisturbingTheSession()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-defsink",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;
        PipeWireMetadataProxy? store = await registry.BindMetadataAsync("default", cts.Token);
        if (store is null)
        {
            Assert.Inconclusive("no session manager, so no default store.");
        }

        await using (store)
        {
            // Waited for, not read once. The "default" store is served by the session manager,
            // so its entries travel wireplumber -> daemon -> here and are not ordered against
            // our own core sync: ReadyAsync proves the bind was processed, not that the contents
            // have arrived. Reading once turns that race into a skip.
            _ = await store
                .UntilEntry("default.audio.sink", v => v is not null)
                .Within(TimeSpan.FromSeconds(5), cts.Token);
            string? currentName = new PipeWireDefaultDevices(store).AudioSink;

            if (currentName is null)
            {
                Assert.Inconclusive("this session has no default sink set.");
            }

            // Writing back the value it already holds exercises the whole JSON-building path
            // without changing where anyone's audio goes.
            try
            {
                await new PipeWireDefaultDevices(store).SetAudioSinkAsync(currentName, cts.Token);
            }
            catch (PipeWireException e)
            {
                Assert.Inconclusive(
                    $"this client may not write metadata on this daemon: {e.Message}"
                );
            }

            await store.ReadyAsync(cts.Token);
            Assert.AreEqual(
                currentName,
                new PipeWireDefaultDevices(store).AudioSink,
                "the default sink must still name the same node"
            );
        }
    }

    [TestMethod]
    public async Task ANodeNameWithCharactersThatWouldBreakJson_IsEscapedRatherThanCorrupting()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-jsonesc",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;
        PipeWireMetadataProxy? store = await registry.BindMetadataAsync("default", cts.Token);
        if (store is null)
        {
            Assert.Inconclusive("no session manager, so no default store.");
        }

        await using (store)
        {
            // Not a real sink, so nothing is routed to it - but the value has to come back as
            // valid JSON naming exactly this string, quotes and backslashes intact.
            const string Awkward = @"a""b\c";
            string key = string.Create(
                CultureInfo.InvariantCulture,
                $"pwnet.test.escape.{Environment.ProcessId}"
            );

            try
            {
                await store.SetAsync(
                    key,
                    $$"""{ "name": "{{Awkward.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}}" }""",
                    "Spa:String:JSON",
                    PipeWireMetadataProxy.SubjectCore,
                    cts.Token
                );
            }
            catch (PipeWireException e)
            {
                Assert.Inconclusive(
                    $"this client may not write metadata on this daemon: {e.Message}"
                );
            }

            string? raw = store.Get(key);
            Assert.IsNotNull(raw);

            var entry = new PipeWireMetadataEntry(
                PipeWireMetadataProxy.SubjectCore,
                key,
                Type: null,
                raw
            );
            Assert.AreEqual(
                Awkward,
                entry.NameValue,
                "the escaping did not survive the round trip"
            );

            await store.SetAsync(key, value: null, cancellationToken: cts.Token);
        }
    }

    [TestMethod]
    public void AMetadataValueThatIsNotJson_ReadsAsNullRatherThanThrowing()
    {
        // The daemon writes what it likes into a metadata value; an accessor that parsed it as JSON
        // and threw would take down whatever was enumerating the store.
        foreach (
            string? value in (string?[])
                [null, "", "not json", "{", "[]", "{\"other\":1}", "\"bare\""]
        )
        {
            var entry = new PipeWireMetadataEntry(0, "k", Type: null, value);
            Assert.IsNull(entry.NameValue, $"'{value}' must not yield a name");
        }

        Assert.AreEqual(
            "x",
            new PipeWireMetadataEntry(0, "k", Type: null, """{ "name": "x" }""").NameValue
        );
    }

    [TestMethod]
    public async Task SwitchingACardProfileAndPuttingItBack_ReplacesItsNodesBothTimes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60), TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-profileswitch",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;
        // Lowest id, not "whichever came first". Enumeration order is not stable across
        // processes, so an unordered pick makes two runs exercise different cards, and a
        // machine with more than one ALSA card then passes or fails on which it landed on.
        PipeWireDevice? card = registry
            .Current.Devices.Where(d => string.Equals(d.Api, "alsa", StringComparison.Ordinal))
            .OrderBy(d => d.Id)
            .FirstOrDefault();
        if (card is null)
        {
            Assert.Inconclusive("this session has no ALSA card.");
        }

        // ! Asserted above.
        await using PipeWireDeviceProxy control = await registry.BindAsync(card!, cts.Token);

        PipeWireProfile? original = await control.GetProfileAsync(cts.Token);
        if (original is null)
        {
            Assert.Inconclusive("this card does not report a current profile.");
            return;
        }

        ImmutableArray<PipeWireProfile> profiles = await control.EnumerateProfilesAsync(cts.Token);

        // Only profiles the card says are available: switching to an unavailable one is refused,
        // and picking one at random would make this test fail for the wrong reason.
        PipeWireProfile[] candidates =
        [
            .. profiles.Where(p =>
                p.Availability is not SpaParamAvailability.No && p.Index != original.Index
            ),
        ];

        if (candidates.Length == 0)
        {
            Assert.Inconclusive("this card offers no other available profile to switch to.");
        }

        // Whether the card survived, so the restore below knows if there is anything to
        // restore to. Like the route test, this treats a withdrawn card as the session's
        // instability rather than a halfway-applied write.
        bool cardGone = false;

        // The nodes this card provides right now. A profile change replaces this whole set, so
        // it is both what must disappear on the way out and what must come back on the way in.
        // Serials, not ids. A profile switch frees the old profile's nodes and creates the
        // new profile's, and the daemon reuses a freed id at once - so the new nodes can land
        // on the very ids the old ones had, and comparing ids reads that as "the old nodes are
        // still here". Serials are monotonic and never reused, so they answer the question the
        // test is actually asking. The test's own warning that "any node id held across it is
        // stale" applies to the test as much as to a caller.
        // ! Filtered or set above.
        List<ulong> CardNodes() =>
            [
                .. registry
                    .Current.Nodes.Where(n => n.DeviceId == card.Id && n.Serial is not null)
                    .Select(n => n.Serial!.Value),
            ];

        // Names, for the restore half. Serials answer "are these the same node instances",
        // which is the right question on the way out and the wrong one on the way back: a
        // profile round-trip destroys the original profile's nodes and creates them again,
        // and serials are monotonic and never reused, so a perfectly restored card comes back
        // with the same names under new serials. Comparing serials there reports every
        // restored node as a leftover, and no amount of waiting clears it.
        // ! Filtered or set above.
        List<string> CardNodeNames() =>
            [
                .. registry
                    .Current.Nodes.Where(n => n.DeviceId == card.Id && n.Name is not null)
                    .Select(n => n.Name!)
                    .Order(StringComparer.Ordinal),
            ];

        List<ulong> before = CardNodes();
        List<string> beforeNames = CardNodeNames();
        try
        {
            // Switching a profile is the most destructive thing this library can do to a graph:
            // the nodes the old profile provided are removed and the new profile's appear. Any
            // node id held across it is stale, which is the trap worth proving.
            await control.SetProfileAsync(candidates[0], cancellationToken: cts.Token);
            await registry.ReadyAsync(cts.Token);

            PipeWireProfile? now = await control.GetProfileAsync(cts.Token);
            Assert.IsNotNull(now);
            Assert.AreEqual(candidates[0].Index, now.Index, "the card did not switch profile");

            // A profile that offers different endpoints exchanges the card's nodes rather than
            // adding to them, so an id held across the switch is stale.
            //
            // Waiting for the set to settle is required, not just tidy: flipping a card back
            // before its new profile has settled strands that profile's nodes for the rest of
            // the session. That is the daemon's behaviour, not this library's - two bare
            // `pw-cli set-param <dev> Profile` calls back to back reproduce it, and the same
            // pair with a settle between them does not.
            // Stable across several consecutive samples, not just two. A single unchanged
            // 100ms sample is not settled: the daemon creates the new profile's nodes over
            // more than one cycle, so a reading taken between two of them looks identical to
            // a finished one. Flipping back on that reading is what strands nodes, and it is
            // why this loop failed intermittently when it required one repeat.
            List<ulong> settled = [];
            int stableSamples = 0;
            for (int attempt = 0; attempt < 100; attempt++)
            {
                List<ulong> seen = CardNodes();
                if (seen.Count > 0 && !seen.Intersect(before).Any() && seen.SequenceEqual(settled))
                {
                    if (++stableSamples >= 5)
                    {
                        break;
                    }
                }
                else
                {
                    stableSamples = 0;
                }

                settled = seen;
                await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, cts.Token);
            }

            Assert.IsEmpty(
                before.Intersect(CardNodes()),
                "the old profile's nodes are still on the card after the switch: "
                    + string.Join(", ", before.Intersect(CardNodes()))
            );

            // The device is still coherent afterwards: it still enumerates, and its routes are
            // the new profile's rather than a mixture.
            Assert.IsNotEmpty(await control.EnumerateProfilesAsync(cts.Token));
            await control.GetActiveRoutesAsync(cts.Token);
        }
        catch (PipeWireException ex)
        {
            cardGone = await CardGoneAsync(registry, control.Id, cts.Token);
            if (!cardGone)
            {
                throw;
            }

            Assert.Inconclusive($"the card left the graph mid-test: {ex.Message}");
        }
        finally
        {
            // Put the machine back however the test ended. Leaving someone's sound card on a
            // different profile is not an acceptable side effect of running a test suite.
            // When the card is gone there is nothing to put back; the body's own outcome,
            // pass or fail, stands.
            if (!cardGone)
            {
                try
                {
                    await control.SetProfileAsync(
                        original,
                        cancellationToken: CancellationToken.None
                    );
                    await registry.ReadyAsync(CancellationToken.None);
                }
                catch (PipeWireException)
                {
                    cardGone = await CardGoneAsync(registry, control.Id, CancellationToken.None);
                    if (!cardGone)
                    {
                        throw;
                    }
                }
            }
        }

        if (!cardGone)
        {
            PipeWireProfile? restored = await control.GetProfileAsync(cts.Token);
            Assert.IsNotNull(restored);
            Assert.AreEqual(
                original.Index,
                restored.Index,
                "the original profile must have been restored"
            );

            // Teardown is not synchronous with the profile write, so the set is given time to
            // settle before anything is claimed about it.
            _ = await registry
                .WaitUntilAsync(_ => !CardNodeNames().Except(beforeNames).Any(), cts.Token)
                .Within(TimeSpan.FromSeconds(10), cts.Token);
            List<string> stale = [.. CardNodeNames().Except(beforeNames)];

            // The half this test is named for. Restoring the index while the other profile's
            // nodes stay on the card is not a restore: they remain as candidate sinks and
            // sources for everything that runs afterwards, which is how they went unnoticed
            // while this test asserted the profile index alone.
            Assert.IsEmpty(
                stale,
                "nodes the other profile added outlived the switch back: "
                    + string.Join(", ", stale)
            );
        }
    }

    [TestMethod]
    [DoNotParallelize] // switches a session-wide WirePlumber setting for its duration
    public async Task SettingARouteVolumeAndRestoringIt_ChangesTheHardwareMixer()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40), TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-routevol",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;
        PipeWireDeviceProxy? found = await BindCardWithRoutesAsync(registry, cts.Token);
        if (found is null)
        {
            Assert.Inconclusive("no ALSA card on this session reports an active route.");
        }

        await using PipeWireDeviceProxy control = found;
        ImmutableArray<PipeWireRoute> active = await control.GetActiveRoutesAsync(cts.Token);

        PipeWireRoute? route = active.FirstOrDefault(r => !r.ChannelVolumes.IsEmpty);

        if (route is null)
        {
            Assert.Inconclusive("no active route on this card carries a volume.");
        }

        bool originalMute = route.IsMuted ?? false;

        // The session manager stores a card's route volumes and reapplies them whenever the
        // routes change or a stream arrives, which can land after the write below and before it
        // is read back. Its route restore is switched off for the test and put back afterwards,
        // as the card's own volume is.
        await using IAsyncDisposable noRouteRestore = await SessionSettings.OverrideAsync(
            registry,
            "device.restore-routes",
            "false",
            cts.Token
        );

        // Whether the card survived the test, so the restore below knows if there is
        // anything to restore to. On a session whose ALSA devices flap, the card can be
        // withdrawn between binding and writing; that is the session's instability, and it
        // reads here as a refusal from a dead proxy rather than as a halfway-applied write.
        bool cardGone = false;
        try
        {
            float[] test = [.. route.ChannelVolumes.Select(_ => 0.37f)];
            await control.SetRouteVolumeAsync(
                route,
                test,
                originalMute,
                cancellationToken: cts.Token
            );

            // Read once the device reports its routes changed: the write is processed by the
            // daemon before the card has applied it.
            (PipeWireRoute? changed, float first) = await control.SettleAsync(
                SpaParamType.Route,
                async ct =>
                {
                    ImmutableArray<PipeWireRoute> after = await control.GetActiveRoutesAsync(ct);
                    PipeWireRoute? now = after.FirstOrDefault(r => r.Index == route.Index);
                    return (
                        now,
                        Level: now is { ChannelVolumes: [float left, ..] } ? left : float.NaN
                    );
                },
                r => Math.Abs(r.Level - 0.37f) <= 0.02f,
                TimeSpan.FromSeconds(5),
                cts.Token
            );

            Assert.IsNotNull(changed, "the route must still be active after being written to");
            Assert.AreEqual(0.37f, first, 0.02f, "the hardware volume did not take");
        }
        catch (PipeWireException ex)
        {
            cardGone = await CardGoneAsync(registry, control.Id, cts.Token);
            if (!cardGone)
            {
                throw;
            }

            Assert.Inconclusive($"the card left the graph mid-test: {ex.Message}");
        }
        finally
        {
            // When the card is gone there is nothing to put back; the body's own outcome,
            // pass or fail, stands.
            if (!cardGone)
            {
                try
                {
                    await control.SetRouteVolumeAsync(
                        route,
                        route.ChannelVolumes.AsSpan(),
                        originalMute,
                        cancellationToken: CancellationToken.None
                    );
                }
                catch (PipeWireException)
                {
                    cardGone = await CardGoneAsync(registry, control.Id, CancellationToken.None);
                    if (!cardGone)
                    {
                        throw;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Binds the first ALSA card that actually reports active routes.
    /// </summary>
    /// <remarks>
    /// Taking the first ALSA device finds an HDMI output on most desktops, and those carry no
    /// routes - so every route test skipped without ever exercising the code it was written for.
    /// </remarks>
    private static async Task<PipeWireDeviceProxy?> BindCardWithRoutesAsync(
        PipeWireRegistry registry,
        CancellationToken cancellationToken
    )
    {
        foreach (
            PipeWireDevice card in registry.Current.Devices.Where(d =>
                string.Equals(d.Api, "alsa", StringComparison.Ordinal)
            )
        )
        {
            // A session manager that cannot open a busy card destroys and recreates its device, so the
            // card can be gone before this binds it. Then the next one is tried.
            PipeWireDeviceProxy control;
            try
            {
                control = await registry.BindAsync(card, cancellationToken);
            }
            catch (PipeWireException e) when (e.IsObjectGone)
            {
                continue;
            }

            try
            {
                if (!(await control.GetActiveRoutesAsync(cancellationToken)).IsEmpty)
                {
                    return control;
                }
            }
            catch (PipeWireException)
            {
                // A card that will not answer is not the one we are looking for.
            }

            await control.DisposeAsync();
        }

        return null;
    }

    /// <summary>Whether a card is still in the graph, after giving the registry a beat to notice.</summary>
    private static async Task<bool> CardGoneAsync(
        PipeWireRegistry registry,
        uint cardId,
        CancellationToken cancellationToken
    )
    {
        await registry.ReadyAsync(cancellationToken);
        return registry.Current.Devices.All(d => d.Id != cardId);
    }
}
