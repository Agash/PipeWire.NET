using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;

namespace PipeWire.NET.Tests;

/// <summary>
/// Adversarial tests: hostile input, churn, concurrency and teardown races. These exist to break the
/// graph layer, not to demonstrate it working.
/// </summary>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class GraphStressTests : PipeWireTestBase
{
    /// <summary>
    /// How long to wait between creating an object and creating the next one.
    /// </summary>
    /// <remarks>
    /// The session manager binds every new object and calls methods on it to activate and link it.
    /// Destroying one immediately means those calls land on an object the daemon has already
    /// dropped, which it answers with ENOENT "unknown resource". Enough of those and WirePlumber
    /// ends up with its core socket removed from its event loop: still running, no longer reading,
    /// and new clients then wait forever for permissions it never grants. Leak accounting is what
    /// these tests are for, and it does not need the churn to be unbounded to be honest.
    /// </remarks>
    private static readonly TimeSpan _churnPause = TimeSpan.FromMilliseconds(25);

    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(60);

    [TestMethod]
    [DataRow(200)]
    [DataRow(4096)]
    [DataRow(64 * 1024)]
    public async Task ALongDescription_IsAcceptedRatherThanHittingOurOwnBuffer(int length)
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync("pwnet-long", cts.Token);
        PipeWireRegistry registry = session.Registry;
        // spa_dict_item is a pair of const char* with no length limit, so the library must not
        // impose one of its own.
        string huge = new('x', length);

        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            huge,
            new() { Name = string.Create(CultureInfo.InvariantCulture, $"pwnet_long_{length}") },
            cts.Token
        );

        Assert.IsNotNull(registry.Current.GetNode(node.Id));
        Assert.IsNotNull(node.Description);
        Assert.AreEqual(
            length,
            node.Description.Length,
            "the description must survive the round-trip intact"
        );
    }

    [TestMethod]
    public async Task AMultiByteDescription_IsMeasuredInBytesNotChars()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync("pwnet-utf8", cts.Token);
        PipeWireRegistry registry = session.Registry;
        // Four bytes per char, so a char-based size estimate would under-reserve by 4x.
        string emoji = string.Concat(Enumerable.Repeat("🔊", 300));

        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            emoji,
            new() { Name = "pwnet_utf8" },
            cts.Token
        );
        Assert.AreEqual(emoji, node.Description);
    }

    [TestMethod]
    public async Task RepeatedCreateAndDestroy_LeaksNeitherDescriptorsNorMemory()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession contextSession = await GraphSession.ConnectAsync(
            "pwnet-churn",
            cts.Token
        );
        PipeWireRegistry registry = contextSession.Registry;
        // Warm up so first-call allocations are not counted as growth.
        for (int i = 0; i < 5; i++)
        {
            PipeWireNode warm = await registry.CreateVirtualSinkAsync(
                string.Create(CultureInfo.InvariantCulture, $"W{i}"),
                new() { Name = string.Create(CultureInfo.InvariantCulture, $"pwnet_w{i}") },
                cts.Token
            );
            await registry.DestroyAsync(warm.Id, cts.Token);
            await registry.WaitUntilAsync(g => g.GetNode(warm.Id) is null, cts.Token);
        }

        Garbage.CollectAndFinalize();

        int fdsBefore = OpenFileDescriptors();
        string[] targetsBefore = OpenDescriptorTargets();
        long heapBefore = GC.GetTotalMemory(forceFullCollection: true);

        const int Iterations = 60;
        for (int i = 0; i < Iterations; i++)
        {
            // No media.class: see the storm test. A node that lives for a few milliseconds
            // has no business being offered to the session manager as something to route to.
            PipeWireNode node = await registry.CreateVirtualSinkAsync(
                string.Create(CultureInfo.InvariantCulture, $"Churn {i}"),
                new()
                {
                    Name = string.Create(CultureInfo.InvariantCulture, $"pwnet_churn_{i}"),
                    Properties = new Dictionary<string, string> { ["media.class"] = "" },
                },
                cts.Token
            );
            await registry.DestroyAsync(node.Id, cts.Token);
            await registry.WaitUntilAsync(g => g.GetNode(node.Id) is null, cts.Token);
            await Task.Delay(_churnPause, TimeProvider.System, cts.Token);
        }

        Garbage.CollectAndFinalize();

        int fdsAfter = OpenFileDescriptors();
        long heapAfter = GC.GetTotalMemory(forceFullCollection: true);

        TestContext.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"churn x{Iterations}: fds {fdsBefore} -> {fdsAfter}, heap {heapBefore} -> {heapAfter}"
            )
        );

        if (fdsAfter > fdsBefore + 2)
        {
            // Named, not just counted. Which descriptors survived says whether this is a
            // buffer memfd the daemon sent, a socket for a connection that was not closed, or
            // an eventfd from a loop that outlived its object.
            var before = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string t in targetsBefore)
            {
                before[t] = before.GetValueOrDefault(t) + 1;
            }

            var after = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string t in OpenDescriptorTargets())
            {
                after[t] = after.GetValueOrDefault(t) + 1;
            }

            foreach ((string target, int count) in after)
            {
                int was = before.GetValueOrDefault(target);
                if (count > was)
                {
                    TestContext.WriteLine(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"fd-leak: {target} {was} -> {count}"
                        )
                    );
                }
            }
        }

        Assert.IsLessThanOrEqualTo(
            fdsBefore + 2,
            fdsAfter,
            string.Create(
                CultureInfo.InvariantCulture,
                $"file descriptors grew {fdsBefore} -> {fdsAfter} over {Iterations} create/destroy cycles"
            )
        );

        // Each cycle allocating even 1KB that never returns would show as >60KB here.
        Assert.IsLessThan(
            512 * 1024,
            heapAfter - heapBefore,
            string.Create(
                CultureInfo.InvariantCulture,
                $"managed heap grew {heapAfter - heapBefore} bytes over {Iterations} cycles"
            )
        );
    }

    [TestMethod]
    public async Task ConcurrentCreates_AllSucceedAndAllReachTheGraph()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-parallel",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        const int Degree = 12;
        Task<PipeWireNode>[] creates =
        [
            .. Enumerable
                .Range(0, Degree)
                .Select(i =>
                    Task.Run(
                        () =>
                            registry.CreateVirtualSinkAsync(
                                string.Create(CultureInfo.InvariantCulture, $"P{i}"),
                                new()
                                {
                                    Name = string.Create(
                                        CultureInfo.InvariantCulture,
                                        $"pwnet_par_{i}"
                                    ),
                                },
                                cts.Token
                            ),
                        cts.Token
                    )
                ),
        ];

        PipeWireNode[] nodes = await Task.WhenAll(creates);

        Assert.HasCount(
            Degree,
            nodes.Select(n => n.Id).Distinct(),
            "concurrent creations must not collide on an id"
        );

        PipeWireGraphSnapshot graph = registry.Current;
        foreach (PipeWireNode node in nodes)
        {
            Assert.IsNotNull(graph.GetNode(node.Id), $"node {node.Id} never reached the graph");
        }
    }

    [TestMethod]
    public async Task DisposingWhileCreationsAreInFlight_DoesNotCrash()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-teardown",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        Task<PipeWireNode>[] creates =
        [
            .. Enumerable
                .Range(0, 8)
                .Select(i =>
                    registry.CreateVirtualSinkAsync(
                        string.Create(CultureInfo.InvariantCulture, $"T{i}"),
                        new()
                        {
                            Name = string.Create(CultureInfo.InvariantCulture, $"pwnet_tear_{i}"),
                        },
                        cts.Token
                    )
                ),
        ];

        // Tear down underneath them. Whatever each task does, the process must survive: an
        // ObjectDisposedException or a completed node are both fine, an abort is not.
        await registry.DisposeAsync();

        // Every task must settle promptly. A generous but finite bound is the point: disposal
        // has to fail whatever is waiting on a global that will now never arrive, otherwise a
        // caller passing CancellationToken.None waits forever. Bounding it here is what turns
        // that hang into a failure instead of a slow pass.
        int completed = 0;
        var refusals = new List<string>();
        Task<PipeWireNode[]> settle = Task.WhenAll(creates);
        Task finished = await Task.WhenAny(
            settle,
            Task.Delay(TimeSpan.FromSeconds(10), TimeProvider.System, cts.Token)
        );

        Assert.AreSame(
            settle,
            finished,
            "creations in flight did not settle within 10s of disposal; disposal is not failing them"
        );

        // Naming the acceptable failures rather than catching a broad set.
        foreach (Task<PipeWireNode> create in creates)
        {
            try
            {
                PipeWireNode node = await create;
                Assert.AreNotEqual(0u, node.Id, "a completed creation must yield a real node");
                completed++;
            }
            catch (ObjectDisposedException)
            {
                refusals.Add(nameof(ObjectDisposedException));
            }
            catch (OperationCanceledException)
            {
                refusals.Add(nameof(OperationCanceledException));
            }
        }

        Assert.AreEqual(
            creates.Length,
            completed + refusals.Count,
            "every in-flight creation must settle one way or the other"
        );
        Assert.IsNotEmpty(
            refusals,
            string.Create(
                CultureInfo.InvariantCulture,
                $"disposal under load refused nothing; all {completed} creations beat it, so the "
            ) + "race this test exists for was never exercised"
        );
    }

    [TestMethod]
    public async Task DisposingWithNoCancellationToken_StillReleasesInFlightCreations()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-notoken",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        // CancellationToken.None is the case with no escape hatch: if disposal does not fail
        // the waiters, nothing ever will.
        Task<PipeWireNode>[] creates =
        [
            .. Enumerable
                .Range(0, 6)
                .Select(i =>
                    registry.CreateVirtualSinkAsync(
                        string.Create(CultureInfo.InvariantCulture, $"N{i}"),
                        new()
                        {
                            Name = string.Create(CultureInfo.InvariantCulture, $"pwnet_notok_{i}"),
                        },
                        CancellationToken.None
                    )
                ),
        ];

        await registry.DisposeAsync();

        Task settle = Task.WhenAll(creates);
        Task finished = await Task.WhenAny(
            settle,
            Task.Delay(TimeSpan.FromSeconds(10), TimeProvider.System, cts.Token)
        );
        Assert.AreSame(
            settle,
            finished,
            "with no token, only disposal can release an in-flight creation - and it did not"
        );

        // Classify every outcome. Swallowing them lets an unexpected failure, or a task that
        // resolved to nonsense after disposal, pass as success.
        var outcomes = new List<string>();
        foreach (Task<PipeWireNode> create in creates)
        {
            try
            {
                PipeWireNode node = await create;
                Assert.AreNotEqual(0u, node.Id, "a completed creation must yield a real node");
                outcomes.Add("created");
            }
            catch (ObjectDisposedException)
            {
                outcomes.Add("disposed");
            }
            catch (OperationCanceledException)
            {
                outcomes.Add("cancelled");
            }
        }

        Assert.HasCount(creates.Length, outcomes);
        Assert.Contains(
            "disposed",
            outcomes,
            "with no token, disposal is the only thing that can release these; it released none. "
                + $"outcomes: [{string.Join(", ", outcomes)}]"
        );
    }

    [TestMethod]
    public async Task CancellingMidCreation_LeavesNothingBehind()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-cancel",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        int fdsBefore = OpenFileDescriptors();
        int cancelled = 0,
            created = 0;

        for (int i = 0; i < 25; i++)
        {
            // Cancel after a delay short enough to land inside the round-trip most of the time.
            using var tight = new CancellationTokenSource(
                TimeSpan.FromMilliseconds(i % 5),
                TimeProvider.System
            );
            try
            {
                PipeWireNode node = await registry.CreateVirtualSinkAsync(
                    string.Create(CultureInfo.InvariantCulture, $"C{i}"),
                    new() { Name = string.Create(CultureInfo.InvariantCulture, $"pwnet_cx_{i}") },
                    tight.Token
                );
                created++;
                await registry.DestroyAsync(node.Id, cts.Token);
            }
            catch (OperationCanceledException)
            {
                cancelled++;
            }
        }

        // Without this the test degrades silently into a plain create/remove loop whenever the
        // cancellations all lose the race, and then proves nothing about the cancelled path.
        Assert.IsGreaterThan(
            0,
            cancelled,
            string.Create(
                CultureInfo.InvariantCulture,
                $"no creation was actually cancelled ({created} completed); the test exercised nothing"
            )
        );

        Garbage.CollectAndFinalize();

        int fdsAfter = OpenFileDescriptors();
        TestContext.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"cancel churn: fds {fdsBefore} -> {fdsAfter}"
            )
        );
        Assert.IsLessThanOrEqualTo(
            fdsBefore + 2,
            fdsAfter,
            string.Create(
                CultureInfo.InvariantCulture,
                $"cancelled creations leaked descriptors: {fdsBefore} -> {fdsAfter}"
            )
        );
    }

    [TestMethod]
    public async Task ManyWatchersSubscribingAndLeaving_DoNotAccumulate()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-watchers",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        long heapBefore = GC.GetTotalMemory(forceFullCollection: true);

        for (int i = 0; i < 200; i++)
        {
            using var stop = new CancellationTokenSource();
            await foreach (PipeWireGraphSnapshot _ in registry.WatchAsync(stop.Token))
            {
                break; // take the priming snapshot and abandon the stream
            }
        }

        long heapAfter = GC.GetTotalMemory(forceFullCollection: true);
        TestContext.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"watchers: heap {heapBefore} -> {heapAfter}"
            )
        );

        // A handler left subscribed per iteration would retain its channel and grow steadily.
        Assert.IsLessThan(
            512 * 1024,
            heapAfter - heapBefore,
            string.Create(
                CultureInfo.InvariantCulture,
                $"abandoned watchers retained {heapAfter - heapBefore} bytes"
            )
        );
    }

    [TestMethod]
    public async Task ASnapshotHeldAcrossHeavyChurn_StaysInternallyConsistent()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-consistency",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode a = await registry.CreateVirtualSinkAsync(
            "CA",
            new() { Name = "pwnet_ca" },
            cts.Token
        );
        PipeWireGraphSnapshot held = await registry.WaitUntilAsync(
            g => g.GetPortsForNode(a.Id).Length == 4,
            cts.Token
        );

        int portsAtCapture = held.Ports.Length;

        for (int i = 0; i < 15; i++)
        {
            PipeWireNode churn = await registry.CreateVirtualSinkAsync(
                string.Create(CultureInfo.InvariantCulture, $"CC{i}"),
                new() { Name = string.Create(CultureInfo.InvariantCulture, $"pwnet_cc_{i}") },
                cts.Token
            );
            await registry.DestroyAsync(churn.Id, cts.Token);
        }

        Assert.HasCount(portsAtCapture, held.Ports, "a held snapshot must not change");

        foreach (PipeWirePort port in held.Ports)
        {
            Assert.IsNotNull(
                held.GetPort(port.Id),
                $"port {port.Id} is in Ports but not the index"
            );
        }

        foreach (PipeWireLink link in held.Links)
        {
            Assert.Contains(link, held.GetOutputLinksForPort(link.OutputPortId));
            Assert.Contains(link, held.GetInputLinksForPort(link.InputPortId));
        }
    }

    [TestMethod]
    public async Task RemovingAnIdThatNeverExisted_IsReportedAsAFailure()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-bogus",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        await Assert.ThrowsAsync<PipeWireException>(() =>
            registry.DestroyAsync(999_999, cts.Token)
        );
    }

    [TestMethod]
    public async Task RemovingAnObjectTwice_IsRefusedRatherThanFatal()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-double",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "DD",
            new() { Name = "pwnet_dd" },
            cts.Token
        );

        ulong? serial = node.Serial;
        await registry.DestroyAsync(node.Id, cts.Token);

        // Waiting for the *node* to go is not enough: the daemon reuses a freed id immediately
        // and for any kind of object, so a port or a link can be holding it while GetNode still
        // answers null. Destroying it then would destroy a stranger and report success, which
        // is exactly how this test failed under a full run. Nothing at all may hold the id.
        await registry.WaitUntilAsync(g => !g.Objects.Any(o => o.Id == node.Id), cts.Token);

        // And it is the object we made that went, not one that inherited its id: serials are
        // monotonic and never reused, so this cannot be satisfied by a recycled id.
        Assert.IsFalse(
            registry.Current.Objects.Any(o => o.Serial == serial),
            "the object we destroyed is still in the graph under its own serial"
        );

        // The id is gone from the daemon, so the second destroy must be *reported* as refused.
        // destroy_global returns SPA_ASYNC_BIT | seq for both outcomes, so an implementation
        // that inspects the return value alone silently reports success here.
        await Assert.ThrowsAsync<PipeWireException>(() =>
            registry.DestroyAsync(node.Id, cts.Token)
        );
    }

    /// <summary>Open file descriptors for this process; the cheapest leak detector on Linux.</summary>
    /// <summary>
    /// Descriptors that could plausibly be ours: sockets, memfds, eventfds, pipes.
    /// </summary>
    /// <remarks>
    /// Counting every descriptor counts the runtime too. The CLR maps assemblies lazily, so the
    /// first test to touch one adds two descriptors that have nothing to do with the graph, and a
    /// leak check with a tolerance small enough to be useful then fails on whichever test happened
    /// to trigger the load. What PipeWire hands a client is a socket, a memfd for buffer memory, or
    /// an eventfd, so those are what this counts; a mapped file never is.
    /// </remarks>
    private static int OpenFileDescriptors()
    {
        int ours = 0;
        foreach (
            string entry in Directory.GetFileSystemEntries(
                string.Create(CultureInfo.InvariantCulture, $"/proc/{Environment.ProcessId}/fd")
            )
        )
        {
            string? target;
            try
            {
                // Racing a descriptor being closed is not a failure: it is one fewer to count.
                target = File.ResolveLinkTarget(entry, returnFinalTarget: false)?.FullName;
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            if (target is null)
            {
                continue;
            }

            if (
                target.StartsWith("socket:", StringComparison.Ordinal)
                || target.StartsWith("pipe:", StringComparison.Ordinal)
                || target.StartsWith("anon_inode:", StringComparison.Ordinal)
                || target.Contains("memfd:", StringComparison.Ordinal)
            )
            {
                ours++;
            }
        }

        return ours;
    }

    /// <summary>What every open descriptor points at, for telling a leak's kind from its count.</summary>
    /// <remarks>
    /// A count says something was retained; the targets say what. Reading the link can race a
    /// descriptor being closed underneath us, which is not an error worth failing a test over.
    /// </remarks>
    private static string[] OpenDescriptorTargets()
    {
        var seen = new List<string>();
        foreach (
            string entry in Directory.GetFileSystemEntries(
                string.Create(CultureInfo.InvariantCulture, $"/proc/{Environment.ProcessId}/fd")
            )
        )
        {
            try
            {
                string? target = File.ResolveLinkTarget(entry, returnFinalTarget: false)?.FullName;
                seen.Add(target ?? entry);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return [.. seen];
    }
}
