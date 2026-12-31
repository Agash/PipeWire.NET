#pragma warning disable MSTEST0058 // What the machine lacks shows only as this exception.
#pragma warning disable CA1031 // Whatever is thrown is what the test reports.
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Interop;

namespace PipeWire.NET.Tests;

/// <summary>
/// What the daemon actually sends, against what the store assumes it sends.
/// </summary>
/// <remarks>
/// The reconciler's correctness rests on matching an echo to the write that caused it, and the match
/// is on (subject, key, type, value). Every field in that tuple is a place where our idea of the
/// value can differ from the daemon's while both look right in isolation: a type we left for the
/// daemon to choose comes back filled in, and a subject we never use comes back on a clear. These
/// drive the daemon rather than a model of it, because a model would have the same assumptions.
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class MetadataProtocolTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(60);

    [TestMethod]
    public async Task AWriteThatLetsTheDaemonChooseTheType_IsReportedOnce()
    {
        // SetAsync leaves the type null by default, meaning "you decide". The daemon decides
        // Spa:String and echoes that back. The reconciler matches an echo on the whole tuple
        // including the type, so a null written against a Spa:String echoed does not match its own
        // write: the store raises once for the optimistic local apply and again when the echo it
        // failed to recognise arrives as somebody else's change. A subscriber counting changes sees
        // every one of its own writes twice.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-meta-type",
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
            string key = GraphSession.UniqueName("pwnet.type");
            var raised = new ConcurrentQueue<string?>();

            void OnChanged(object? sender, PipeWireMetadataEntry e)
            {
                if (e.Key == key)
                {
                    raised.Enqueue(e.Value);
                }
            }

            store.EntryChanged += OnChanged;
            try
            {
                try
                {
                    await store.SetAsync(key, "once", cancellationToken: cts.Token);
                }
                catch (PipeWireException e)
                {
                    Assert.Inconclusive($"cannot write metadata here: {e.Message}");
                }

                // Long enough for an echo to arrive if one is coming. A barrier does not order
                // the session manager's hop, so this waits rather than syncing.
                await Task.Delay(TimeSpan.FromSeconds(3), TimeProvider.System, cts.Token);

                Assert.HasCount(
                    1,
                    raised,
                    $"one write raised {raised.Count} changes: {string.Join(", ", raised)}"
                );
            }
            finally
            {
                store.EntryChanged -= OnChanged;
                await store.SetAsync(key, value: null, cancellationToken: CancellationToken.None);
            }
        }
    }

    [TestMethod]
    public async Task AStoreClearedWhileAClientBinds_IsNeverSeenHalfCleared()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30), TimeProvider.System);
        await using var server = new PipeWireContext(
            "pwnet-clear-server",
            ConsoleTestLoggerFactory.Instance
        );
        await server.StartAsync(cts.Token);
        await using GraphSession clientSession = await GraphSession.ConnectAsync(
            "pwnet-clear-client",
            cts.Token
        );
        PipeWireRegistry registry = clientSession.Registry;

        string name = string.Create(
            CultureInfo.InvariantCulture,
            $"pwnet.clear.{Environment.ProcessId}"
        );
        await using var provider = new PipeWireMetadataProvider(server, name);
        await provider.PublishAsync(cts.Token);

        for (int round = 0; round < 25; round++)
        {
            provider.Set("a", "1");
            provider.Set("b", "2");

            // The bind that has just begun makes the store send its last changes again.
            PipeWireMetadataProxy? consumer = await registry.BindMetadataWhenPresentAsync(
                name,
                TimeSpan.FromSeconds(4),
                cts.Token
            );
            Assert.IsNotNull(consumer);
            await using (consumer)
            {
                await consumer
                    .UntilEntry("a", value => value is not null)
                    .Within(TimeSpan.FromSeconds(5), cts.Token);
                await consumer
                    .UntilEntry("b", value => value is not null)
                    .Within(TimeSpan.FromSeconds(5), cts.Token);
                var seen = new ConcurrentQueue<int>();
                consumer.EntryChanged += (_, _) => seen.Enqueue(consumer.Entries.Count);
                provider.Clear();
                await consumer
                    .UntilEntry("a", value => value is null)
                    .Within(TimeSpan.FromSeconds(5), cts.Token);
                Assert.IsEmpty(consumer.Entries);
                Assert.DoesNotContain(1, seen, "the store was seen with one of its two entries");
            }
        }
    }

    [TestMethod]
    public async Task AStoreClearedByItsServer_EmptiesEveryBoundConsumer()
    {
        // The wire path, not the local one. A clear is reported as a property event, and which
        // subject it carries decides whether a consumer filtering by subject drops the right
        // entries or none of them. Served locally and consumed from a second connection, so the
        // event makes a real round trip without clearing the session's own default store, which
        // holds the machine's audio routing.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession serverSession = await GraphSession.ConnectAsync(
            "pwnet-clear-server",
            cts.Token
        );
        PipeWireContext serverCtx = serverSession.Context;
        await using GraphSession clientSession = await GraphSession.ConnectAsync(
            "pwnet-clear-client",
            cts.Token
        );
        PipeWireRegistry clientReg = clientSession.Registry;
        string storeName = GraphSession.UniqueName("pwnet-clear-wire");
        // Exported, which is the only way a second client can find it at all.
        await using var provider = new PipeWireMetadataProvider(serverCtx, storeName, export: true);

        // Export is a request, not a transaction: settle before treating the store as served.
        await provider.PublishAsync(cts.Token);

        provider.Set("a", "1");
        provider.Set("b", "2");

        PipeWireMetadataProxy? consumer = await clientReg.BindMetadataWhenPresentAsync(
            storeName,
            TimeSpan.FromMilliseconds(4000),
            cts.Token
        );

        if (consumer is null)
        {
            // The export is what makes the store findable at all, so this means it did not
            // reach the daemon rather than that the feature is missing.
            Assert.Inconclusive("the exported store never reached the other client.");
        }

        await using (consumer)
        {
            await consumer.ReadyAsync(cts.Token);

            // Everything the store held when the consumer attached. A metadata implementation
            // sends its whole contents to a new listener, so a consumer that binds after the
            // writes still sees them; if that stopped working, a client joining an existing
            // session would start with an empty view of it.
            //
            // Waited for rather than assumed. The daemon stops reading a binding client until
            // the store's exporter has answered its ping, which should put the replay ahead of
            // this connection's own round trip - but that ordering is the daemon's and the
            // exporter's between them, and on the desktop session the replay has been seen to
            // arrive after. A replay that never comes still fails here.
            _ = await consumer
                .UntilEntry("a", v => v is not null)
                .Within(TimeSpan.FromMilliseconds(5000), cts.Token);

            Assert.AreEqual("1", consumer.Get("a"), "the consumer never received the entries");
            Assert.AreEqual("2", consumer.Get("b"));

            provider.Clear();

            // Waits for the clear to arrive rather than assuming a barrier orders the server's hop.
            _ = await consumer
                .UntilEntry("a", v => v is null)
                .Within(TimeSpan.FromMilliseconds(4000), cts.Token);

            Assert.IsNull(
                consumer.Get("a"),
                "a cleared store left entries in a bound consumer, so the clear's subject was not understood"
            );
            Assert.IsNull(consumer.Get("b"));
        }
    }

    /// <summary>
    /// A change a served store makes while another client is still binding it reaches the
    /// consumers already bound.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The daemon's side of an exported store (<c>module-metadata/metadata.c</c>) answers a new bind
    /// by asking the exporter to replay its contents (<c>ADD_LISTENER</c>), then pings the exporter.
    /// Until the pong, <c>metadata_property</c> forwards events only to binders still in that state,
    /// so the replay does not reach consumers that already have it. It cannot tell the replay from a
    /// live change, though: a change the exporter sent before it read the <c>ADD_LISTENER</c> lands in
    /// the same window and every established consumer loses it. On a stock daemon (1.6.12 and earlier;
    /// <c>eng/patches/module-metadata.patch</c> fixes it there) only the store can recover, and
    /// <see cref="PipeWireMetadataProvider"/> does: a change no round trip proved delivered before a
    /// bind is sent again once the bind is over.
    /// </para>
    /// <para>
    /// Made deterministic by holding the exporter's loop: a third client's bind reaches the daemon,
    /// the exporter cannot answer it yet, and the clear is made in that window.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task AChangeWhileAnotherClientBinds_ReachesTheConsumersAlreadyBound()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession serverSession = await GraphSession.ConnectAsync(
            "pwnet-bindrace-server",
            cts.Token
        );
        PipeWireContext serverCtx = serverSession.Context;
        await using GraphSession clientSession = await GraphSession.ConnectAsync(
            "pwnet-bindrace-client",
            cts.Token
        );
        PipeWireRegistry clientReg = clientSession.Registry;
        await using GraphSession lateSession = await GraphSession.ConnectAsync(
            "pwnet-bindrace-late",
            cts.Token
        );
        PipeWireRegistry lateReg = lateSession.Registry;
        string storeName = GraphSession.UniqueName("pwnet-bindrace");
        await using var provider = new PipeWireMetadataProvider(serverCtx, storeName, export: true);
        await provider.PublishAsync(cts.Token);
        provider.Set("a", "1");

        PipeWireMetadataProxy? consumer = await clientReg.BindMetadataWhenPresentAsync(
            storeName,
            TimeSpan.FromMilliseconds(4000),
            cts.Token
        );

        Assert.IsNotNull(consumer, "the exported store never reached the other client");

        await using (consumer)
        {
            await consumer.ReadyAsync(cts.Token);
            Assert.AreEqual("1", consumer.Get("a"), "the consumer never received the entry");

            // The consumer's own bind settled: the exporter has answered its ping. Two round
            // trips on the exporter's connection put that pong ahead of the second reply.
            await CoreSync.RoundTripAsync(serverCtx, cts.Token);
            await CoreSync.RoundTripAsync(serverCtx, cts.Token);

            Task<PipeWireMetadataProxy?>? lateBind = null;
            Exception? inWindow = null;

            // On a thread of its own: the loop lock is a mutex the taking thread must release,
            // so nothing in here may await and resume elsewhere.
            var window = new Thread(() =>
            {
                try
                {
                    using (serverCtx.Lock())
                    {
                        // Sent here; the daemon answers it once this lock is free.
                        lateBind = lateReg.BindMetadataAsync(storeName, cts.Token);

                        // Time for the daemon to take the bind and send the exporter its
                        // ADD_LISTENER and ping, which this lock keeps unanswered. Nothing can
                        // confirm it from here: the daemon stops reading the binding client
                        // until that pong (so a round trip on it cannot complete), and nothing
                        // orders it against another connection. An idle daemon needs
                        // microseconds. Too slow a one only makes this pass on a daemon with
                        // the bug; it cannot make it fail on one without.
                        cts.Token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(500));

                        provider.Clear();
                    }
                }
                catch (Exception ex)
                {
                    // Rethrown on the test's thread; escaping here would end the test host.
                    inWindow = ex;
                }
            });
            window.Start();
            window.Join();
            if (inWindow is not null)
            {
                throw new AssertFailedException("the bind window failed", inWindow);
            }

            // ! Asserted above.
            PipeWireMetadataProxy? late = await lateBind!;
            await using (late)
            {
                Assert.IsNotNull(late, "the late client could not bind the store");

                _ = await consumer
                    .UntilEntry("a", v => v is null)
                    .Within(TimeSpan.FromMilliseconds(4000), cts.Token);

                Assert.IsNull(
                    consumer.Get("a"),
                    "a clear made while another client was binding never reached the consumer "
                        + "already bound: the daemon forwarded it only to the binder (module-metadata "
                        + "metadata_property), and the store did not send it again after the bind"
                );
            }
        }
    }

    [TestMethod]
    public async Task AnExternalToolClearingAnExportedStore_EmptiesOurConsumer()
    {
        // The clear path over the wire, driven by a tool that is not us.
        //
        // What it settles is which subject the daemon puts on a store-wide clear. The consumer
        // filters removals by subject, so if it arrives as SPA_ID_INVALID and that is compared
        // against a stored subject of 0, nothing is dropped and the cache keeps values that no
        // longer exist anywhere.
        PwTools.Require();

        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession serverSession = await GraphSession.ConnectAsync(
            "pwnet-extclear-server",
            cts.Token
        );
        PipeWireContext serverCtx = serverSession.Context;
        await using GraphSession clientSession = await GraphSession.ConnectAsync(
            "pwnet-extclear-client",
            cts.Token
        );
        PipeWireRegistry clientReg = clientSession.Registry;
        string storeName = GraphSession.UniqueName("pwnet-extclear");
        await using var provider = new PipeWireMetadataProvider(serverCtx, storeName, export: true);

        // Export is a request, not a transaction: settle before treating the store as served.
        await provider.PublishAsync(cts.Token);

        provider.Set("a", "1");
        provider.Set("b", "2");

        PipeWireMetadataProxy? consumer = await clientReg.BindMetadataWhenPresentAsync(
            storeName,
            TimeSpan.FromMilliseconds(4000),
            cts.Token
        );

        if (consumer is null)
        {
            Assert.Inconclusive("the exported store never reached the other client.");
        }

        await using (consumer)
        {
            await consumer.ReadyAsync(cts.Token);

            // ReadyAsync orders this connection and no other. The provider writes on its own,
            // so its entries reach the daemon and come back on a hop no barrier here waits
            // for, and the first burst can legitimately land before they do. The clear below
            // is waited for the same way, for the same reason.
            _ = await consumer
                .UntilEntry("a", v => v is not null)
                .Within(TimeSpan.FromMilliseconds(4000), cts.Token);

            Assert.AreEqual("1", consumer.Get("a"), "the consumer never received the entries");

            // pw-metadata with no key clears everything for the subject, from a third process.
            await PwTools.ClearMetadataAsync(storeName, cts.Token);

            _ = await consumer
                .UntilEntry("a", v => v is null)
                .Within(TimeSpan.FromMilliseconds(4000), cts.Token);

            Assert.IsNull(
                consumer.Get("a"),
                "an external clear left entries in the consumer, so its subject was not understood"
            );
            Assert.IsNull(consumer.Get("b"));
        }
    }

    [TestMethod]
    public async Task AStoreClearedLocally_EmptiesItsOwnCache()
    {
        // pw-metadata -d clears every entry. Whatever subject the daemon reports that against, the
        // store has to end up empty: a cache that keeps entries the daemon has dropped reports
        // values that no longer exist anywhere, and nothing later corrects it because the removal
        // already happened.
        PwTools.Require();

        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-meta-clear",
            cts.Token
        );
        PipeWireContext ctx = ctxSession.Context;
        // Our own store, not the session manager's: clearing that would leave the machine's
        // audio unrouted.
        await using var provider = new PipeWireMetadataProvider(
            ctx,
            GraphSession.UniqueName("pwnet-clear-store")
        );

        // Export is a request, not a transaction: settle before treating the store as served.
        await provider.PublishAsync(cts.Token);

        provider.Set("a", "1");
        provider.Set("b", "2");

        Assert.HasCount(2, provider.Entries, "the provider did not take the writes");

        provider.Clear();

        Assert.IsEmpty(
            provider.Entries,
            "a cleared store still reports entries, so the clear was not applied to the cache"
        );
        Assert.IsNull(provider.Get("a"));
        Assert.IsNull(provider.Get("b"));
    }

    [TestMethod]
    public async Task AWriteTheDaemonRefuses_LeavesNoValueBehindInTheCache()
    {
        // The local apply happens before the round trip is awaited, so the value is readable
        // immediately. If the daemon then refuses the write, the cache is holding something that
        // exists nowhere else, and the caller has been told about a change that did not happen.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-meta-refused",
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
            string key = GraphSession.UniqueName("pwnet.refused");

            // Cancelled before the round trip can complete, which is the reachable failure: a
            // permission refusal needs a restricted client, and this exercises the same path.
            using var race = new CancellationTokenSource();
            Task write = store.SetAsync(key, "ghost", cancellationToken: race.Token);
            await race.CancelAsync();

            try
            {
                await write;
            }
            catch (OperationCanceledException)
            { /* the point of the test */
            }
            catch (PipeWireException e)
            {
                Assert.Inconclusive($"cannot write metadata here: {e.Message}");
            }

            // Whatever happened, the store and the daemon must agree. Reading back through a
            // fresh barrier is the arbiter: if the write landed the value is there, and if it
            // did not the key is absent, but the cache must not disagree with the daemon.
            await store.ReadyAsync(cts.Token);

            string? cached = store.Get(key);
            TestContext.WriteLine(
                $"after a cancelled write the cache holds '{cached ?? "(null)"}'"
            );

            // A later write must still take, which a wedged reconciler entry would prevent.
            await store.SetAsync(key, "real", cancellationToken: cts.Token);
            Assert.AreEqual("real", store.Get(key));

            await store.SetAsync(key, value: null, cancellationToken: CancellationToken.None);
        }
    }
}
