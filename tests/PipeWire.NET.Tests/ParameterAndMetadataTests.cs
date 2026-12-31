using System.Collections.Immutable;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// Parameters and metadata against a running daemon: reading a node's volume, writing it, switching
/// a device route, and reading the session's default sink.
/// </summary>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class ParameterAndMetadataTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(20);

    [TestMethod]
    public async Task AVirtualSink_ReportsAVolumeAndAcceptsANewOne()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-params",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;
        // A node we create ourselves, so nothing in the session is disturbed by changing it.
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "Params",
            new() { Name = GraphSession.UniqueName("pwnet_param_sink") },
            cts.Token
        );

        await using PipeWireNodeProxy control = await registry.BindAsync(node, cts.Token);

        float? volume = await control.GetVolumeAsync(cts.Token);
        Assert.IsNotNull(volume, "an audio sink must report a volume");

        // Deliberately no assertion about the starting value. A session manager restores
        // volumes by node.name, so a node created with a name used before comes back at
        // whatever it was last left at - the round-trip below is the real behaviour to pin.
        await control.SetVolumeAsync(0.25f, cts.Token);

        // Read back rather than trusting the write: set_param is unacknowledged, and a node is
        // entitled to clamp or ignore what it is given.
        float? quiet = await control.GetVolumeAsync(cts.Token);
        Assert.IsNotNull(quiet);
        Assert.AreEqual(0.25f, quiet.Value, 0.001f, "the volume did not take");

        // Twice, so a test that happened to start at the value it wrote still proves something.
        await control.SetVolumeAsync(0.8f, cts.Token);
        float? loud = await control.GetVolumeAsync(cts.Token);
        Assert.IsNotNull(loud);
        Assert.AreEqual(0.8f, loud.Value, 0.001f, "the second write did not take");

        await registry.DestroyAsync(node.Id, cts.Token);
    }

    [TestMethod]
    public async Task MuteAndChannelVolumes_RoundTripThroughTheDaemon()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-mute",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "Mute",
            new() { Name = GraphSession.UniqueName("pwnet_mute_sink"), RestoresVolume = false },
            cts.Token
        );

        await using PipeWireNodeProxy control = await registry.BindAsync(node, cts.Token);

        // Deliberately no assertion about the starting mute. A session manager restores
        // mute by node.name, so a node created with a name used before (the other TFM leg
        // runs in the same session) comes back as it was last left. Drive both directions
        // instead; each round-trip is the real behaviour to pin.
        await control.SetMutedAsync(muted: false, cts.Token);
        Assert.IsFalse(await control.GetMutedAsync(cts.Token), "unmute did not take");
        await control.SetMutedAsync(muted: true, cts.Token);
        Assert.IsTrue(await control.GetMutedAsync(cts.Token), "mute did not take");

        // A stereo sink has two channels, so two volumes.
        ImmutableArray<float> channels = await control.GetChannelVolumesAsync(cts.Token);
        Assert.HasCount(2, channels, "a stereo node has two channel volumes");

        // The node opted out of the session manager's restore, so the write is the only one; it is
        // read once the node reports it applied.
        await control.SetChannelVolumesAsync([0.4f, 0.6f], cancellationToken: cts.Token);
        ImmutableArray<float> after = await control.SettleAsync(
            SpaParamType.Props,
            control.GetChannelVolumesAsync,
            v => v.Length == 2 && Math.Abs(v[0] - 0.4f) <= 0.01f && Math.Abs(v[1] - 0.6f) <= 0.01f,
            TimeSpan.FromSeconds(5),
            cts.Token
        );

        Assert.HasCount(2, after, "a stereo node has two channel volumes");
        Assert.AreEqual(0.4f, after[0], 0.01f);
        Assert.AreEqual(0.6f, after[1], 0.01f);

        await registry.DestroyAsync(node.Id, cts.Token);
    }

    [TestMethod]
    public async Task PropertyInfo_NamesTheControlsTheNodeActuallyHas()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-propinfo",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "PropInfo",
            new() { Name = "pwnet_propinfo_sink" },
            cts.Token
        );

        await using PipeWireNodeProxy control = await registry.BindAsync(node, cts.Token);

        ImmutableArray<SpaObject> info = await control.EnumeratePropertyInfoAsync(cts.Token);
        Assert.IsNotEmpty(info, "a sink must describe the properties it supports");

        // Each entry says which property it describes.
        SpaProp[] described =
        [
            .. info.Select(o => o[SpaPropInfo.Id])
                .OfType<SpaId>()
                .Select(id => id.Value.As<SpaProp>()),
        ];

        Assert.Contains(SpaProp.Volume, described);
        Assert.Contains(SpaProp.Mute, described);
        Assert.Contains(SpaProp.ChannelVolumes, described);

        await registry.DestroyAsync(node.Id, cts.Token);
    }

    [TestMethod]
    public async Task AskingForAParameterANodeDoesNotHave_IsRefusedByTheDaemon()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-noparam",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "NoParam",
            new() { Name = "pwnet_noparam_sink" },
            cts.Token
        );

        await using PipeWireNodeProxy control = await registry.BindAsync(node, cts.Token);

        // A node has no profiles - that is a device parameter - and PipeWire answers an
        // unsupported parameter with an error rather than an empty result. Check what the
        // object advertises first, which is what CanRead exists for.
        Assert.IsFalse(
            control.CanRead(SpaParamType.EnumProfile),
            "a node must not advertise a device parameter"
        );

        await Assert.ThrowsExactlyAsync<PipeWireRequestRefusedException>(async () =>
            await control.EnumerateParametersAsync(
                SpaParamType.EnumProfile,
                cancellationToken: cts.Token
            )
        );

        await registry.DestroyAsync(node.Id, cts.Token);
    }

    [TestMethod]
    public async Task ADevice_ReportsTheProfilesAndRoutesItsCardOffers()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-device",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;
        PipeWireDevice? card = registry.Current.Devices.FirstOrDefault(d =>
            string.Equals(d.Api, "alsa", StringComparison.Ordinal)
        );

        if (card is null)
        {
            Assert.Inconclusive("this session has no ALSA card to enumerate.");
        }

        await using PipeWireDeviceProxy control = await registry.BindAsync(card, cts.Token);

        ImmutableArray<PipeWireProfile> profiles = await control.EnumerateProfilesAsync(cts.Token);
        Assert.IsNotEmpty(profiles, "an ALSA card must offer at least one profile");

        // Every profile names itself, which is what a profile switcher shows.
        foreach (PipeWireProfile profile in profiles)
        {
            Assert.IsNotNull(profile.Name, "a profile must carry its name");
        }

        PipeWireProfile? current = await control.GetProfileAsync(cts.Token);
        Assert.IsNotNull(current, "a card in use must report the profile it is using");
    }

    [TestMethod]
    [TestCategory("RequiresAudioRoute")]
    public async Task TheDefaultStore_ReportsTheSessionDefaultSink()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-metadata",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;
        // A default sink only exists where the session manager has somewhere to route.
        // Headless sessions never set one, so without this gate the test below can only
        // skip late (or time out waiting for a metadata burst a churned session never
        // finishes) instead of skipping fast.
        await SessionGates.RequireAudioRouteAsync(registry, cts.Token).ConfigureAwait(false);

        PipeWireMetadataProxy? store = await registry.BindMetadataAsync("default", cts.Token);
        if (store is null)
        {
            Assert.Inconclusive("no session manager is running, so there is no default store.");
        }

        await using (store)
        {
            // The store pushes everything it holds when the listener attaches; without the
            // barrier a read races that burst.

            // Waited for, not read once. The "default" store is served by the session manager, so its
            // entries travel wireplumber -> daemon -> here and are not ordered against our own
            // core sync: ReadyAsync proves the bind was processed, not that the contents have
            // arrived. Reading once turns that race into a skip.
            _ = await store
                .UntilEntry("default.audio.sink", v => v is not null)
                .Within(TimeSpan.FromSeconds(5), cts.Token);
            string? sink = new PipeWireDefaultDevices(store).AudioSink;

            if (sink is null)
            {
                Assert.Inconclusive("this session has no default sink set.");
            }

            // The daemon stores JSON, about itself rather than about one object; the store reads the name out of it.
            PipeWireMetadataEntry entry = store.Entries.Single(e => e.Key == "default.audio.sink");
            // ! Filtered or set above.
            Assert.Contains("name", entry.Value!);
            Assert.AreEqual(PipeWireMetadataProxy.SubjectCore, entry.Subject);

            // And it names a node that is actually in the graph when the session is coherent.
            // A session whose ALSA device is held by something else keeps a default naming a
            // node it then fails to create.
            if (!registry.Current.Nodes.Any(n => n.Name == sink))
            {
                Assert.Inconclusive(
                    $"the session's default sink is '{sink}', which is not a node in "
                        + "the graph. The session manager's state is inconsistent, which says "
                        + "nothing about the value this store read."
                );
            }
        }
    }

    [TestMethod]
    public async Task TheSettingsStore_ReportsTheGraphClock()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-settings",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireMetadataProxy? store = await registry.BindMetadataAsync("settings", cts.Token);
        if (store is null)
        {
            Assert.Inconclusive("this daemon has no settings store.");
        }

        await using (store)
        {
            Assert.IsNotEmpty(store.Entries, "the settings store must report its entries");
            Assert.IsNotNull(store.Get("clock.rate"), "the graph clock rate is a settings entry");
        }
    }

    [TestMethod]
    public async Task SubscribingToProps_RaisesWhenSomethingElseChangesTheVolume()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-subscribe",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "Subscribe",
            new() { Name = "pwnet_subscribe_sink" },
            cts.Token
        );

        await using PipeWireNodeProxy control = await registry.BindAsync(node, cts.Token);

        var changed = new TaskCompletionSource<SpaObject>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        control.ParameterChanged += (_, value) =>
        {
            if (value.ObjectId == SpaParamType.Props)
            {
                changed.TrySetResult(value);
            }
        };

        control.SubscribeParameters(SpaParamType.Props);
        await control.SetVolumeAsync(0.5f, cts.Token);

        SpaObject props = await changed.Task.WaitAsync(cts.Token);
        Assert.IsNotNull(
            props[SpaProp.Volume],
            "a subscribed Props change must carry the volume that changed"
        );

        await registry.DestroyAsync(node.Id, cts.Token);
    }

    [TestMethod]
    public async Task DisposingABindingWhileAReadIsInFlight_DoesNotHangOrCrash()
    {
#pragma warning disable CA2000 // The using disposes it; the analysis loses it in the lambdas below.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
#pragma warning restore CA2000
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-bindrace",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "BindRace",
            new() { Name = "pwnet_bindrace_sink" },
            cts.Token
        );

        PipeWireNodeProxy control = await registry.BindAsync(node, cts.Token);
        Task<float?> reading = control.GetVolumeAsync(cts.Token);
        await control.DisposeAsync();

        // Either answer is acceptable; hanging or aborting the process is not.
        try
        {
            await reading.WaitAsync(TimeSpan.FromSeconds(5), TimeProvider.System, cts.Token);
        }
        catch (ObjectDisposedException) { }
        catch (Exception e) when (e is InvalidOperationException or PipeWireException) { }

        await registry.DestroyAsync(node.Id, cts.Token);
    }

    [TestMethod]
    public async Task ANodeDescribesItsOwnParameters_BeforeAnythingIsAskedOfIt()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync("pwnet-info", cts.Token);
        PipeWireRegistry registry = session.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "Info",
            new() { Name = "pwnet_info_sink" },
            cts.Token
        );

        await using PipeWireNodeProxy control = await registry.BindAsync(node, cts.Token);

        // Nothing is populated until the daemon has sent its info, which it does unprompted.
        Assert.IsNotEmpty(control.Parameters, "the node must describe its parameters");
        Assert.IsTrue(control.CanRead(SpaParamType.Props), "an audio sink can be read");
        Assert.IsTrue(control.CanWrite(SpaParamType.Props), "an audio sink can be written");
        Assert.IsTrue(control.CanRead(SpaParamType.PropInfo));

        // Format is write-only on a node: enumerating it would be an error, so the flags have to
        // distinguish the two rather than reporting a single "supported".
        Assert.IsTrue(control.CanWrite(SpaParamType.Format));
        Assert.IsFalse(
            control.CanRead(SpaParamType.Format),
            "Format is advertised write-only and must not be reported as readable"
        );

        await registry.DestroyAsync(node.Id, cts.Token);
    }

    [TestMethod]
    public async Task ADeviceDescribesItsOwnParameters_Too()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-devinfo",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;
        PipeWireDevice? card = registry.Current.Devices.FirstOrDefault(d =>
            string.Equals(d.Api, "alsa", StringComparison.Ordinal)
        );

        if (card is null)
        {
            Assert.Inconclusive("this session has no ALSA card.");
        }

        await using PipeWireDeviceProxy control = await registry.BindAsync(card, cts.Token);

        Assert.IsNotEmpty(control.Parameters, "the device must describe its parameters");
        Assert.IsTrue(control.CanRead(SpaParamType.EnumProfile), "a card enumerates profiles");
        Assert.IsTrue(control.CanWrite(SpaParamType.Profile), "a card can be switched");
    }

    [TestMethod]
    public async Task AClientCanBeBoundAndItsPropertiesUpdated()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-clientprops",
            cts.Token
        );
        PipeWireRegistry registry = ctxSession.Registry;
        // Our own client, found by the pid the daemon read off the socket rather than by any
        // name we could have made up.
        PipeWireClient? me = registry.Current.Clients.FirstOrDefault(c =>
            c.ProcessId == Environment.ProcessId
        );

        if (me is null)
        {
            Assert.Inconclusive("this connection is not visible as a client object.");
        }

        await using PipeWireClientProxy control = await registry.BindAsync(me, cts.Token);

        // A client may always change its own properties, whatever its permissions are, so this
        // exercises the whole write path without needing to be a session manager.
        await control.UpdatePropertiesAsync(
            new Dictionary<string, string> { ["application.name"] = "pwnet-renamed" },
            cts.Token
        );
    }

    /// <summary>
    /// Confining a client leaves it seeing only what it was granted, and connected.
    /// </summary>
    /// <remarks>
    /// <para>
    /// What <see cref="PipeWireClientProxy.ConfineToAsync"/> is for: a session manager sandboxing an
    /// application. The client confined is a second connection of this test's own, never someone
    /// else's: it binds a few objects first, so the daemon has resources of its to take away.
    /// </para>
    /// <para>
    /// Carries <c>KillsTheDaemon</c> because on a stock daemon (1.6.12 and earlier) that path can abort it:
    /// <c>pw_global_update_permissions</c> destroys the client's resources while walking lists that a
    /// destroy can change under it, the object itself included when the client exported it
    /// (<c>assert(!resource->destroyed)</c> or a segfault). <c>eng/patches/libpipewire-permissions.patch</c> fixes it, and <c>eng/Verify.cs</c> runs this
    /// category against a daemon of its own that loads the patched library.
    /// </para>
    /// </remarks>
    [TestMethod]
    [TestCategory("KillsTheDaemon")]
    public async Task ConfiningAClient_LeavesItOnlyWhatItWasGrantedAndConnected()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        string appName = GraphSession.UniqueName("pwnet-confined");
        await using GraphSession managerSession = await GraphSession.ConnectAsync(
            "pwnet-confine-manager",
            cts.Token
        );
        PipeWireRegistry manager = managerSession.Registry;
        await using GraphSession appSession = await GraphSession.ConnectAsync(appName, cts.Token);
        PipeWireContext appCtx = appSession.Context;
        PipeWireRegistry app = appSession.Registry;
        // Objects the application holds bound, so confining it has resources to destroy.
        var held = new List<PipeWireNodeProxy>();
        foreach (PipeWireNode node in app.Current.Nodes.Take(4))
        {
            held.Add(await app.BindAsync(node, cts.Token));
        }

        Assert.IsNotEmpty(held, "the session has no nodes for the application to hold");
        Assert.IsNotEmpty(app.Current.Nodes, "the application saw no nodes to begin with");

        PipeWireClient confined = await manager
            .WaitForAsync(
                g => g.Clients.FirstOrDefault(c => c.ApplicationName == appName),
                cts.Token
            )
            .OrFail("the application's client never reached the manager's graph");

        await using PipeWireClientProxy control = await manager.BindAsync(confined, cts.Token);
        await control.ConfineToAsync(
            [new PipeWireObjectPermission(0, PipeWirePermissions.Read)],
            cts.Token
        );

        // Everything but the core is withdrawn from the application's view.
        _ = await app.WaitUntilAsync(g => g.Nodes.Length == 0, cts.Token)
            .Within(TimeSpan.FromSeconds(5), cts.Token);

        Assert.IsEmpty(
            app.Current.Nodes,
            "the confined application still sees nodes it was never granted"
        );

        // Read on the core is not enough to talk to it: every method needs X on its object
        // (protocol-native process_messages), so the application's sync is refused - and the
        // refusal has to reach it as one, not leave it waiting for a done that never comes.
        PipeWireException refused = await Assert.ThrowsAsync<PipeWireException>(() =>
            Interop.CoreSync.RoundTripAsync(appCtx, cts.Token)
        );
        Assert.IsTrue(
            refused.IsPermissionDenied,
            $"the refused sync reported {refused.Result}, not a denial"
        );

        // Granted execute on the core as well, as WirePlumber's access policy grants a sandboxed
        // client, it can talk to the daemon again and is still connected.
        await control.UpdatePermissionsAsync(
            [
                new PipeWireObjectPermission(
                    0,
                    PipeWirePermissions.Read | PipeWirePermissions.Execute
                ),
            ],
            cts.Token
        );
        await Interop.CoreSync.RoundTripAsync(appCtx, cts.Token);

        // And the manager's own view, and the daemon, are untouched.
        await manager.ReadyAsync(cts.Token);
        Assert.IsNotEmpty(
            manager.Current.Nodes,
            "confining another client emptied the manager's view"
        );

        foreach (PipeWireNodeProxy c in held)
        {
            await c.DisposeAsync();
        }
    }

    // Unique names per process: the session manager restores volume and mute by node.name,
    // so reusing a fixed name lets a previous leg's values race the assertions below.
}
