using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;

namespace PipeWire.NET.Tests;

/// <summary>
/// Serving a metadata store, rather than consuming one.
/// </summary>
/// <remarks>
/// The daemon returns an object the creating client is expected to serve. Nothing serving it
/// blocks the daemon and stops it answering every client on the machine. These check the store
/// works and that the session survives it.
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class MetadataProviderTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(40);

    [TestMethod]
    public async Task AKeyWithAnEmbeddedNul_IsRefusedBeforeItCanDesyncTheStore()
    {
        // Native strings end at the first NUL while the managed cache keys on the whole string.
        // Writing one would file an entry here the daemon records under a truncated key, and the
        // two would never reconcile - so the write is refused rather than half-applied.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-provider-nul",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        // Not exported: this one only checks argument validation, and a served store that is made and
        // unmade while a device is rebuilding can leave the daemon unable to answer anyone.
        await using var provider = new PipeWireMetadataProvider(
            ctx,
            GraphSession.UniqueName("pwnet-own"),
            export: false
        );
        await provider.PublishAsync(cts.Token);

        Assert.ThrowsExactly<ArgumentException>(() => provider.Set("a\0b", "v"));
        Assert.ThrowsExactly<ArgumentException>(() => provider.Set("k", "a\0b"));
        Assert.ThrowsExactly<ArgumentException>(() => provider.Set("k", "v", "a\0b"));
    }

    [TestMethod]
    public async Task AStoreWeServe_LeavesTheSessionResponsive()
    {
        var cli = CliTool.Require("pw-cli");
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-provider",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry registry = session.Registry;

        await using (
            var provider = new PipeWireMetadataProvider(ctx, GraphSession.UniqueName("pwnet-own"))
        )
        {
            // Export is a request, not a transaction: settle before treating the store as served.
            await provider.PublishAsync(cts.Token);
            provider.Set("k", "v");

            // The failure this exists for: the daemon stops answering every client, not just us.
            (int exit, _, _) = await cli.RunAsync(
                ["info", "0"],
                cts.Token,
                TimeSpan.FromSeconds(5)
            );
            Assert.AreEqual(0, exit, "the daemon stopped answering while we served a store");

            await registry.ReadyAsync(cts.Token);
        }

        (int after, _, _) = await cli.RunAsync(["info", "0"], cts.Token, TimeSpan.FromSeconds(5));
        Assert.AreEqual(0, after, "the daemon stopped answering after the store went away");
    }

    [TestMethod]
    public async Task AStoreWeServe_ReportsEveryChangeItAccepts()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-provider-events",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        // Not exported: these assertions are all in-process, and a served store that is made and
        // unmade while a device is rebuilding can leave the daemon unable to answer anyone.
        await using var provider = new PipeWireMetadataProvider(
            ctx,
            GraphSession.UniqueName("pwnet-own"),
            export: false
        );
        await provider.PublishAsync(cts.Token);

        var seen = new List<PipeWireMetadataEntry>();
        provider.EntryChanged += (_, e) =>
        {
            lock (seen)
            {
                seen.Add(e);
            }
        };

        provider.Set("a", "1");
        provider.Set("a", "2");
        provider.Set("a", value: null);

        lock (seen)
        {
            Assert.HasCount(3, seen, "each accepted change must be reported once");
            Assert.AreEqual("1", seen[0].Value);
            Assert.AreEqual("2", seen[1].Value);
            Assert.IsNull(seen[2].Value, "a removal is reported as a null value");
        }

        Assert.IsNull(provider.Get("a"));
        await Task.CompletedTask;
    }

    [TestMethod]
    public async Task ClearingAStoreWeServe_EmptiesEverySubjectInOneCallEach()
    {
        // One set per entry drops the loop lock between each, so a reader can catch the store
        // half-cleared. A null key is the implementation's own clear form: it empties the subject
        // and emits one notification without letting go of the lock.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-provider-clear",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        // Not exported: these assertions are all in-process, and a served store that is made and
        // unmade while a device is rebuilding can leave the daemon unable to answer anyone.
        await using var provider = new PipeWireMetadataProvider(
            ctx,
            GraphSession.UniqueName("pwnet-own"),
            export: false
        );
        await provider.PublishAsync(cts.Token);

        provider.Set("a", "1");
        provider.Set("b", "2");
        provider.Set("c", "3", subject: 7);
        provider.Set("d", "4", subject: 7);
        Assert.HasCount(4, provider.Entries);

        int notifications = 0;
        provider.EntryChanged += (_, _) => Interlocked.Increment(ref notifications);

        provider.Clear();

        Assert.IsEmpty(provider.Entries, "the store still holds entries after a clear");
        Assert.IsNull(provider.Get("a"));
        Assert.IsNull(provider.Get("c", subject: 7));

        // One notification per entry removed, from the callback that walks the cache. What the
        // clear does not do is issue one native write per entry.
        Assert.AreEqual(4, notifications, "every removal must be reported");
    }

    [TestMethod]
    public async Task ClearingAnEmptyStore_IsNotAnError()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-provider-clear-empty",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        // Not exported: these assertions are all in-process, and a served store that is made and
        // unmade while a device is rebuilding can leave the daemon unable to answer anyone.
        await using var provider = new PipeWireMetadataProvider(
            ctx,
            GraphSession.UniqueName("pwnet-own"),
            export: false
        );
        await provider.PublishAsync(cts.Token);

        provider.Clear();
        Assert.IsEmpty(provider.Entries);
    }

    [TestMethod]
    public async Task AUnexportedStore_StaysInsideThisProcess()
    {
        // Exporting is what publishes the global; without it the store works locally and
        // nothing else ever sees it. Disposing then using it is refused like any other use
        // after disposal.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-provider-local",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry registry = session.Registry;

        string name = GraphSession.UniqueName("pwnet-own");
        await using var provider = new PipeWireMetadataProvider(ctx, name, export: false);
        await provider.PublishAsync(cts.Token);

        provider.Set("k", "v");
        Assert.AreEqual("v", provider.Get("k"));

        await registry.ReadyAsync(cts.Token);
        Assert.IsNull(
            registry.Current.Objects.FirstOrDefault(o =>
                o is PipeWireMetadata metadata && metadata.Name == name
            ),
            "an unexported store is visible in the graph"
        );

        await provider.DisposeAsync();
        Assert.ThrowsExactly<ObjectDisposedException>(() => provider.Set("k", "v"));
    }

    [TestMethod]
    public async Task ClearingAStoreWeServeThroughItsBinding_EmptiesIt()
    {
        // The consumer is a second connection, which is what a store is for: serving and
        // consuming over one connection wedges the session, so no test does that here.
        // Clearing the session's shared store would take every client's defaults with it, so
        // the store cleared here is one this same test serves instead.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-provider-clearbind",
            cts.Token
        );
        PipeWireContext ctx = ctxSession.Context;

        string name = GraphSession.UniqueName("pwnet-own");
        await using var provider = new PipeWireMetadataProvider(ctx, name);
        await provider.PublishAsync(cts.Token);

        await using GraphSession readerSession = await GraphSession.ConnectAsync(
            "pwnet-provider-clearread",
            cts.Token
        );
        PipeWireRegistry readerRegistry = readerSession.Registry;

        PipeWireMetadataProxy? store = await readerRegistry.BindMetadataWhenPresentAsync(
            name,
            TimeSpan.FromSeconds(20),
            cts.Token
        );

        if (store is null)
        {
            Assert.Inconclusive("the served store never appeared in the graph.");
        }

        await using (store)
        {
            await store.ReadyAsync(cts.Token);
            await store.SetAsync("k", "v", cancellationToken: cts.Token);
            Assert.AreEqual("v", store.Get("k"));
            await WaitForProviderValueAsync(provider, "k", "v", cts.Token);

            // Per-key removals travel as property events, and a bulk clear as the store's own
            // clear method: the daemon passes both to the store that serves it.
            await store.SetAsync("j", "w", cancellationToken: cts.Token);
            await WaitForProviderValueAsync(provider, "j", "w", cts.Token);
            await store.SetAsync("j", value: null, cancellationToken: cts.Token);
            await WaitForProviderValueAsync(provider, "j", expected: null, cts.Token);

            await store.ClearAsync(cts.Token);

            Assert.IsNull(store.Get("k"), "the store still holds entries after a clear");
            await WaitForProviderValueAsync(provider, "k", expected: null, cts.Token);
            Assert.IsEmpty(provider.Entries, "the serving store kept entries a client cleared");
        }
    }

    /// <summary>
    /// A client binding the store is reported once it has been sent what the store holds.
    /// </summary>
    [TestMethod]
    public async Task AClientBindingTheStore_IsReportedOnceItHasTheContents()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-provider-bound",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        string name = GraphSession.UniqueName("pwnet-own");
        await using var provider = new PipeWireMetadataProvider(ctx, name);
        await provider.PublishAsync(cts.Token);
        provider.Set("held", "before the bind");
        // On a live session other clients bind every new store too, so only a bind that raised the
        // count past the one read here is waited for.
        int before = provider.BindCount;
        var bound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.ClientBound += (_, _) =>
        {
            if (provider.BindCount > before)
            {
                bound.TrySetResult();
            }
        };

        await using GraphSession readerSession = await GraphSession.ConnectAsync(
            "pwnet-provider-boundread",
            cts.Token
        );
        PipeWireRegistry readerRegistry = readerSession.Registry;
        PipeWireMetadataProxy? store = await readerRegistry.BindMetadataWhenPresentAsync(
            name,
            TimeSpan.FromSeconds(20),
            cts.Token
        );
        if (store is null)
        {
            Assert.Inconclusive("the served store never appeared in the graph.");
        }

        await using (store)
        {
            await bound
                .Task.WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System, cts.Token)
                .OrFail("the store was bound but never reported it");
            Assert.IsGreaterThan(before, provider.BindCount);

            _ = await store
                .UntilEntry("held", v => v is not null)
                .Within(TimeSpan.FromSeconds(5), cts.Token);
            Assert.AreEqual(
                "before the bind",
                store.Get("held"),
                "the bind was not sent the contents"
            );
        }
    }

    /// <summary>
    /// Binding a store through the connection that serves it is refused rather than hanging it.
    /// </summary>
    /// <remarks>
    /// module-metadata answers a bind by marking the binding client busy - the daemon stops reading
    /// its socket - until the exporter answers a ping. When the exporter is the same connection, that
    /// answer is never read and the connection hangs, every later request included. The registry
    /// knows which stores its own context serves and refuses those.
    /// </remarks>
    [TestMethod]
    public async Task BindingAStoreThroughTheConnectionThatServesIt_IsRefusedRatherThanHanging()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30), TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-provider-selfbind",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry registry = session.Registry;

        string name = string.Create(
            CultureInfo.InvariantCulture,
            $"pwnet-selfbind.{Environment.ProcessId}.{Random.Shared.Next():x}"
        );
        await using var provider = new PipeWireMetadataProvider(ctx, name);
        await provider.PublishAsync(cts.Token);

        PipeWireMetadata? store = await registry
            .WaitForAsync(g => g.GetMetadata(name), cts.Token)
            .OrDefaultWithin(TimeSpan.FromSeconds(5), cts.Token);

        Assert.IsNotNull(store, "the served store never reached the registry");

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            registry.BindMetadataAsync(name, cts.Token)
        );
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            registry.BindAsync(store, cts.Token)
        );

        // Refused before anything reached the daemon, so the connection is still answering.
        await Interop.CoreSync.RoundTripAsync(ctx, cts.Token);
    }

    /// <summary>
    /// Waits until the serving process holds an expected value for a key.
    /// </summary>
    /// <remarks>
    /// The writer's round-trip proves the daemon processed the write, not that the forward to
    /// this implementation has been dispatched yet, so reading immediately is a race the test
    /// would sometimes lose. A value that never arrives is still a failure, just a slower one.
    /// </remarks>
    private static async Task WaitForProviderValueAsync(
        PipeWireMetadataProvider provider,
        string key,
        string? expected,
        CancellationToken cancellationToken
    )
    {
        _ = await provider
            .UntilEntry(key, v => v == expected)
            .Within(TimeSpan.FromSeconds(15), cancellationToken);

        Assert.AreEqual(
            expected,
            provider.Get(key),
            $"the serving process never held '{expected ?? "<null>"}` for '{key}'"
        );
    }
}
