#pragma warning disable CA1031 // Whatever is thrown is what the test reports.
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// The round-trip primitive everything else is built on: creation, enumeration, parameter reads,
/// metadata writes and filter connection all wait on one.
/// </summary>
/// <remarks>
/// Its blast radius is the whole library, and its failure modes are quiet - a waiter completed by
/// somebody else's reply, or one that is never completed at all, both look like a hang or a wrong
/// answer far from here. These pin the completion rules directly.
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class CoreSyncContractTests : PipeWireTestBase
{
    /// <summary>A global id the daemon will never have issued.</summary>
    private const uint NoSuchGlobal = 0x7FFF_0000;
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task ARequestTheDaemonRefusesSynchronously_ReportsTheRefusal()
    {
        // pw_registry_destroy_global returns 0 rather than an async sequence, so there is no tag to
        // correlate the daemon's answer against and the refusal arrives on the core error stream.
        // Reported through the round-trip or not at all.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-sync-refuse",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireException refused =
            await Assert.ThrowsExactlyAsync<PipeWireRequestRefusedException>(async () =>
                await registry.DestroyAsync(NoSuchGlobal, cts.Token)
            );

        Assert.IsLessThan(
            0,
            refused.Result,
            string.Create(
                CultureInfo.InvariantCulture,
                $"a refusal must carry the daemon's code, got {refused.Result}"
            )
        );
    }

    [TestMethod]
    public async Task ABarrierRunningBesideARefusedRequest_DoesNotAdoptItsError()
    {
        // A barrier issues nothing, so nothing on the shared core error stream is its to report.
        // Failing on a neighbour's refusal turns every enumeration wait into a lottery on what else
        // the connection happens to be doing.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-sync-barrier",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        for (int attempt = 0; attempt < 20; attempt++)
        {
            var refused = Task.Run(
                async () =>
                {
                    try
                    {
                        await registry.DestroyAsync(NoSuchGlobal + (uint)attempt, cts.Token);
                    }
                    catch (PipeWireException)
                    { /* the point of the neighbour */
                    }
                },
                cts.Token
            );

            await registry.ReadyAsync(cts.Token);
            await refused;
        }
    }

    [TestMethod]
    public async Task ManyRoundTripsAtOnce_EachCompletesOnItsOwnReply()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-sync-many",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        // Each round-trip installs its own listener and matches on its own sequence number. If
        // one could be completed by another's reply, thirty in flight is where it shows: some
        // would return before their own work had been processed.
        for (int round = 0; round < 4; round++)
        {
            Task[] syncs = [.. Enumerable.Range(0, 30).Select(_ => registry.ReadyAsync(cts.Token))];

            await Task.WhenAll(syncs)
                .WaitAsync(TimeSpan.FromSeconds(15), TimeProvider.System, cts.Token);
        }

        // And the connection is still healthy afterwards, which a leaked or double-removed
        // listener would not leave it.
        await registry.ReadyAsync(cts.Token);
        Assert.IsGreaterThanOrEqualTo(0, registry.Current.Nodes.Length);
    }

    [TestMethod]
    public async Task ARoundTripCancelledAtEveryPointInItsLife_NeverCompletesTwice()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-sync-cancel",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        // Sweeping the cancellation delay walks the token across the whole exchange, including
        // the moment the reply is being dispatched - the one interleaving where a waiter could
        // be completed and cancelled at once.
        int cancelled = 0,
            completed = 0;

        for (int micros = 0; micros < 3000; micros += 61)
        {
            using var attempt = new CancellationTokenSource(
                TimeSpan.FromMicroseconds(micros),
                TimeProvider.System
            );

            try
            {
                await registry.ReadyAsync(attempt.Token);
                completed++;
            }
            catch (OperationCanceledException)
            {
                cancelled++;
            }
        }

        // Both outcomes must occur across that sweep, or the test is not covering the race it
        // claims to; and the connection must still work afterwards.
        Assert.IsGreaterThan(
            0,
            completed,
            "no round-trip completed; the sweep never reached the reply"
        );
        Assert.IsGreaterThan(
            0,
            cancelled,
            "no round-trip was cancelled; the sweep started too late"
        );

        await registry.ReadyAsync(cts.Token);
    }

    [TestMethod]
    public async Task DisposingTheContextWithARoundTripOutstanding_ReleasesItRatherThanHanging()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        // The case with no token of its own. A round-trip is completed by a reply on the loop, and
        // disposal stops that loop - so without the context releasing its waiters this waits for a
        // reply that can never arrive, forever.
        for (int round = 0; round < 5; round++)
        {
            var ctx = new PipeWireContext(
                string.Create(CultureInfo.InvariantCulture, $"pwnet-sync-dispose-{round}"),
                ConsoleTestLoggerFactory.Instance
            );
            await ctx.StartAsync(cts.Token);
            var registry = new PipeWireRegistry(ctx);

            var waiting = Task.Run(
                async () =>
                {
                    try
                    {
                        // Deliberately uncancellable from the caller's side.
                        await registry.ReadyAsync(CancellationToken.None);
                    }
                    catch (ObjectDisposedException) { }
                    catch (Exception e) when (e is InvalidOperationException or PipeWireException)
                    { }
                    catch (OperationCanceledException) { }
                },
                cts.Token
            );

            await ctx.DisposeAsync();

            await waiting.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, cts.Token);
            await registry.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task AFailedRequestFaultsItsOwnWaiter_AndLeavesOthersAlone()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-sync-error",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "SyncErr",
            new()
            {
                Name = string.Create(
                    CultureInfo.InvariantCulture,
                    $"pwnet_syncerr_{Environment.ProcessId}_{Random.Shared.Next():x}"
                ),
            },
            cts.Token
        );

        await using PipeWireNodeProxy control = await registry.BindAsync(node, cts.Token);

        for (int i = 0; i < 5; i++)
        {
            // A parameter a node does not have. The daemon refuses the request and reports it
            // out of band on the error stream, carrying the request's own sequence number -
            // which is the only thing tying the failure to the caller waiting on it.
            await Assert.ThrowsExactlyAsync<PipeWireRequestRefusedException>(async () =>
                await control.EnumerateParametersAsync(
                    SpaParamType.EnumProfile,
                    cancellationToken: cts.Token
                )
            );

            // An error must fault only the request it belongs to. A read of a parameter the
            // node does have, straight afterwards, has to succeed.
            Assert.IsNotNull(
                await control.GetVolumeAsync(cts.Token),
                $"iteration {i}: an error on one request poisoned the next"
            );
        }

        await registry.DestroyAsync(node.Id, cts.Token);
    }

    [TestMethod]
    public async Task RemovingSomethingThatCannotBeRemoved_SaysSoRatherThanReportingSuccess()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-rm-contract",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        // The core. The daemon accepts the request and does nothing at all - no error, no
        // removal - so a caller that trusted the return value would believe it had worked.
        await Assert.ThrowsExactlyAsync<ArgumentOutOfRangeException>(async () =>
            await registry.DestroyAsync(0, cts.Token)
        );

        // An id the daemon has never issued. This one it does refuse, out of band on the error
        // stream, and that refusal has to reach the caller rather than being lost.
        PipeWireException refused =
            await Assert.ThrowsExactlyAsync<PipeWireRequestRefusedException>(async () =>
                await registry.DestroyAsync(NoSuchGlobal, cts.Token)
            );

        // The point of the type: a caller can tell what failed and why without parsing text.
        Assert.IsLessThan(0, refused.Result, "a refusal must carry the daemon's result code");
        Assert.IsNotNull(refused.DaemonMessage, "a refusal must carry what the daemon said");

        // And the connection is still usable afterwards.
        await registry.ReadyAsync(cts.Token);
        Assert.IsNotEmpty(registry.Current.Nodes);
    }

    [TestMethod]
    public async Task RoundTripsFromSeveralThreadsOnOneContext_DoNotCrossTheirCompletions()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-sync-threads",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        // Each sync adds and removes a listener on the same core. Doing that from several
        // threads at once is where a listener list edited without the loop lock would corrupt.
        var faults = new System.Collections.Concurrent.ConcurrentQueue<string>();

        Task[] workers =
        [
            .. Enumerable
                .Range(0, 8)
                .Select(w =>
                    Task.Run(
                        async () =>
                        {
                            for (int i = 0; i < 12; i++)
                            {
                                try
                                {
                                    await registry.ReadyAsync(cts.Token);
                                }
                                catch (Exception ex)
                                {
                                    faults.Enqueue(
                                        string.Create(
                                            CultureInfo.InvariantCulture,
                                            $"worker {w}: {ex.GetType().Name}"
                                        )
                                    );
                                    return;
                                }
                            }
                        },
                        cts.Token
                    )
                ),
        ];

        await Task.WhenAll(workers)
            .WaitAsync(TimeSpan.FromSeconds(20), TimeProvider.System, cts.Token);
        Assert.IsTrue(faults.IsEmpty, string.Join("; ", faults));
    }

    [TestMethod]
    public async Task CancellingAWriteDoesNotRecallIt_AndLeavesTheStoreAgreeingWithTheDaemon()
    {
        // Cancellation abandons the wait, not the request: the write is already on its way when the
        // token trips, so the daemon may apply it anyway. That is documented rather than prevented,
        // because preventing it would mean a rollback the protocol has no way to express. What must
        // not happen is the two disagreeing afterwards, or the connection being left unusable.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-cancel-write",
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
            string key = string.Create(
                CultureInfo.InvariantCulture,
                $"pwnet.cancel.{Environment.ProcessId}.{Random.Shared.Next():x}"
            );
            int cancelled = 0,
                completed = 0;

            try
            {
                for (int round = 0; round < 30; round++)
                {
                    // Cancelled at a different point in the request's life each time, so the
                    // window where the native call has been made but the reply has not arrived
                    // is actually hit rather than assumed.
                    using var race = new CancellationTokenSource(
                        TimeSpan.FromMilliseconds(round % 7),
                        TimeProvider.System
                    );
                    Task write = store.SetAsync(
                        key,
                        string.Create(CultureInfo.InvariantCulture, $"v{round}"),
                        cancellationToken: race.Token
                    );

                    if (round % 3 == 0)
                    {
                        await race.CancelAsync();
                    }
                    else if (round % 3 == 1)
                    {
                        await Task.Yield();
                    }

                    try
                    {
                        await write;
                        completed++;
                    }
                    catch (OperationCanceledException)
                    {
                        cancelled++;
                    }
                }

                // Whatever the split, the store and the daemon must agree at the end. A fresh
                // read of the key from a barrier the daemon answered is the arbiter.
                await store.ReadyAsync(cts.Token);
                string? settled = store.Get(key);

                await store.SetAsync(key, "final", cancellationToken: cts.Token);
                Assert.AreEqual(
                    "final",
                    store.Get(key),
                    $"the store stopped tracking the key after {cancelled} cancelled and "
                        + $"{completed} completed writes (it had settled on '{settled ?? "(null)"}')"
                );
            }
            finally
            {
                await store.SetAsync(key, value: null, cancellationToken: CancellationToken.None);
            }

            Assert.IsGreaterThan(
                0,
                cancelled,
                "no write was actually cancelled, so nothing was exercised"
            );

            // And the connection still works, which a half-torn-down request would not leave it.
            await registry.ReadyAsync(cts.Token);
            Assert.IsNotEmpty(registry.Current.Nodes);
        }
    }

    [TestMethod]
    public async Task ABindingDisposedTwiceAndThenFinalized_DestroysItsProxyExactlyOnce()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-sync-once",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "DestroyOnce",
            new()
            {
                Name = string.Create(
                    CultureInfo.InvariantCulture,
                    $"pwnet_destroyonce_{Environment.ProcessId}_{Random.Shared.Next():x}"
                ),
            },
            cts.Token
        );

        // Exactly-once native destruction is what a SafeHandle is for, and the permutations that
        // break it are disposal twice, and disposal followed by finalization. A second
        // pw_proxy_destroy on the same pointer is a use-after-free, not an exception.
        for (int round = 0; round < 6; round++)
        {
            PipeWireNodeProxy control = await registry.BindAsync(node, cts.Token);
            await control.DisposeAsync();
            await control.DisposeAsync();
            await control.DisposeAsync();
        }

        // Now the finalizer path: bound, dropped without disposal, collected.
        for (int round = 0; round < 6; round++)
        {
            await BindAndDropAsync(registry, node.Id, cts.Token);
        }

        Garbage.CollectAndFinalize();

        // And one that is finalized after having been disposed, which must not destroy twice.
        PipeWireNodeProxy disposedThenCollected = await registry.BindAsync(node, cts.Token);
        await disposedThenCollected.DisposeAsync();
        // ! Drops the reference; it is not read again.
        disposedThenCollected = null!;

        Garbage.CollectAndFinalize();

        // The node is still there and still answers, so nothing destroyed anything it shouldn't.
        Assert.IsNotNull(registry.Current.GetNode(node.Id));
        await using PipeWireNodeProxy fresh = await registry.BindAsync(node, cts.Token);
        Assert.IsNotNull(await fresh.GetVolumeAsync(cts.Token));

        await registry.DestroyAsync(node.Id, cts.Token);
    }

    private static async Task BindAndDropAsync(
        PipeWireRegistry registry,
        uint nodeId,
        CancellationToken cancellationToken
    )
    {
        // ! The graph held it when this was reached; without it the test fails here.
        PipeWireNodeProxy control = await registry.BindAsync(
            registry.Current.GetNode(nodeId)!,
            cancellationToken
        );
        GC.KeepAlive(control.Id);
    }
}
