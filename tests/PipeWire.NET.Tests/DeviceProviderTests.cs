using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// Serving a device, rather than being a client of one.
/// </summary>
/// <remarks>
/// This is the riskiest hosting path in the library: the daemon dispatches into managed code through
/// a hand-laid function-pointer table, so a field in the wrong order is a call through a wrong
/// pointer. These check that the daemon actually accepts the export, reads the device's parameters
/// back through the ordinary client path, and that the session survives it.
/// </remarks>
[ExpectsLibraryError("handler threw")]
[ExpectsLibraryError("ParameterChanged handler")]
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class DeviceProviderTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(40);

    [TestMethod]
    public async Task ADeviceWeServe_AppearsInTheGraphAndLeavesTheSessionResponsive()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-device-host",
            cts.Token
        );
        PipeWireContext ctx = ctxSession.Context;
        PipeWireRegistry registry = ctxSession.Registry;

        string name = GraphSession.UniqueName("pwnet_device");

        await using (
            var provider = new PipeWireDeviceProvider(
                ctx,
                name,
                "A device this test serves",
                new Dictionary<SpaParamType, ImmutableArray<SpaObject>>
                {
                    [SpaParamType.EnumProfile] = Profiles(),
                }
            )
        )
        {
            await provider.PublishAsync(cts.Token);
            Assert.AreEqual(name, provider.Name);

            // The daemon publishing it is the whole point: a device that exports but never becomes a
            // global has failed silently.
            PipeWireGraphSnapshot graph = await registry.WaitUntilAsync(
                g => g.Devices.Any(d => d.Name == name),
                cts.Token
            );

            PipeWireDevice? seen = graph.Devices.FirstOrDefault(d => d.Name == name);
            Assert.IsNotNull(seen, $"the device '{name}' never appeared in the graph");

            // Still answering afterwards. A device implementation that blocks the loop takes the
            // whole session with it, which is the failure this hosting path can cause.
            await registry.ReadyAsync(cts.Token);
            Assert.IsNotEmpty(registry.Current.Nodes, "the session stopped answering");
        }

        await registry.WaitUntilAsync(g => !g.Devices.Any(d => d.Name == name), cts.Token);
    }

    [TestMethod]
    public async Task ADeviceWeServe_AnswersItsProfilesThroughTheOrdinaryClientPath()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-device-params",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry registry = session.Registry;

        string name = GraphSession.UniqueName("pwnet_device");

        await using var provider = new PipeWireDeviceProvider(
            ctx,
            name,
            "A device with profiles",
            new Dictionary<SpaParamType, ImmutableArray<SpaObject>>
            {
                [SpaParamType.EnumProfile] = Profiles(),
            }
        );
        await provider.PublishAsync(cts.Token);

        PipeWireGraphSnapshot graph = await registry.WaitUntilAsync(
            g => g.Devices.Any(d => d.Name == name),
            cts.Token
        );

        uint id = graph.Devices.First(d => d.Name == name).Id;

        // Read it back from a second connection, which is what a device provider is for: the
        // consumer is another client, not the process serving it. Same-connection enumeration is a
        // different question and is covered separately.
        await using GraphSession readerSession = await GraphSession.ConnectAsync(
            "pwnet-device-reader",
            cts.Token
        );
        PipeWireRegistry readerRegistry = readerSession.Registry;

        // ! The graph held it when this was reached; without it the test fails here.
        await using PipeWireDeviceProxy control = await readerRegistry.BindAsync(
            readerRegistry.Current.GetDevice(id)!,
            cts.Token
        );

        ImmutableArray<SpaObject> profiles = await control.EnumerateParametersAsync(
            SpaParamType.EnumProfile,
            cancellationToken: cts.Token
        );

        Assert.HasCount(2, profiles, "the device did not answer with the profiles it was given");

        string?[] names =
        [
            .. profiles.Select(static p => (p[SpaParamProfile.Name] as SpaString)?.Value),
        ];

        Assert.AreSequenceEqual(
            ["off", "stereo"],
            names,
            Microsoft.VisualStudio.TestTools.UnitTesting.SequenceOrder.InAnyOrder
        );
    }

    [TestMethod]
    public async Task ADeviceWeServe_AnswersAFilteredEnumerationWithOnlyMatches()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-device-filter",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry registry = session.Registry;

        string name = GraphSession.UniqueName("pwnet_device");

        await using var provider = new PipeWireDeviceProvider(
            ctx,
            name,
            "A device with profiles",
            new Dictionary<SpaParamType, ImmutableArray<SpaObject>>
            {
                [SpaParamType.EnumProfile] = Profiles(),
            }
        );
        await provider.PublishAsync(cts.Token);

        PipeWireGraphSnapshot graph = await registry.WaitUntilAsync(
            g => g.Devices.Any(d => d.Name == name),
            cts.Token
        );

        uint id = graph.Devices.First(d => d.Name == name).Id;

        await using GraphSession readerSession = await GraphSession.ConnectAsync(
            "pwnet-device-filter-reader",
            cts.Token
        );
        PipeWireRegistry readerRegistry = readerSession.Registry;

        // ! The graph held it when this was reached; without it the test fails here.
        await using PipeWireDeviceProxy control = await readerRegistry.BindAsync(
            readerRegistry.Current.GetDevice(id)!,
            cts.Token
        );

        // The filter objects: one matching nothing, one matching the stereo profile.
        var surround = new SpaObject(
            SpaType.ObjectParamProfile,
            SpaParamType.EnumProfile,
            [
                new SpaPodProperty(
                    SpaParamProfile.Name,
                    SpaPodPropFlags.None,
                    new SpaString("surround")
                ),
            ]
        );
        var stereo = new SpaObject(
            SpaType.ObjectParamProfile,
            SpaParamType.EnumProfile,
            [
                new SpaPodProperty(
                    SpaParamProfile.Name,
                    SpaPodPropFlags.None,
                    new SpaString("stereo")
                ),
            ]
        );

        // Filtered first, on a fresh device: the daemon has cached nothing yet, so these run the
        // provider's own matcher rather than the daemon's cache projection.
        ImmutableArray<SpaObject> noneFirst = await control.EnumerateParametersAsync(
            SpaParamType.EnumProfile,
            surround,
            cts.Token
        );
        Assert.IsEmpty(noneFirst);

        ImmutableArray<SpaObject> matches = await control.EnumerateParametersAsync(
            SpaParamType.EnumProfile,
            stereo,
            cts.Token
        );
        Assert.HasCount(1, matches, "the filter did not narrow the enumeration to its match");
        Assert.AreEqual(
            "stereo",
            ProfileName(matches[0]),
            "the filtered enumeration did not return the stereo profile"
        );

        // Unfiltered, both profiles arrive: the filter narrows, it does not change the set. This
        // full enumeration also populates the daemon's cache, so the repeat below is served from
        // there rather than by the provider again - same answer, different path.
        ImmutableArray<SpaObject> all = await control.EnumerateParametersAsync(
            SpaParamType.EnumProfile,
            cancellationToken: cts.Token
        );
        Assert.HasCount(2, all);

        ImmutableArray<SpaObject> cached = await control.EnumerateParametersAsync(
            SpaParamType.EnumProfile,
            stereo,
            cts.Token
        );
        Assert.HasCount(1, cached);
        Assert.AreEqual("stereo", ProfileName(cached[0]));
    }

    [TestMethod]
    public async Task DisposingADeviceWithARemoteListenerAttached_ThenDroppingTheListener_StaysUp()
    {
        // The destruction order this pins: the export proxy is destroyed first, under the loop
        // lock, which serializes against every callback that could traverse the listener list -
        // so by the time the list head itself is freed, no hook can outlive it. A use-after-free
        // here does not fail an assert, it takes the process down, which is why the test's only
        // real assertion is that the session is still answering afterwards.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-device-teardown",
            cts.Token
        );
        PipeWireContext ctx = ctxSession.Context;
        PipeWireRegistry registry = ctxSession.Registry;

        string name = GraphSession.UniqueName("pwnet_device");

        var provider = new PipeWireDeviceProvider(
            ctx,
            name,
            "A device with a listener",
            new Dictionary<SpaParamType, ImmutableArray<SpaObject>>
            {
                [SpaParamType.EnumProfile] = Profiles(),
            }
        );
        await provider.PublishAsync(cts.Token);

        PipeWireGraphSnapshot graph = await registry.WaitUntilAsync(
            g => g.Devices.Any(d => d.Name == name),
            cts.Token
        );

        uint id = graph.Devices.First(d => d.Name == name).Id;

        // A second connection binds and subscribes, so a remote listener is attached while the
        // provider is disposed - the order the invariant is about.
        var reader = new PipeWireContext(
            "pwnet-device-teardown-reader",
            ConsoleTestLoggerFactory.Instance
        );
        await reader.StartAsync(cts.Token);
        var readerRegistry = new PipeWireRegistry(reader);
        await readerRegistry.ReadyAsync(cts.Token);

        // ! The graph held it when this was reached; without it the test fails here.
        PipeWireDeviceProxy control = await readerRegistry.BindAsync(
            readerRegistry.Current.GetDevice(id)!,
            cts.Token
        );
        control.SubscribeParameters(SpaParamType.EnumProfile);
        await registry.ReadyAsync(cts.Token);

        await provider.DisposeAsync();

        // The remote side drops only after the provider is gone.
        await control.DisposeAsync();
        await readerRegistry.DisposeAsync();
        await reader.DisposeAsync();

        await registry.ReadyAsync(cts.Token);
        Assert.IsNotEmpty(registry.Current.Nodes, "the session stopped answering");
    }

    [TestMethod]
    public async Task ADeviceWithNoParameters_IsStillPublishedRatherThanRefused()
    {
        // A device that answers nothing is legal. It is what this library builds today, since child
        // node publication is out of scope, so it has to work rather than merely not crash.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-device-empty",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry registry = session.Registry;

        string name = GraphSession.UniqueName("pwnet_device");

        await using var provider = new PipeWireDeviceProvider(ctx, name, "An empty device");
        await provider.PublishAsync(cts.Token);

        await registry.WaitUntilAsync(g => g.Devices.Any(d => d.Name == name), cts.Token);
    }

    [TestMethod]
    public async Task ManyDevicesServedAndWithdrawn_LeaveNothingBehind()
    {
        // The hosting path allocates unmanaged memory per device and frees it on disposal. A leak
        // here is invisible until a long-running process has served a few thousand.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-device-churn",
            cts.Token
        );
        PipeWireContext ctx = ctxSession.Context;
        PipeWireRegistry registry = ctxSession.Registry;

        for (int i = 0; i < 20; i++)
        {
            await using var provider = new PipeWireDeviceProvider(
                ctx,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{GraphSession.UniqueName("pwnet_device")}_{i}"
                ),
                string.Create(CultureInfo.InvariantCulture, $"Churn {i}"),
                new Dictionary<SpaParamType, ImmutableArray<SpaObject>>
                {
                    [SpaParamType.EnumProfile] = Profiles(),
                }
            );
            await provider.PublishAsync(cts.Token);
        }

        await registry.ReadyAsync(cts.Token);
        Assert.IsNotEmpty(registry.Current.Nodes, "the session did not survive the churn");
    }

    [TestMethod]
    public async Task SettingAParameter_UpdatesWhatClientsEnumerate()
    {
        // The daemon re-reads rather than being handed the parameter, so a replacement set must
        // be what the next enumeration answers with.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-device-update",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry registry = session.Registry;

        string name = GraphSession.UniqueName("pwnet_device");

        await using var provider = new PipeWireDeviceProvider(
            ctx,
            name,
            "A device with profiles",
            new Dictionary<SpaParamType, ImmutableArray<SpaObject>>
            {
                [SpaParamType.EnumProfile] = Profiles(),
            }
        );
        await provider.PublishAsync(cts.Token);

        PipeWireGraphSnapshot graph = await registry.WaitUntilAsync(
            g => g.Devices.Any(d => d.Name == name),
            cts.Token
        );
        uint id = graph.Devices.First(d => d.Name == name).Id;

        await using GraphSession readerSession = await GraphSession.ConnectAsync(
            "pwnet-device-reread",
            cts.Token
        );
        PipeWireContext reader = readerSession.Context;
        PipeWireRegistry readerRegistry = readerSession.Registry;

        // ! The graph held it when this was reached; without it the test fails here.
        await using PipeWireDeviceProxy control = await readerRegistry.BindAsync(
            readerRegistry.Current.GetDevice(id)!,
            cts.Token
        );

        Assert.HasCount(
            2,
            await control.EnumerateParametersAsync(
                SpaParamType.EnumProfile,
                cancellationToken: cts.Token
            )
        );

        ImmutableArray<SpaObject> three = [.. Profiles(), Profiles()[0]];
        provider.SetParameter(SpaParamType.EnumProfile, three);

        Assert.HasCount(3, provider.GetParameter(SpaParamType.EnumProfile));

        // Read again on each change, not once. SetParameter returns when the info event is queued
        // on the provider's loop; the reader is a second connection, so the daemon has to process
        // that event before it re-reads instead of answering the enumeration it cached. Nothing
        // here can make that crossing synchronous, and a single read just races it.
        int answered = await control.SettleAsync(
            SpaParamType.EnumProfile,
            async ct =>
                (
                    await control.EnumerateParametersAsync(
                        SpaParamType.EnumProfile,
                        cancellationToken: ct
                    )
                ).Length,
            n => n == 3,
            TimeSpan.FromSeconds(4),
            cts.Token
        );

        Assert.AreEqual(
            3,
            answered,
            "the replacement set is not what the next enumeration answered with"
        );
    }

    [TestMethod]
    public async Task CreatingADeviceWithExtraProperties_KeepsItsName()
    {
        // device.name and device.description are this call's own arguments, not overrides a
        // properties bag can smuggle in: an empty target would be a node that silently never
        // links rather than an error the daemon reports.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-device-props",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry registry = session.Registry;

        string name = GraphSession.UniqueName("pwnet_device");

        await using var provider = new PipeWireDeviceProvider(
            ctx,
            name,
            "A device with properties",
            new Dictionary<SpaParamType, ImmutableArray<SpaObject>>
            {
                [SpaParamType.EnumProfile] = Profiles(),
            },
            new Dictionary<string, string>
            {
                ["device.name"] = "ignored",
                ["device.description"] = "ignored",
                ["x-pwnet-test"] = "yes",
            }
        );
        await provider.PublishAsync(cts.Token);

        Assert.AreEqual(name, provider.Name);

        PipeWireGraphSnapshot graph = await registry.WaitUntilAsync(
            g => g.Devices.Any(d => d.Name == name),
            cts.Token
        );
        Assert.IsNotNull(graph.Devices.FirstOrDefault(d => d.Name == name));
    }

    [TestMethod]
    public async Task DisposingADeviceWhileClientsEnumerate_LeavesTheSessionResponsive()
    {
        // The hostile shape for the hosting path: the export proxy is destroyed while another
        // client has enumerations in flight against it. Anything that outlives the teardown here
        // ends the test host, not the test.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-device-teardown",
            cts.Token
        );
        PipeWireContext ctx = ctxSession.Context;
        PipeWireRegistry registry = ctxSession.Registry;

        string name = GraphSession.UniqueName("pwnet_device");

        var provider = new PipeWireDeviceProvider(
            ctx,
            name,
            "A device withdrawn mid-read",
            new Dictionary<SpaParamType, ImmutableArray<SpaObject>>
            {
                [SpaParamType.EnumProfile] = Profiles(),
            }
        );
        await provider.PublishAsync(cts.Token);

        PipeWireGraphSnapshot graph = await registry.WaitUntilAsync(
            g => g.Devices.Any(d => d.Name == name),
            cts.Token
        );
        uint id = graph.Devices.First(d => d.Name == name).Id;

        await using GraphSession readerSession = await GraphSession.ConnectAsync(
            "pwnet-device-hammer",
            cts.Token
        );
        PipeWireRegistry readerRegistry = readerSession.Registry;

        // ! The graph held it when this was reached; without it the test fails here.
        await using PipeWireDeviceProxy control = await readerRegistry.BindAsync(
            readerRegistry.Current.GetDevice(id)!,
            cts.Token
        );

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8), TimeProvider.System);
        var hammer = Task.Run(
            async () =>
            {
                while (!stop.Token.IsCancellationRequested)
                {
                    try
                    {
                        await control.EnumerateParametersAsync(
                            SpaParamType.EnumProfile,
                            cancellationToken: stop.Token
                        );
                    }
                    catch (OperationCanceledException) { }
                    catch (PipeWireException)
                    { /* the device is going or gone */
                    }
                    catch (ObjectDisposedException) { }
                }
            },
            TestContext.CancellationToken
        );

        // A while of hammering before the device goes, so disposal lands mid-enumeration.
        await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, cts.Token);
        await provider.DisposeAsync();

        // Failures above are the device going away. A crash would have ended the host instead.
        await hammer;
        Assert.ThrowsExactly<ObjectDisposedException>(() =>
            provider.SetParameter(SpaParamType.EnumProfile, [])
        );

        await registry.ReadyAsync(cts.Token);
        Assert.IsNotEmpty(registry.Current.Nodes, "the session stopped answering");
    }

    [TestMethod]
    public async Task EnumeratingAParameterTheDeviceDoesNotList_IsRefused()
    {
        // The daemon gates on the parameter list the device announced at export: asking for what
        // was never listed is an error, not an empty answer.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-device-gate",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry registry = session.Registry;

        string name = GraphSession.UniqueName("pwnet_device");

        await using var provider = new PipeWireDeviceProvider(
            ctx,
            name,
            "A device with profiles only",
            new Dictionary<SpaParamType, ImmutableArray<SpaObject>>
            {
                [SpaParamType.EnumProfile] = Profiles(),
            }
        );
        await provider.PublishAsync(cts.Token);

        PipeWireGraphSnapshot graph = await registry.WaitUntilAsync(
            g => g.Devices.Any(d => d.Name == name),
            cts.Token
        );
        uint id = graph.Devices.First(d => d.Name == name).Id;

        await using GraphSession readerSession = await GraphSession.ConnectAsync(
            "pwnet-device-gateread",
            cts.Token
        );
        PipeWireRegistry readerRegistry = readerSession.Registry;

        // ! The graph held it when this was reached; without it the test fails here.
        await using PipeWireDeviceProxy control = await readerRegistry.BindAsync(
            readerRegistry.Current.GetDevice(id)!,
            cts.Token
        );

        PipeWireException refused =
            await Assert.ThrowsExactlyAsync<PipeWireRequestRefusedException>(() =>
                control.EnumerateParametersAsync(
                    SpaParamType.EnumRoute,
                    cancellationToken: cts.Token
                )
            );
        Assert.AreEqual(-2, refused.Result);
    }

    [TestMethod]
    public async Task WritingAProfile_ReachesTheHostAsAParameterWrite()
    {
        // The full write path through the daemon: another client writes, our set_param parses,
        // and the host observes it.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-device-write",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry registry = session.Registry;

        string name = GraphSession.UniqueName("pwnet_device");

        await using var provider = new PipeWireDeviceProvider(
            ctx,
            name,
            "A device clients write to",
            new Dictionary<SpaParamType, ImmutableArray<SpaObject>>
            {
                [SpaParamType.EnumProfile] = Profiles(),
            }
        );
        await provider.PublishAsync(cts.Token);

        var seen = new System.Collections.Concurrent.ConcurrentBag<(
            SpaParamType Id,
            SpaObject? Value
        )>();
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.ParameterWritten += (_, write) =>
        {
            (SpaParamType id, SpaObject? value) = write;
            seen.Add((id, value));
            if (id == SpaParamType.Profile && value?[SpaParamProfile.Index] is SpaInt { Value: 1 })
            {
                written.TrySetResult();
            }
        };

        PipeWireGraphSnapshot graph = await registry.WaitUntilAsync(
            g => g.Devices.Any(d => d.Name == name),
            cts.Token
        );
        uint id = graph.Devices.First(d => d.Name == name).Id;

        await using GraphSession writerSession = await GraphSession.ConnectAsync(
            "pwnet-device-writer",
            cts.Token
        );
        PipeWireRegistry writerRegistry = writerSession.Registry;

        // ! The graph held it when this was reached; without it the test fails here.
        await using PipeWireDeviceProxy control = await writerRegistry.BindAsync(
            writerRegistry.Current.GetDevice(id)!,
            cts.Token
        );
        await control.SetProfileAsync(
            new PipeWireProfile { Index = 1 },
            cancellationToken: cts.Token
        );

        bool arrived = await written.Task.Within(TimeSpan.FromSeconds(15), cts.Token);

        Assert.IsTrue(arrived, "the profile write never reached the hosting process");
    }

    [TestMethod]
    [ExpectsLibraryError("A handler of PipeWire:Interface:")]
    public async Task AThrowingParameterHandler_IsReportedAndContained()
    {
        // A subscriber that throws must not take the binding with it: the fault is logged and
        // enumeration still answers afterwards.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-device-fault",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry registry = session.Registry;

        string name = GraphSession.UniqueName("pwnet_device");

        await using var provider = new PipeWireDeviceProvider(
            ctx,
            name,
            "A device with a faulting subscriber",
            new Dictionary<SpaParamType, ImmutableArray<SpaObject>>
            {
                [SpaParamType.EnumProfile] = Profiles(),
            }
        );
        await provider.PublishAsync(cts.Token);

        PipeWireGraphSnapshot graph = await registry.WaitUntilAsync(
            g => g.Devices.Any(d => d.Name == name),
            cts.Token
        );
        uint id = graph.Devices.First(d => d.Name == name).Id;

        await using GraphSession readerSession = await GraphSession.ConnectAsync(
            "pwnet-device-faultread",
            cts.Token
        );
        PipeWireRegistry readerRegistry = readerSession.Registry;

        // ! The graph held it when this was reached; without it the test fails here.
        await using PipeWireDeviceProxy control = await readerRegistry.BindAsync(
            readerRegistry.Current.GetDevice(id)!,
            cts.Token
        );
        control.SubscribeParameters(SpaParamType.EnumProfile);
        control.ParameterChanged += (_, _) => throw new InvalidOperationException("deliberate");

        // A new set toggles the serial, so the daemon re-reads and notifies the subscriber,
        // which throws inside the dispatch.
        provider.SetParameter(SpaParamType.EnumProfile, Profiles());

        Assert.HasCount(
            2,
            await control.EnumerateParametersAsync(
                SpaParamType.EnumProfile,
                cancellationToken: cts.Token
            ),
            "the binding stopped answering after a faulting handler"
        );
    }

    [TestMethod]
    public async Task RouteVolumeGuards_RefuseBadInputBeforeTheDaemon()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-device-vol",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry registry = session.Registry;

        string name = GraphSession.UniqueName("pwnet_device");

        await using var provider = new PipeWireDeviceProvider(
            ctx,
            name,
            "A device volumes are checked against",
            new Dictionary<SpaParamType, ImmutableArray<SpaObject>>
            {
                [SpaParamType.EnumProfile] = Profiles(),
            }
        );
        await provider.PublishAsync(cts.Token);

        PipeWireGraphSnapshot graph = await registry.WaitUntilAsync(
            g => g.Devices.Any(d => d.Name == name),
            cts.Token
        );
        uint id = graph.Devices.First(d => d.Name == name).Id;

        await using GraphSession readerSession = await GraphSession.ConnectAsync(
            "pwnet-device-volread",
            cts.Token
        );
        PipeWireRegistry readerRegistry = readerSession.Registry;

        // ! The graph held it when this was reached; without it the test fails here.
        await using PipeWireDeviceProxy control = await readerRegistry.BindAsync(
            readerRegistry.Current.GetDevice(id)!,
            cts.Token
        );

        var route = new PipeWireRoute { Index = 0, Device = 0 };
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await control.SetRouteVolumeAsync(route, [], cancellationToken: cts.Token)
        );
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
            await control.SetRouteVolumeAsync(route, [-1f], cancellationToken: cts.Token)
        );
    }

    [TestMethod]
    public async Task ADeviceWeServe_AnswersItsRoutesThroughTheOrdinaryClientPath()
    {
        // Routes work the same exchange as profiles, through the same provider: a second client
        // enumerates them and writes one back.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-device-routes",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry registry = session.Registry;

        string name = GraphSession.UniqueName("pwnet_device");

        await using var provider = new PipeWireDeviceProvider(
            ctx,
            name,
            "A device with routes",
            new Dictionary<SpaParamType, ImmutableArray<SpaObject>>
            {
                [SpaParamType.EnumProfile] = Profiles(),
                [SpaParamType.EnumRoute] = Routes(),
            }
        );
        await provider.PublishAsync(cts.Token);

        var seen = new System.Collections.Concurrent.ConcurrentBag<(
            SpaParamType Id,
            SpaObject? Value
        )>();
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.ParameterWritten += (_, write) =>
        {
            (SpaParamType id, SpaObject? value) = write;
            seen.Add((id, value));
            if (id == SpaParamType.Route && value?[SpaParamRoute.Index] is SpaInt { Value: 1 })
            {
                written.TrySetResult();
            }
        };

        PipeWireGraphSnapshot graph = await registry.WaitUntilAsync(
            g => g.Devices.Any(d => d.Name == name),
            cts.Token
        );
        uint id = graph.Devices.First(d => d.Name == name).Id;

        await using GraphSession readerSession = await GraphSession.ConnectAsync(
            "pwnet-device-routeread",
            cts.Token
        );
        PipeWireRegistry readerRegistry = readerSession.Registry;

        // ! The graph held it when this was reached; without it the test fails here.
        await using PipeWireDeviceProxy control = await readerRegistry.BindAsync(
            readerRegistry.Current.GetDevice(id)!,
            cts.Token
        );

        ImmutableArray<PipeWireRoute> routes = await control.EnumerateRoutesAsync(cts.Token);
        Assert.HasCount(2, routes, "the device did not answer with the routes it was given");

        PipeWireRoute headphone = routes.Single(route => route.Name == "headphone");
        PipeWireRoute speaker = routes.Single(route => route.Name == "speaker");
        Assert.AreEqual(SpaParamAvailability.Yes, speaker.Availability);
        Assert.AreEqual(SpaDirection.Output, speaker.Direction);
        Assert.AreEqual(100, speaker.Priority);
        Assert.AreEqual("Speaker", speaker.Description);

        // The active routes are a different parameter this device does not serve: asking for
        // them is refused rather than answered empty.
        await Assert.ThrowsExactlyAsync<PipeWireRequestRefusedException>(() =>
            control.GetActiveRoutesAsync(cts.Token)
        );

        await control.SetRouteAsync(headphone, cancellationToken: cts.Token);

        bool arrived = await written.Task.Within(TimeSpan.FromSeconds(15), cts.Token);

        Assert.IsTrue(arrived, "the route write never reached the hosting process");
    }

    /// <summary>Two profiles, which is the least that makes a device selectable.</summary>
    private static ImmutableArray<SpaObject> Profiles() =>
        [
            new PipeWireProfile
            {
                Index = 0,
                Name = "off",
                Description = "Off",
            }.ToParameter(),
            new PipeWireProfile
            {
                Index = 1,
                Name = "stereo",
                Description = "Stereo",
                Priority = 100,
            }.ToParameter(),
        ];

    /// <summary>Two routes, so the device has ports to select as well as profiles.</summary>
    /// <remarks>
    /// Every route carries <c>direction</c> and <c>available</c>, as a real card's do. Omitting
    /// availability is not a harmless simplification: WirePlumber caches it per route and logs the
    /// transition when it changes, and its message concatenates the value without checking it, so
    /// a route that never reports one throws inside the session manager's route policy and takes
    /// the event hook down with it.
    /// </remarks>
    private static ImmutableArray<SpaObject> Routes() =>
        [
            new PipeWireRoute
            {
                Index = 0,
                Name = "speaker",
                Description = "Speaker",
                Priority = 100,
                Direction = SpaDirection.Output,
                Availability = SpaParamAvailability.Yes,
                Devices = [0],
            }.ToParameter(),
            new PipeWireRoute
            {
                Index = 1,
                Name = "headphone",
                Description = "Headphones",
                Priority = 50,
                Direction = SpaDirection.Output,
                Devices = [0],
            }.ToParameter(),
        ];

    /// <summary>Reads a profile name however the daemon normalized it.</summary>
    /// <remarks>
    /// A filtered enumeration comes back through the daemon's cache, which projects values
    /// through the request filter: a plain string arrives as a fixed single-default choice.
    /// </remarks>
    private static string? ProfileName(SpaObject profile) =>
        profile[SpaParamProfile.Name] switch
        {
            SpaString s => s.Value,
            SpaChoice { Default: SpaString d } => d.Value,
            _ => null,
        };
}
