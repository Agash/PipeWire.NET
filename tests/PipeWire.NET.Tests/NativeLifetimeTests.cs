#pragma warning disable CA2000 // What happens to objects nobody disposes is what is tested.
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>
/// The native ownership graph: proxy depends on core, core depends on loop.
/// </summary>
/// <remarks>
/// <para>
/// <c>pw_proxy_destroy</c> reads <c>proxy-&gt;core</c> while the context disconnects the core
/// independently, so the question is whether a proxy outliving the context dereferences freed memory.
/// </para>
/// <para>
/// During core teardown <c>destroy_proxy</c> sets <c>p-&gt;core = NULL</c> on every surviving proxy,
/// and both <c>pw_proxy_destroy</c> and <c>remove_from_map</c> guard on <c>proxy-&gt;core</c> being
/// non-null. The loop is separately protected by the handle ref-count.
/// </para>
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class NativeLifetimeTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(40);

    [TestMethod]
    public async Task DestroyingTheContextWhileOwningProxies_DoesNotAbort()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        var ctx = new PipeWireContext("pwnet-nl-owned", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(cts.Token);
        var reg = new PipeWireRegistry(ctx);
        await reg.ReadyAsync(cts.Token);

        for (int i = 0; i < 4; i++)
        {
            await reg.CreateVirtualSinkAsync(
                string.Create(CultureInfo.InvariantCulture, $"Owned {i}"),
                new() { Name = string.Create(CultureInfo.InvariantCulture, $"pwnet_nl_owned_{i}") },
                cts.Token
            );
        }

        await ctx.DisposeAsync(); // core disconnected, proxies still owned
        await reg.DisposeAsync(); // unwinds afterwards

        // Surviving is necessary but not sufficient: prove the process can still reach the daemon,
        // which a corrupted connection or a damaged loop would prevent.
        Assert.IsTrue(
            await CanStillConnectAsync(cts.Token),
            "the process survived but can no longer talk to the daemon"
        );
    }

    [TestMethod]
    public async Task ProxiesReleasedByFinalizationAfterTheContextIsGone_DoNotAbort()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        // No ordering guarantee remains except the handle ref-count.
        await CreateAndAbandonAsync(cts.Token);

        Garbage.CollectAndFinalize();

        // Released handles are torn down on the loop threads; a beat for that to happen, or crash.
        await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, cts.Token);

        Assert.IsTrue(
            await CanStillConnectAsync(cts.Token),
            "finalizing orphaned proxies left the process unable to reach the daemon"
        );
    }

    [TestMethod]
    public async Task ALingeringNodeSurvivesItsCreatorBeingFinalized_NotJustDisposed()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        // Linger is a property of the object on the daemon, not an artefact of shutdown: the
        // creator is abandoned to the finalizer, so the proxies are released with no ordering and
        // no chance for the library to say anything to the daemon first. If a finalizer took the
        // node with it, linger would be a promise the library breaks whenever a caller forgets a
        // using, which is exactly when they are relying on it.
        uint lingering = await CreateLingeringAndAbandonAsync(cts.Token);

        Garbage.CollectAndFinalize();

        // Released handles are torn down on the loop threads; a beat for that to happen, or crash.
        await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, cts.Token);

        await using GraphSession observerSession = await GraphSession.ConnectAsync(
            "pwnet-linger-finalize-obs",
            cts.Token
        );
        PipeWireRegistry registry = observerSession.Registry;

        Assert.IsNotNull(
            registry.Current.GetNode(lingering),
            "a lingering node did not survive its creator being finalized rather than disposed"
        );

        // And it is a real object, not a stale registry entry: another client can still take it down.
        await registry.DestroyAsync(lingering, cts.Token);
        await WaitForRemovedAsync(registry, lingering, cts.Token);
    }

    [TestMethod]
    public async Task AControlDroppedWithoutDisposing_IsStillCollectable()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        // A listener needs the daemon to be able to find the managed object, and the obvious way to
        // arrange that is a strong GCHandle. The trap is that the handle is freed by the proxy
        // handle's release path, the proxy handle is reached through the object the GCHandle roots,
        // and a rooted object is never finalized: the release that frees the handle is waiting on
        // the handle being freed. A caller who forgets a using then leaks the control, its proxy and
        // its listener for the life of the process, and no descriptor or daemon-side count shows it.
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-control-collect",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;

        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "Collect",
            new()
            {
                Name = string.Create(
                    CultureInfo.InvariantCulture,
                    $"pwnet_collect_{Environment.ProcessId}_{Random.Shared.Next():x}"
                ),
            },
            cts.Token
        );

        WeakReference weak = await BindAndAbandonAsync(registry, node.Id, cts.Token);

        // On a stack of its own: the frames that completed the bind still hold its result.
        await Task.Yield();

        Garbage.CollectAndFinalize();

        Assert.IsFalse(
            weak.IsAlive,
            "a control dropped without disposing is still rooted, so it and its proxy never go away"
        );

        await registry.DestroyAsync(node.Id, cts.Token);
    }

    [TestMethod]
    public async Task ManyContextsCreatedAndDisposed_DoNotAccumulateProcessResources()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        // pw_init is called per context and pw_deinit is never called. The balancing call is not
        // the fix it looks like: pw_deinit tears down process-global PipeWire state, and a library
        // that does that when its last context closes breaks a host application, or another library
        // in the same process, that is still using PipeWire.
        for (int i = 0; i < 10; i++)
        {
            await using var warm = new PipeWireContext(
                string.Create(CultureInfo.InvariantCulture, $"pwnet-init-warm-{i}"),
                ConsoleTestLoggerFactory.Instance
            );
            await warm.StartAsync(cts.Token);
        }

        Garbage.CollectAndFinalize();

        int fdsBefore = OpenFileDescriptors();
        int threadsBefore = ProcessThreads();
        long rssBefore = ResidentBytes();

        const int Rounds = 100;
        for (int i = 0; i < Rounds; i++)
        {
            await using var ctx = new PipeWireContext(
                string.Create(CultureInfo.InvariantCulture, $"pwnet-init-{i}"),
                ConsoleTestLoggerFactory.Instance
            );
            await ctx.StartAsync(cts.Token);
        }

        Garbage.CollectAndFinalize();

        int fdsAfter = OpenFileDescriptors();
        int threadsAfter = ProcessThreads();
        long rssAfter = ResidentBytes();

        TestContext.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{Rounds} contexts: fds {fdsBefore} -> {fdsAfter}, threads {threadsBefore} -> {threadsAfter}, "
            )
                + string.Create(
                    CultureInfo.InvariantCulture,
                    $"rss {rssBefore / 1024}KB -> {rssAfter / 1024}KB"
                )
        );

        Assert.IsLessThanOrEqualTo(
            fdsBefore + 2,
            fdsAfter,
            string.Create(
                CultureInfo.InvariantCulture,
                $"file descriptors grew {fdsBefore} -> {fdsAfter} over {Rounds} contexts"
            )
        );
        Assert.IsLessThanOrEqualTo(
            threadsBefore + 1,
            threadsAfter,
            string.Create(
                CultureInfo.InvariantCulture,
                $"threads grew {threadsBefore} -> {threadsAfter}, so loop threads are being stranded"
            )
        );

        // Resident memory is the coarse backstop; the descriptor and thread counts above are the
        // precise ones, and they are exact. What this catches is a per-pw_init allocation never
        // released, which at these round counts is hundreds of kilobytes.
        //
        // The bound is what the allocator keeps, not what the process needs: glibc returns pages to
        // its own arenas rather than the kernel, and how much it holds differs by version - the same
        // 100 rounds retain about 600KB on Ubuntu 26.04 where they retained under 512KB on 24.04.
        // A megabyte still fails a leak of 10KB a round, and stops a glibc upgrade reading as one.
        const long RetainedBound = 1024 * 1024;

        Assert.IsLessThan(
            RetainedBound,
            rssAfter - rssBefore,
            string.Create(
                CultureInfo.InvariantCulture,
                $"resident memory grew {(rssAfter - rssBefore) / 1024}KB over {Rounds} contexts"
            )
        );
    }

    [TestMethod]
    public async Task TheLoopOutlivesEveryProxyThatReferencesIt()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        // The ref-count exists so the loop cannot be destroyed while a proxy still needs it to
        // take the loop lock during its own destruction. Disposing the context asks for the loop
        // to go; the proxies must keep it alive until they are done with it.
        var ctx = new PipeWireContext("pwnet-nl-looprefs", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(cts.Token);
        var reg = new PipeWireRegistry(ctx);
        await reg.ReadyAsync(cts.Token);

        PipeWireNode node = await reg.CreateVirtualSinkAsync(
            "LoopRef",
            new() { Name = "pwnet_nl_loopref" },
            cts.Token
        );
        Assert.IsNotNull(reg.Current.GetNode(node.Id));

        await ctx.DisposeAsync();

        // Destroying a proxy takes the loop lock. If the loop had really gone, this is where it
        // would fault rather than throw.
        await reg.DisposeAsync();

        Assert.IsTrue(
            await CanStillConnectAsync(cts.Token),
            "tearing down proxies after the context left the process unusable"
        );
    }

    [TestMethod]
    public async Task AForeignObjectIsNeverDestroyedThroughAProxyWeDoNotOwn()
    {
        PwTools.Require();
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-nl-foreign",
            cts.Token
        );
        PipeWireRegistry reg = session.Registry;

        // A node published by another process. We hold no proxy for it, so our disposal must not
        // attempt pw_proxy_destroy against something we never created - the double-destruction
        // that an ownership abstraction hiding the distinction would cause.
        await using PwTools.Loopback loop = await PwTools.StartLoopbackAsync(
            "pwnet_nl_foreign",
            cts.Token
        );

        PipeWireGraphSnapshot graph = await reg.WaitUntilAsync(
            g => g.Nodes.Any(n => n.Name == "input.pwnet_nl_foreign"),
            cts.Token
        );

        uint foreignId = graph.Nodes.First(n => n.Name == "input.pwnet_nl_foreign").Id;
        Assert.IsNotNull(reg.Current.GetNode(foreignId));

        // Our own node alongside it, so disposal has both kinds to unwind.
        await reg.CreateVirtualSinkAsync("Ours", new() { Name = "pwnet_nl_ours" }, cts.Token);

        // Disposal releases only what we own. A second destroy of the foreign object would trip
        // the assertion in proxy.c and abort.
        await reg.DisposeAsync();

        Assert.IsTrue(
            await ForeignNodeStillPresentAsync("input.pwnet_nl_foreign", cts.Token),
            "disposing our registry destroyed a node belonging to another process"
        );
    }

    [TestMethod]
    public async Task DestroyingTheContextWhileAStreamIsConnected_DoesNotAbandonIt()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        // pw_stream is the one PipeWire object still held as a raw pointer rather than a handle,
        // so this is the case where that divergence would show: the context torn down first, with
        // a live stream that has not been disposed.
        var ctx = new PipeWireContext("pwnet-nl-stream", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(cts.Token);

        var output = new PipeWireAudioOutput(ctx, "pwnet_nl_stream")
        {
            FillSamples = buffer =>
            {
                buffer.Samples.Clear();
                return buffer.Samples.Length;
            },
        };
        output.Connect(
            options: new() { AutoConnect = false },
            cancellationToken: TestContext.CancellationToken
        );
        _ = await output.WaitForNodeIdAsync(cts.Token);

        await ctx.DisposeAsync();
        await output.DisposeAsync();

        Assert.IsTrue(
            await CanStillConnectAsync(cts.Token),
            "tearing the context down under a live stream left the process unusable"
        );
    }

    [TestMethod]
    public async Task ASnapshotOutlivingTheNativeObjectsItDescribes_IsStillReadable()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        // A snapshot is an immutable observation, not a handle. It must stay readable after every
        // native object it names has gone, because consumers hold them across changes by design.
        PipeWireGraphSnapshot held;
        uint nodeId;
        {
            var ctx = new PipeWireContext("pwnet-nl-outlive", ConsoleTestLoggerFactory.Instance);
            await ctx.StartAsync(cts.Token);
            var reg = new PipeWireRegistry(ctx);
            await reg.ReadyAsync(cts.Token);

            PipeWireNode node = await reg.CreateVirtualSinkAsync(
                "Outlive",
                new() { Name = "pwnet_nl_outlive" },
                cts.Token
            );
            nodeId = node.Id;
            held = await reg.WaitUntilAsync(g => g.GetPortsForNode(nodeId).Length == 4, cts.Token);

            await reg.DisposeAsync();
            await ctx.DisposeAsync();
        }

        Garbage.CollectAndFinalize();

        // Every query still answers from the retained arrays, with no native access at all.
        Assert.IsNotNull(held.GetNode(nodeId));
        Assert.HasCount(4, held.GetPortsForNode(nodeId));
        Assert.IsNotEmpty(held.Nodes);
        foreach (PipeWirePort port in held.GetPortsForNode(nodeId))
        {
            Assert.IsNotNull(held.GetPort(port.Id));
        }
    }

    [TestMethod]
    public async Task EveryGraphChangedNotification_SeesTheSnapshotItDescribes()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-nl-ordering",
            cts.Token
        );
        PipeWireRegistry reg = session.Registry;

        // The ordering the whole snapshot model rests on: publish, then notify. A handler that saw
        // Current still pointing at the previous graph would make every consumer race the registry.
        int violations = 0;
        int seen = 0;
        reg.GraphChanged += (_, snapshot) =>
        {
            Interlocked.Increment(ref seen);
            PipeWireGraphSnapshot current = reg.Current;

            // Current is either this snapshot or a newer one, never an older one.
            if (current.Version < snapshot.Version)
            {
                Interlocked.Increment(ref violations);
            }
        };

        PipeWireNode node = await reg.CreateVirtualSinkAsync(
            "Order",
            new() { Name = "pwnet_nl_order" },
            cts.Token
        );
        await reg.WaitUntilAsync(g => g.GetPortsForNode(node.Id).Length == 4, cts.Token);
        await reg.DestroyAsync(node.Id, cts.Token);
        await reg.WaitUntilAsync(g => g.GetNode(node.Id) is null, cts.Token);

        Assert.IsGreaterThan(
            0,
            Volatile.Read(ref seen),
            "no GraphChanged fired, so nothing was checked"
        );
        Assert.AreEqual(
            0,
            Volatile.Read(ref violations),
            "a handler observed Current older than the snapshot it was handed"
        );
    }

    [TestMethod]
    public async Task CreatingWhileTheInitialEnumerationIsStillArriving_Succeeds()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using var ctx = new PipeWireContext(
            "pwnet-nl-burst",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        // Deliberately no ReadyAsync first. Creation has to work while the
        // registry is still receiving the opening burst of globals, because that is when an
        // application starts and immediately publishes its own node.
        await using var reg = new PipeWireRegistry(ctx);

        Task<PipeWireNode> creation = reg.CreateVirtualSinkAsync(
            "Burst",
            new() { Name = "pwnet_nl_burst" },
            cts.Token
        );
        Task enumeration = reg.ReadyAsync(cts.Token);

        await Task.WhenAll(creation, enumeration);
        PipeWireNode node = await creation;

        // The object must be complete, not half-built by a snapshot published mid-burst.
        PipeWireNode? live = reg.Current.GetNode(node.Id);
        Assert.IsNotNull(live, "a node created during the burst is missing from the graph");
        Assert.AreEqual("pwnet_nl_burst", live.Name, "the node arrived without its properties");
        Assert.AreEqual("Audio/Sink", live.MediaClass);

        await reg.DestroyAsync(node.Id, cts.Token);
    }

    [TestMethod]
    public async Task CreatingBeforeTheRegistryHasSeenAnything_Succeeds()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using var ctx = new PipeWireContext(
            "pwnet-nl-immediate",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        // Create on the line after construction, before any global can have arrived.
        await using var reg = new PipeWireRegistry(ctx);
        PipeWireNode node = await reg.CreateVirtualSinkAsync(
            "Immediate",
            new() { Name = "pwnet_nl_immediate" },
            cts.Token
        );

        Assert.IsNotNull(
            reg.Current.GetNode(node.Id),
            "creation must not depend on enumeration having finished"
        );

        await reg.DestroyAsync(node.Id, cts.Token);
    }

    /// <summary>Opens a fresh connection and reads the graph, as evidence the process is healthy.</summary>
    private static async Task<bool> CanStillConnectAsync(CancellationToken ct)
    {
        await using GraphSession probeSession = await GraphSession.ConnectAsync(
            "pwnet-nl-probe",
            ct
        );
        PipeWireRegistry reg = probeSession.Registry;
        return reg.Current.Nodes.Length > 0;
    }

    /// <summary>Binds a control and returns only a weak reference to it.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining
    )]
    private static async Task<WeakReference> BindAndAbandonAsync(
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
        return new WeakReference(control);
    }

    private static int OpenFileDescriptors() => Directory.GetFiles("/proc/self/fd").Length;

    private static int ProcessThreads() => ReadStatus("Threads:");

    private static long ResidentBytes() => ReadStatus("VmRSS:") * 1024L;

    private static int ReadStatus(string key)
    {
        foreach (string line in File.ReadLines("/proc/self/status"))
        {
            if (!line.StartsWith(key, StringComparison.Ordinal))
            {
                continue;
            }

            ReadOnlySpan<char> rest = line.AsSpan(key.Length).Trim();
            int space = rest.IndexOf(' ');
            if (space > 0)
            {
                rest = rest[..space];
            }

            return int.Parse(rest, System.Globalization.CultureInfo.InvariantCulture);
        }

        return -1;
    }

    /// <summary>Creates a lingering node and drops every managed reference without disposing.</summary>
    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining
    )]
    private static async Task<uint> CreateLingeringAndAbandonAsync(CancellationToken ct)
    {
        var context = new PipeWireContext(
            "pwnet-linger-finalize",
            ConsoleTestLoggerFactory.Instance
        );
        await context.StartAsync(ct);

        var registry = new PipeWireRegistry(context);
        await registry.ReadyAsync(ct);

        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "LingerFinalize",
            new()
            {
                Name = string.Create(
                    CultureInfo.InvariantCulture,
                    $"pwnet_linger_fin_{Environment.ProcessId}_{Random.Shared.Next():x}"
                ),
                Lingers = true,
            },
            ct
        );

        // Nothing is disposed and nothing is returned but the id, so both objects are unreachable
        // the moment this returns.
        return node.Id;
    }

    private static async Task WaitForRemovedAsync(
        PipeWireRegistry registry,
        uint id,
        CancellationToken ct
    )
    {
        while (registry.Current.GetNode(id) is not null)
        {
            ct.ThrowIfCancellationRequested();
            await registry.ReadyAsync(ct);
        }
    }

    /// <summary>Creates owned proxies and drops every managed reference without disposing.</summary>
    private static async Task CreateAndAbandonAsync(CancellationToken ct)
    {
        var ctx = new PipeWireContext("pwnet-nl-abandoned", ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync(ct);
        var reg = new PipeWireRegistry(ctx);
        await reg.ReadyAsync(ct);

        for (int i = 0; i < 3; i++)
        {
            await reg.CreateVirtualSinkAsync(
                string.Create(CultureInfo.InvariantCulture, $"Abandoned {i}"),
                new() { Name = string.Create(CultureInfo.InvariantCulture, $"pwnet_nl_ab_{i}") },
                ct
            );
        }

        await ctx.DisposeAsync();
    }

    /// <summary>Re-reads the graph from a fresh connection to see whether a node survived.</summary>
    private static async Task<bool> ForeignNodeStillPresentAsync(
        string nodeName,
        CancellationToken ct
    )
    {
        await using GraphSession probeSession = await GraphSession.ConnectAsync(
            "pwnet-nl-foreign-probe",
            ct
        );
        PipeWireRegistry reg = probeSession.Registry;
        return reg.Current.Nodes.Any(n => n.Name == nodeName);
    }
}
