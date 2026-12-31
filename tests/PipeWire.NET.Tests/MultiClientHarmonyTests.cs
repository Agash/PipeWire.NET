#pragma warning disable CA1031 // Whatever is thrown is what the test reports.
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// Several clients on one session at once: more than one instance of this library, external
/// producers, and the reference command-line tools, all acting on the same graph.
/// </summary>
/// <remarks>
/// Every other suite drives the daemon from a single context, which hides a whole class of defect:
/// a cache that only converges because nothing else is writing, an event that is only correct
/// because it was the local client that caused it, a view that agrees with itself rather than with
/// the session. These deliberately introduce a second opinion - another context in this process, a
/// real producer, a tool the library did not write - and require the views to agree afterwards.
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class MultiClientHarmonyTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(90);

    [TestMethod]
    public async Task EightContextsInOneProcess_AllConvergeOnTheSameGraph()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        // One process holding eight connections is not exotic - a host application, its plugins and
        // its UI can each end up with their own. They share a loader and a process heap but nothing
        // else, and each is meant to be an independent client of the daemon.
        Client[] clients =
        [
            .. await Task.WhenAll(
                Enumerable
                    .Range(0, 8)
                    .Select(i =>
                        ConnectAsync(
                            string.Create(CultureInfo.InvariantCulture, $"pwnet-harmony-{i}"),
                            cts.Token
                        )
                    )
            ),
        ];

        try
        {
            // A node created through one of them has to become visible to all of them, by id.
            PipeWireNode node = await clients[0]
                .Registry.CreateVirtualSinkAsync(
                    "Harmony",
                    new() { Name = GraphSession.UniqueName("pwnet_harmony") },
                    cts.Token
                );

            foreach (Client c in clients)
            {
                bool saw = await c
                    .Registry.WaitUntilAsync(g => g.GetNode(node.Id) is not null, cts.Token)
                    .Within(TimeSpan.FromSeconds(10), cts.Token);

                Assert.IsTrue(saw, "a node created by one client was never seen by another");
            }

            // And every one of them must be able to bind and drive it at the same time: eight
            // proxies to one global, eight independent parameter caches.
            PipeWireNodeProxy[] controls = await Task.WhenAll(
                clients.Select(c => c.Registry.BindAsync(node, cts.Token))
            );
            try
            {
                for (int i = 0; i < controls.Length; i++)
                {
                    await controls[i].SetVolumeAsync(0.1f + (i * 0.1f), cts.Token);
                }

                // The last write wins and everyone must agree on which that was, rather than each
                // believing whatever it wrote itself.
                float?[] seen = await controls.SettleAsync(
                    SpaParamType.Props,
                    async ct => await Task.WhenAll(controls.Select(c => c.GetVolumeAsync(ct))),
                    v => Array.TrueForAll(v, x => x is not null) && v.Distinct().Count() == 1,
                    TimeSpan.FromSeconds(15),
                    cts.Token
                );
                bool agreed =
                    Array.TrueForAll(seen, v => v is not null) && seen.Distinct().Count() == 1;

                Assert.IsTrue(agreed, "eight controls on one node did not converge on one volume");
            }
            finally
            {
                foreach (PipeWireNodeProxy c in controls)
                {
                    await c.DisposeAsync();
                }
            }

            await clients[0].Registry.DestroyAsync(node.Id, cts.Token);

            // Removal has to propagate as reliably as creation; a client that keeps a destroyed node
            // in its snapshot hands out ids that fail on the next bind.
            foreach (Client c in clients)
            {
                bool gone = await c
                    .Registry.WaitUntilAsync(g => g.GetNode(node.Id) is null, cts.Token)
                    .Within(TimeSpan.FromSeconds(10), cts.Token);

                Assert.IsTrue(gone, "a removed node stayed in another client's snapshot");
            }
        }
        finally
        {
            foreach (Client c in clients)
            {
                await c.DisposeAsync();
            }
        }
    }

    [TestMethod]
    public async Task TwoOfOurClientsAndPwCliFightingOverOneVolume_EndUpAgreeing()
    {
        PwTools.Require();
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using Client a = await ConnectAsync("pwnet-fight-a", cts.Token);
        await using Client b = await ConnectAsync("pwnet-fight-b", cts.Token);

        PipeWireNode node = await a.Registry.CreateVirtualSinkAsync(
            "Contended",
            new() { Name = GraphSession.UniqueName("pwnet_contended") },
            cts.Token
        );

        // b is a separate connection and learns about a's new node from the daemon, so it has to
        // be waited for: binding is against the caller's own snapshot, and on a loaded machine
        // b's has not caught up by the time the create returns on a.
        bool visibleToB = await b
            .Registry.WaitUntilAsync(g => g.GetNode(node.Id) is not null, cts.Token)
            .Within(TimeSpan.FromSeconds(10), cts.Token);
        Assert.IsTrue(visibleToB, "the second client never saw the contended node");

        await using PipeWireNodeProxy ca = await a.Registry.BindAsync(node, cts.Token);
        await using PipeWireNodeProxy cb = await b.Registry.BindAsync(node, cts.Token);

        // Three writers with no coordination between them. The library makes no ordering promise
        // here and cannot - what it must not do is end in a state where its two caches disagree
        // with each other or with the daemon.
        var faults = new ConcurrentQueue<string>();

        var writerA = Task.Run(
            async () =>
            {
                for (int i = 0; i < 40; i++)
                {
                    try
                    {
                        await ca.SetVolumeAsync(0.20f, cts.Token);
                    }
                    catch (Exception ex)
                    {
                        faults.Enqueue($"a: {ex.GetType().Name}: {ex.Message}");
                        return;
                    }
                }
            },
            cts.Token
        );

        var writerB = Task.Run(
            async () =>
            {
                for (int i = 0; i < 40; i++)
                {
                    try
                    {
                        await cb.SetVolumeAsync(0.60f, cts.Token);
                    }
                    catch (Exception ex)
                    {
                        faults.Enqueue($"b: {ex.GetType().Name}: {ex.Message}");
                        return;
                    }
                }
            },
            cts.Token
        );

        var writerCli = Task.Run(
            async () =>
            {
                for (int i = 0; i < 12; i++)
                {
                    await PwTools.SetNodeVolumeAsync(node.Id, 0.90f, cts.Token);
                }
            },
            cts.Token
        );

        await Task.WhenAll(writerA, writerB, writerCli)
            .WaitAsync(TimeSpan.FromSeconds(60), TimeProvider.System, cts.Token);
        Assert.IsTrue(faults.IsEmpty, string.Join("; ", faults));

        // Now nobody is writing. One more write settles the argument, and both caches have to report
        // it - a cache that suppressed the other client's echoes would be stuck on its own last
        // write instead.
        await ca.SetVolumeAsync(0.33f, cts.Token);

        static bool Agree((float? A, float? B) v) =>
            v.A is not null && v.B is not null && Math.Abs(v.A.Value - v.B.Value) < 0.001f;
        bool converged = Agree(
            await new PipeWireParameterProxy[] { ca, cb }.SettleAsync(
                SpaParamType.Props,
                async ct => (await ca.GetVolumeAsync(ct), await cb.GetVolumeAsync(ct)),
                Agree,
                TimeSpan.FromSeconds(20),
                cts.Token
            )
        );

        Assert.IsTrue(
            converged,
            "two clients did not agree on the volume after the writes stopped"
        );

        await a.Registry.DestroyAsync(node.Id, cts.Token);
    }

    [TestMethod]
    public async Task MetadataWrittenByEveryKindOfClient_ReachesEveryOtherOne()
    {
        PwTools.Require();
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using Client a = await ConnectAsync("pwnet-meta-a", cts.Token);
        await using Client b = await ConnectAsync("pwnet-meta-b", cts.Token);

        PipeWireMetadataProxy? sa = await a.Registry.BindMetadataAsync("default", cts.Token);
        PipeWireMetadataProxy? sb = await b.Registry.BindMetadataAsync("default", cts.Token);
        if (sa is null || sb is null)
        {
            Assert.Inconclusive("no default metadata store on this session.");
        }

        await using (sa)
        await using (sb)
        {
            string key = GraphSession.UniqueName("pwnet.harmony");
            var seenByB = new ConcurrentQueue<string?>();
            sb.EntryChanged += (_, e) =>
            {
                if (string.Equals(e.Key, key, StringComparison.Ordinal))
                {
                    seenByB.Enqueue(e.Value);
                }
            };

            // Our client writes; the other one must see it. Waited on the change event rather than
            // polled: polling cannot tell a relay that stalled from one that arrived without
            // raising anything, and the second of those is this library's defect rather than the
            // session manager's. The shared helper draws that line and fails on the near side of it.
            string? relayed = await MetadataRelay.AwaitRelayAsync(
                sb,
                key,
                () =>
                    sa.SetAsync(
                        key,
                        "from-a",
                        "Spa:String",
                        PipeWireMetadataProxy.SubjectCore,
                        cts.Token
                    ),
                cts.Token
            );

            Assert.AreEqual("from-a", relayed, "the relayed write carried the wrong value");

            // And the direction it breaks in the quiet way: a write from a client that is not this
            // library at all, to a key this library has just written. Suppressing our own echoes
            // must not suppress pw-metadata's.
            await PwTools.SetMetadataAsync(key, "from-pw-metadata", cts.Token);

            Assert.IsTrue(
                await sa.UntilEntry(key, v => v == "from-pw-metadata")
                    .Within(TimeSpan.FromSeconds(10), cts.Token),
                "an external write was not applied by the client that had just written the key"
            );
            Assert.IsTrue(
                await sb.UntilEntry(key, v => v == "from-pw-metadata")
                    .Within(TimeSpan.FromSeconds(10), cts.Token),
                "an external write was not applied by the observing client"
            );

            // The event has to have fired too, not just the cache updated: an application that only
            // listens would otherwise never learn of the change.
            Assert.Contains(
                "from-pw-metadata",
                seenByB,
                "the external write updated the cache but raised no event"
            );

            // A burst from both of ours at once, then a single external write on top. Whatever the
            // interleaving, the external value is the last one written and must be where everyone
            // ends up - this is the case the in-flight window is bounded by age for. Bounding it by
            // count instead drops values whose echoes are still in flight, and those echoes then
            // read as somebody else's change and put an old value back.
            await Task.WhenAll(
                Task.Run(
                    async () =>
                    {
                        for (int i = 0; i < 30; i++)
                        {
                            await sa.SetAsync(
                                key,
                                string.Create(CultureInfo.InvariantCulture, $"a-{i}"),
                                "Spa:String",
                                PipeWireMetadataProxy.SubjectCore,
                                cts.Token
                            );
                        }
                    },
                    cts.Token
                ),
                Task.Run(
                    async () =>
                    {
                        for (int i = 0; i < 30; i++)
                        {
                            await sb.SetAsync(
                                key,
                                string.Create(CultureInfo.InvariantCulture, $"b-{i}"),
                                "Spa:String",
                                PipeWireMetadataProxy.SubjectCore,
                                cts.Token
                            );
                        }
                    },
                    cts.Token
                )
            );

            await PwTools.SetMetadataAsync(key, "final", cts.Token);

            Assert.IsTrue(
                await Task.WhenAll(
                        sa.UntilEntry(key, v => v == "final"),
                        sb.UntilEntry(key, v => v == "final")
                    )
                    .Within(TimeSpan.FromSeconds(25), cts.Token),
                $"after a burst the clients settled on a='{sa.Get(key)}' b='{sb.Get(key)}', not the last write"
            );

            await sa.SetAsync(
                key,
                value: null,
                "Spa:String",
                PipeWireMetadataProxy.SubjectCore,
                cts.Token
            );
        }
    }

    [TestMethod]
    [TestCategory("RequiresGStreamer")]
    public async Task ARealProducerAndOurFilterAndAnObserver_AllRunAtOnce()
    {
        GstTestSource.RequireGStreamer();
        PwTools.Require();
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        // Every part is a separate client of the daemon.
        await using Client dsp = await ConnectAsync("pwnet-chain-dsp", cts.Token);
        await using Client observer = await ConnectAsync("pwnet-chain-observer", cts.Token);

        string sourceName = GraphSession.UniqueName("pwnet_chain_src");
        await using GstTestSource producer = await GstTestSource.StartAsync(
            dsp.Context,
            sourceName,
            "audiotestsrc is-live=true wave=sine ! audio/x-raw,format=F32LE,channels=2,rate=48000",
            "Audio/Source"
        );

        var cycles = new Tally();
        string dspName = GraphSession.UniqueName("pwnet_chain_dsp");
        await using var filter = new PipeWireFilter(dsp.Context, dspName);
        filter.ProcessCallback = (_, _) => cycles.Increment();

        filter.AddAudioPort(SpaDirection.Input, "in-l");
        filter.AddAudioPort(SpaDirection.Input, "in-r");
        filter.AddAudioPort(SpaDirection.Output, "out-l");
        filter.AddAudioPort(SpaDirection.Output, "out-r");

        uint filterNodeId = await filter.ConnectAsync(cancellationToken: cts.Token);

        // The observer - a completely separate connection - must see both of them, without either
        // having told it anything.
        bool sawBoth = await observer
            .Registry.WaitUntilAsync(
                g => g.GetNode(producer.NodeId) is not null && g.GetNode(filterNodeId) is not null,
                cts.Token
            )
            .Within(TimeSpan.FromSeconds(20), cts.Token);

        if (!sawBoth)
        {
            PipeWireGraphSnapshot g = observer.Registry.Current;
            Assert.Fail(
                $"an independent observer did not see both: producer id={producer.NodeId} "
                    + $"seen={g.GetNode(producer.NodeId) is not null}, filter id={filterNodeId} "
                    + $"seen={g.GetNode(filterNodeId) is not null}, observer knows {g.Nodes.Length} nodes"
            );
        }

        // Wired with pw-link, so the links are ones this library did not create and must still
        // account for correctly.
        // Resolved from the observer's own snapshot rather than by parsing names out of pw-link:
        // a filter's ports are not listed under its node name there, and matching on names finds
        // the producer's two and none of the filter's. Doing it by node id also makes the wiring
        // step check that an uninvolved client's view of the graph is good enough to act on.
        ImmutableArray<PipeWirePort> srcPorts = [];
        ImmutableArray<PipeWirePort> dspPorts = [];

        bool Wired(PipeWireGraphSnapshot g)
        {
            srcPorts =
            [
                .. g.GetPortsForNode(producer.NodeId)
                    .Where(p => p.Direction == SpaDirection.Output && !p.IsMonitor)
                    .OrderBy(p => p.Name, StringComparer.Ordinal),
            ];
            dspPorts =
            [
                .. g.GetPortsForNode(filterNodeId)
                    .Where(p => p.Direction == SpaDirection.Input)
                    .OrderBy(p => p.Name, StringComparer.Ordinal),
            ];

            return srcPorts.Length >= 2 && dspPorts.Length >= 2;
        }

        bool wired = await observer
            .Registry.WaitUntilAsync(Wired, cts.Token)
            .Within(TimeSpan.FromSeconds(20), cts.Token);
        _ = Wired(observer.Registry.Current);

        Assert.IsTrue(
            wired,
            $"producer id={producer.NodeId} published {srcPorts.Length} output port(s) and filter "
                + $"id={filterNodeId} {dspPorts.Length} input port(s); both need two"
        );

        for (int i = 0; i < 2; i++)
        {
            await PwTools.LinkAsync(
                srcPorts[i].Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                dspPorts[i].Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                cts.Token
            );
        }

        // Samples have to actually flow through the managed callback.
        Assert.IsTrue(
            await cycles.AtLeast(21).Within(TimeSpan.FromSeconds(25), cts.Token),
            $"the filter ran {cycles.Value} cycles with a real producer linked into it"
        );

        // And the observer's view of the links has to match pw-link's exactly - a graph it played no
        // part in building.
        // The two links pw-link made reach the observer's graph first; pw-link is then asked once.
        _ = await observer
            .Registry.WaitUntilAsync(
                g =>
                    Enumerable
                        .Range(0, 2)
                        .All(i =>
                            g.Links.Any(l =>
                                l.OutputPortId == srcPorts[i].Id && l.InputPortId == dspPorts[i].Id
                            )
                        ),
                cts.Token
            )
            .Within(TimeSpan.FromSeconds(20), cts.Token);
        List<(uint Link, uint Output, uint Input)> theirs = await PwTools.ListLinksAsync(cts.Token);
        ImmutableArray<PipeWireLink> ours = observer.Registry.Current.Links;
        Assert.AreSequenceEqual(
            [.. theirs.Select(l => l.Link)],
            [.. ours.Select(l => l.Id)],
            Microsoft.VisualStudio.TestTools.UnitTesting.SequenceOrder.InAnyOrder,
            "an observing client's link list did not match pw-link's"
        );
    }

    [TestMethod]
    public async Task ClientsJoiningAndLeavingWhileTheGraphChurns_NeverMissTheFinalState()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        // Connections opening and closing while the graph is being rebuilt underneath them. A client
        // that enumerates during a churn can legitimately see a torn-looking graph; what it must not
        // do is settle on one, so each is checked after the churn has stopped.
        await using Client churner = await ConnectAsync("pwnet-churn", cts.Token);

        var created = new ConcurrentBag<uint>();
        var faults = new ConcurrentQueue<string>();
        using var churning = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            churning.Token,
            cts.Token
        );

        var churn = Task.Run(
            async () =>
            {
                try
                {
                    while (!linked.Token.IsCancellationRequested)
                    {
                        PipeWireNode n = await churner.Registry.CreateVirtualSinkAsync(
                            "Churn",
                            new() { Name = GraphSession.UniqueName("pwnet_churn") },
                            linked.Token
                        );

                        created.Add(n.Id);
                        try
                        {
                            // Paced churn: each node lives a moment before it goes.
                            await Task.Delay(
                                TimeSpan.FromMilliseconds(30),
                                TimeProvider.System,
                                linked.Token
                            );
                        }
                        finally
                        {
                            // Uncancellable, and in a finally: cancellation lands between the create and
                            // the remove often enough that a cancellable removal strands a node, which
                            // the assertion after the churn then reads as the graph having gone stale.
                            await churner.Registry.DestroyAsync(n.Id, CancellationToken.None);
                        }
                    }
                }
                catch (OperationCanceledException)
                { /* the churn is stopped by cancellation. */
                }
                catch (Exception ex)
                {
                    faults.Enqueue($"churn: {ex.GetType().Name}: {ex.Message}");
                }
            },
            cts.Token
        );

        // Twenty short-lived clients arriving into the middle of that.
        for (int round = 0; round < 20; round++)
        {
            try
            {
                await using Client transient = await ConnectAsync(
                    string.Create(CultureInfo.InvariantCulture, $"pwnet-transient-{round}"),
                    cts.Token
                );
                Assert.IsGreaterThan(0, transient.Registry.Current.Version);
            }
            catch (Exception ex)
            {
                faults.Enqueue(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"transient {round}: {ex.GetType().Name}: {ex.Message}"
                    )
                );
            }
        }

        await churning.CancelAsync();
        await churn;
        Assert.IsTrue(faults.IsEmpty, string.Join("; ", faults));

        // One last client, connecting after everything has settled. It must see none of the churned
        // nodes - each was removed, and a stale global would show up here as a node that is gone.
        await using Client after = await ConnectAsync("pwnet-after-churn", cts.Token);

        bool clean = await after
            .Registry.WaitUntilAsync(g => !created.Any(id => g.GetNode(id) is not null), cts.Token)
            .Within(TimeSpan.FromSeconds(20), cts.Token);

        Assert.IsTrue(
            clean,
            "a client connecting after the churn still saw nodes that had been removed"
        );
    }

    [TestMethod]
    public async Task OneClientDyingWithWorkInFlight_LeavesTheOthersHealthy()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using Client survivor = await ConnectAsync("pwnet-survivor", cts.Token);

        // A client disposed while it still owns objects and has a read outstanding, repeatedly. The
        // daemon cleans up after it; the surviving connection must not be disturbed by that, and
        // must see the cleanup rather than keeping the dead client's nodes forever.
        var abandoned = new List<uint>();

        for (int round = 0; round < 6; round++)
        {
            Client doomed = await ConnectAsync(
                string.Create(CultureInfo.InvariantCulture, $"pwnet-doomed-{round}"),
                cts.Token
            );

            PipeWireNode n = await doomed.Registry.CreateVirtualSinkAsync(
                "Doomed",
                new() { Name = GraphSession.UniqueName("pwnet_doomed") },
                cts.Token
            );

            abandoned.Add(n.Id);

            PipeWireNodeProxy control = await doomed.Registry.BindAsync(n, cts.Token);

            // Disposed out from under an outstanding read, with the node never removed.
            Task<float?> reading = control.GetVolumeAsync(cts.Token);
            await doomed.DisposeAsync();

            try
            {
                await reading.WaitAsync(TimeSpan.FromSeconds(15), TimeProvider.System, cts.Token);
            }
            catch (ObjectDisposedException)
            { /* the expected outcome. */
            }
            catch (Exception e) when (e is InvalidOperationException or PipeWireException)
            { /* the connection went while the request was open. */
            }
            catch (OperationCanceledException)
            { /* likewise. */
            }

            await control.DisposeAsync();
        }

        // The survivor is still usable, and the daemon's cleanup of the dead clients' nodes has
        // reached it.
        Assert.IsTrue(
            await survivor
                .Registry.WaitUntilAsync(
                    g => !abandoned.Exists(id => g.GetNode(id) is not null),
                    cts.Token
                )
                .Within(TimeSpan.FromSeconds(25), cts.Token),
            "nodes owned by clients that went away stayed in the surviving client's graph"
        );

        PipeWireNode fresh = await survivor.Registry.CreateVirtualSinkAsync(
            "Survivor",
            new() { Name = GraphSession.UniqueName("pwnet_survivor") },
            cts.Token
        );

        await using PipeWireNodeProxy c = await survivor.Registry.BindAsync(fresh, cts.Token);
        Assert.IsNotNull(await c.GetVolumeAsync(cts.Token));

        await survivor.Registry.DestroyAsync(fresh.Id, cts.Token);
    }

    private static async Task<Client> ConnectAsync(string name, CancellationToken cancellationToken)
    {
        var context = new PipeWireContext(name, ConsoleTestLoggerFactory.Instance);
        await context.StartAsync(cancellationToken);
        var registry = new PipeWireRegistry(context);
        await registry.ReadyAsync(cancellationToken);
        return new Client { Context = context, Registry = registry };
    }

    private sealed class Client : IAsyncDisposable
    {
        public required PipeWireContext Context { get; init; }
        public required PipeWireRegistry Registry { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Registry.DisposeAsync();
            await Context.DisposeAsync();
        }
    }
}
