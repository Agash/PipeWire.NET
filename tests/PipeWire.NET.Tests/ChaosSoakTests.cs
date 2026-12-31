#pragma warning disable MA0045 // The files are in /proc, which answers from memory.
#pragma warning disable CA1031 // Whatever is thrown is what the test reports.
#pragma warning disable CA2025 // The tasks have ended before anything they use is disposed.
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// Several actors changing the same graph at once, with everything counted before and after.
/// </summary>
/// <remarks>
/// The rest of the suite drives one thing at a time and asserts what it did. Real sessions do not
/// look like that: a session manager is moving defaults while a patchbay relinks and a mixer writes
/// volumes, and the failures that only appear there are the ones nobody writes a targeted test for.
/// <para>
/// The accounting is the point as much as the survival. A leak on our side shows up as descriptors
/// or threads that never come back; a leak on the daemon's side shows up as objects that outlive
/// the client that made them, and no amount of counting inside this process can see that one. Both
/// are measured against a settled baseline, and the daemon's count comes from pw-dump rather than
/// from our own registry, so a projection that quietly forgets an object cannot hide the evidence.
/// </para>
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[TestCategory("Soak")]
[SupportedOSPlatform("linux")]
public sealed class ChaosSoakTests : PipeWireTestBase
{
    /// <summary>The name prefix every object this soak creates carries.</summary>
    /// <remarks>
    /// The daemon's side of the census counts only objects with this prefix, which is the whole
    /// difference between an assertion about this test and an assertion about the machine. The
    /// suite shares one session and other classes create and destroy nodes throughout, so a
    /// graph-wide count reads their work as this test's leak.
    /// </remarks>
    private const string SoakPrefix = "pwnet_soak";

    /// <summary>The client-name prefix the soak's own connections carry.</summary>
    private const string SoakClientPrefix = "pwnet-soak";

    /// <summary>
    /// How long an actor waits between operations.
    /// </summary>
    /// <remarks>
    /// Every node and link this test makes is a graph change the session manager has to process,
    /// and it does real policy work per object where the daemon only has to accept the request.
    /// Left to run flat out, the actors below outrun it: the daemon buffers the events it owes
    /// the session manager, that buffer reaches hundreds of megabytes, and the daemon then spends
    /// its main loop flushing it and starves every other client on the socket - including the
    /// pw-cli and pw-dump this test itself shells out to.
    /// <para>
    /// The point of the test is several actors changing one graph at once, which this preserves.
    /// Running unbounded does not test more concurrency, it just denies the session to everything
    /// else, so the pause is what keeps the result about the library.
    /// </para>
    /// </remarks>
    private static readonly TimeSpan _actorPause = TimeSpan.FromMilliseconds(25);

    private static readonly TimeSpan _budget = TimeSpan.FromMinutes(3);

    [TestMethod]
    [TestCategory("RequiresAudioRoute")]
    public async Task SeveralActorsChangingOneGraph_LeaveNothingBehindOnEitherSide()
    {
        PwTools.Require();

        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        // A settled baseline: connect and disconnect once first, so the daemon has already created
        // and reaped whatever a client of ours costs it. Counting from a cold session would charge
        // the soak for the first connection's permanent structures.
        {
            await using GraphSession warmSession = await GraphSession.ConnectAsync(
                "pwnet-soak-warm",
                cts.Token
            );
            PipeWireRegistry warmReg = warmSession.Registry;
            // Fail fast on a routeless session: the soak hammers the daemon faster than
            // such a session absorbs. Unlinked churn makes 1.0.5-era daemons silently
            // drop some creates mid-run, which the soak then (correctly) reports as faults.
            await SessionGates.RequireAudioRouteAsync(warmReg, cts.Token).ConfigureAwait(false);

            PipeWireNode warm = await warmReg.CreateVirtualSinkAsync(
                "Warm",
                new() { Name = GraphSession.UniqueName("pwnet_soak_warm") },
                cts.Token
            );
            await warmReg.DestroyAsync(warm.Id, cts.Token);
        }

        await SettleAsync(cts.Token);
        Census before = await SettledCensusAsync(cts.Token);
        HashSet<string> socketsBefore = SocketInodes();

        var faults = new ConcurrentQueue<string>();
        var created = new ConcurrentBag<ulong>();

        {
            await using GraphSession ctxASession = await GraphSession.ConnectAsync(
                "pwnet-soak-a",
                cts.Token
            );
            PipeWireRegistry a = ctxASession.Registry;
            await using GraphSession ctxBSession = await GraphSession.ConnectAsync(
                "pwnet-soak-b",
                cts.Token
            );
            PipeWireRegistry b = ctxBSession.Registry;
            using var timer = new CancellationTokenSource(
                TimeSpan.FromSeconds(45),
                TimeProvider.System
            );
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(
                cts.Token,
                timer.Token
            );

            var maker = Task.Run(
                () => MakeAndBreakAsync(a, created, faults, stop.Token),
                CancellationToken.None
            );
            var inspector = Task.Run(
                () => InspectAsync(b, faults, stop.Token),
                CancellationToken.None
            );
            var linker = Task.Run(
                () => LinkAndUnlinkAsync(a, faults, stop.Token),
                CancellationToken.None
            );
            var external = Task.Run(
                () => ExternalToolsAsync(b, faults, stop.Token),
                CancellationToken.None
            );

            await Task.WhenAll(maker, inspector, linker, external);

            Assert.IsTrue(
                faults.IsEmpty,
                $"{faults.Count} actor faults, first: {(faults.TryPeek(out string? f) ? f : string.Empty)}"
            );

            // Everything this test made, gone, so the census compares like with like. One barrier
            // for the batch - and only for what is still alive: the maker destroys as it goes, so
            // nearly all of them are already dead, and re-sending destroys for the rest would
            // flood the daemon with refusals.
            //
            // Matched on serial and destroyed by the id that carries it. An id collected here is
            // very likely to have been handed to something else by now, and destroying on that
            // alone reaches into another test's graph; a serial cannot be confused that way, which
            // is why the name check this used to need is gone.
            var createdSerials = new HashSet<ulong>(created);
            var live = new HashSet<uint>();
            foreach (PipeWireNode n in a.Current.Nodes)
            {
                if (n.Serial is { } serial && createdSerials.Contains(serial))
                {
                    live.Add(n.Id);
                }
            }

            await Task.WhenAll(live.Select(id => a.DestroyAsync(id, cts.Token)));

            await a.ReadyAsync(cts.Token);
            Assert.IsNotEmpty(
                a.Current.Nodes,
                "the graph is empty, so the session did not survive"
            );
            await b.ReadyAsync(cts.Token);
        }

        await SettleAsync(cts.Token);

        // Closing a socket is not instant from this side either: the contexts have gone, but the
        // descriptors they held can still be on their way out while the daemon already reports the
        // client gone. Waiting for the count to come back down distinguishes that from a leak,
        // where it never does, rather than reading whichever moment the census happened to land on.
        Census after = await SettledCensusAsync(cts.Token);

        TestContext.WriteLine($"soak before: {before}");
        TestContext.WriteLine($"soak after:  {after}");

        // Our side. Descriptors and threads must come back; the managed heap is allowed to grow,
        // because the allocator keeps what it has taken and a fixed ceiling would be a flake.
        Assert.IsLessThanOrEqualTo(
            before.Fds,
            after.Fds,
            string.Create(
                CultureInfo.InvariantCulture,
                $"sockets, pipes and event descriptors grew {before.Fds} -> {after.Fds} and stayed up: "
            )
                + DescribeGrowth(before.FdTargets, after.FdTargets)
                + ". New sockets: "
                + DescribeSockets(socketsBefore, SocketInodes())
        );
        Assert.IsLessThanOrEqualTo(
            before.Threads,
            after.Threads,
            string.Create(
                CultureInfo.InvariantCulture,
                $"PipeWire loop threads grew {before.Threads} -> {after.Threads}, so a loop was left running"
            )
        );

        // The daemon's side, which nothing inside this process can see. Both contexts are gone, so
        // every object and client we accounted for should have gone with them. Counted by name, so
        // this is about what the soak left behind rather than about what the rest of the suite
        // happened to be doing at the same moment.
        Assert.IsLessThanOrEqualTo(
            before.Clients,
            after.Clients,
            $"the daemon still holds {SoakClientPrefix} clients from this run: "
                + string.Create(
                    CultureInfo.InvariantCulture,
                    $"{before.Clients} -> {after.Clients}"
                )
        );
        Assert.IsLessThanOrEqualTo(
            before.Nodes,
            after.Nodes,
            string.Create(
                CultureInfo.InvariantCulture,
                $"the daemon still holds {SoakPrefix} nodes from this run: {before.Nodes} -> {after.Nodes}"
            )
        );
        Assert.IsLessThanOrEqualTo(
            before.Links,
            after.Links,
            string.Create(
                CultureInfo.InvariantCulture,
                $"the daemon still holds {SoakPrefix} links from this run: {before.Links} -> {after.Links}"
            )
        );
    }

    /// <summary>Descriptors that could represent something this library failed to release.</summary>
    /// <remarks>
    /// <para>
    /// Not every descriptor. The runtime opens assemblies lazily, so a long test that reaches more
    /// of the BCL than its baseline did ends with a dozen more files open and never closes them:
    /// counting those measures JIT warm-up and calls it a leak.
    /// </para>
    /// <para>
    /// What a context actually holds is a unix socket to the daemon and an eventfd for the loop's
    /// wakeup, so those are what is counted. Pipes, epolls and non-unix sockets are deliberately
    /// not: the thread pool and any child process another class in the suite started open them
    /// between the two censuses, and there is nothing in the count to say whose they are. The
    /// breakdown is still printed on failure, so a genuinely leaked child pipe is visible without
    /// being asserted on.
    /// </para>
    /// </remarks>
    private static int LeakableDescriptors(Dictionary<string, int> targets) =>
        targets.Where(kv => kv.Key is "unix-socket" or "eventfd").Sum(kv => kv.Value);

    /// <summary>What each open descriptor points at, counted by target.</summary>
    /// <remarks>
    /// A number alone says a descriptor leaked and nothing about which, and the answer decides
    /// whether it is the library or the harness: a socket to the daemon is ours, a pipe is a child
    /// process nobody waited on. Reading the link can fail for a descriptor that closes underneath
    /// the walk, which is normal and not worth reporting.
    /// </remarks>
    private static Dictionary<string, int> DescriptorTargets()
    {
        var targets = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (string entry in Directory.GetFiles("/proc/self/fd"))
        {
            string target;
            try
            {
                target = File.ResolveLinkTarget(entry, returnFinalTarget: false)?.Name
                    ?? "(unresolved)";
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            // A PipeWire connection is a unix socket, so those are separated from the rest. The
            // runtime opens sockets of its own for name resolution and the like, and one of those
            // arriving partway through a soak read as a leaked connection to the daemon.
            if (target.StartsWith("socket:", StringComparison.Ordinal))
            {
                target = IsUnixSocket(target) ? "unix-socket" : "other-socket";
            }
            else
            {
                // Anonymous inodes carry a number that differs every time; the kind is the useful
                // part.
                int colon = target.IndexOf(':', StringComparison.Ordinal);
                if (colon > 0)
                {
                    target = target[..colon];
                }
            }

            targets[target] = targets.GetValueOrDefault(target) + 1;
        }

        return targets;
    }

    /// <summary>True when a socket descriptor is a unix socket, which is what the daemon speaks.</summary>
    /// <remarks>
    /// Read fresh each time rather than cached: the table changes as connections come and go, and a
    /// stale copy would classify a new socket by an old snapshot.
    /// </remarks>
    private static bool IsUnixSocket(string target)
    {
        string inode = target["socket:[".Length..].TrimEnd(']');

        try
        {
            foreach (string line in File.ReadLines("/proc/net/unix"))
            {
                foreach (string field in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (field == inode)
                    {
                        return true;
                    }
                }
            }
        }
        catch (IOException)
        {
            // Unreadable here means nothing can be classified, and treating everything as ours
            // would report a leak on every run. Better to count none than to count wrongly.
        }

        return false;
    }

    /// <summary>The exact socket inodes open now, so a leak can be named rather than counted.</summary>
    /// <remarks>
    /// A count says one socket did not come back. Which one decides whether it is a connection to
    /// the daemon, something the runtime opened for itself, or a child process's end that this
    /// process happens to hold. /proc/net/unix maps the inode to a path when there is one.
    /// </remarks>
    private static HashSet<string> SocketInodes()
    {
        var inodes = new HashSet<string>(StringComparer.Ordinal);

        foreach (string entry in Directory.GetFiles("/proc/self/fd"))
        {
            string target;
            try
            {
                target = File.ResolveLinkTarget(entry, returnFinalTarget: false)?.Name ?? "";
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            if (target.StartsWith("socket:", StringComparison.Ordinal))
            {
                inodes.Add(target);
            }
        }

        return inodes;
    }

    private static string DescribeSockets(HashSet<string> before, HashSet<string> after)
    {
        string[] added = [.. after.Except(before)];
        if (added.Length == 0)
        {
            return "no new sockets";
        }

        var described = new List<string>();
        string[] unix = File.Exists("/proc/net/unix") ? File.ReadAllLines("/proc/net/unix") : [];

        foreach (string socket in added)
        {
            string inode = socket["socket:[".Length..].TrimEnd(']');
            string? line = Array.Find(unix, l =>
                l.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(f => f == inode)
            );

            described.Add(
                line is null ? $"{socket} (not a unix socket)" : $"{socket} -> {line.Trim()}"
            );
        }

        return string.Join("; ", described);
    }

    private static string DescribeGrowth(
        Dictionary<string, int> before,
        Dictionary<string, int> after
    )
    {
        IEnumerable<string> grown = after
            .Where(kv => kv.Value > before.GetValueOrDefault(kv.Key))
            .OrderByDescending(kv => kv.Value - before.GetValueOrDefault(kv.Key))
            .Select(kv =>
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{kv.Key} +{kv.Value - before.GetValueOrDefault(kv.Key)}"
                )
            );

        return string.Join(", ", grown);
    }

    /// <summary>Threads belonging to a PipeWire loop, by name.</summary>
    /// <remarks>
    /// Not the process total. Four concurrent actors make the thread pool grow, and it does not
    /// give those threads back promptly, so counting every thread measures the pool's high-water
    /// mark and calls it a stranded loop. PipeWire names its own threads, so the ones that matter
    /// can be counted directly: a loop that was never stopped is a thread that is still named.
    /// </remarks>
    private static int LoopThreads()
    {
        int count = 0;

        foreach (string task in Directory.GetDirectories("/proc/self/task"))
        {
            string name;
            try
            {
                name = File.ReadAllText(Path.Combine(task, "comm")).Trim();
            }
            catch (IOException)
            {
                continue;
            } // exited between the listing and the read
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            if (
                name.StartsWith("pw-", StringComparison.Ordinal)
                || name.Contains("pipewire", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("pwnet-", StringComparison.Ordinal)
            )
            {
                count++;
            }
        }

        return count;
    }

    private static bool IsOurs(PwDump.Entry entry, string key, string prefix) =>
        entry.Prop(key) is { } name && name.StartsWith(prefix, StringComparison.Ordinal);

    private static async Task<Census> TakeCensusAsync(CancellationToken ct)
    {
        Garbage.CollectAndFinalize();

        PwDump dump = await PwDump.CaptureAsync(ct);

        // One walk, used for both the count and the diagnostic. Two walks disagree, and then the
        // number says one thing while the breakdown under it says another.
        Dictionary<string, int> targets = DescriptorTargets();

        // A link carries no name of its own, so it is counted by the node at either end of it
        // belonging to this test.
        var ourNodes = dump.OfKind("Node")
            .Where(e => IsOurs(e, "node.name", SoakPrefix))
            .Select(e => e.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .ToHashSet(StringComparer.Ordinal);

        return new Census(
            LeakableDescriptors(targets),
            LoopThreads(),
            GC.GetTotalMemory(forceFullCollection: true),
            ourNodes.Count,
            dump.OfKind("Link")
                .Count(e =>
                    (e.Prop("link.output.node") is { } o && ourNodes.Contains(o))
                    || (e.Prop("link.input.node") is { } i && ourNodes.Contains(i))
                ),
            dump.OfKind("Client").Count(e => IsOurs(e, "application.name", SoakClientPrefix)),
            targets
        );
    }

    /// <summary>Takes a census once this process's own descriptor count has stopped moving.</summary>
    /// <remarks>
    /// Closing a socket is not instant, and the daemon reaps its side before we release ours. A
    /// census taken straight after a disconnect therefore reads one lower than the steady state,
    /// and comparing that against a settled figure later reports a leak of exactly the sockets that
    /// had not finished closing when the baseline was taken. Both ends of the comparison have to be
    /// settled or neither is meaningful.
    /// </remarks>
    private static async Task<Census> SettledCensusAsync(CancellationToken ct)
    {
        Census census = await TakeCensusAsync(ct);

        for (int attempt = 0; attempt < 40; attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, ct);

            Census next = await TakeCensusAsync(ct);
            if (next.Fds == census.Fds && next.Threads == census.Threads)
            {
                return next;
            }

            census = next;
        }

        return census;
    }

    /// <summary>Waits until the daemon's own object counts stop moving.</summary>
    /// <remarks>
    /// A census taken while the session manager is still reaping reads as a leak. Rather than a
    /// fixed delay, which is both too long here and too short on a loaded runner, this waits for
    /// two consecutive dumps to agree.
    /// </remarks>
    private static async Task SettleAsync(CancellationToken ct)
    {
        (int Nodes, int Links, int Clients) previous = (-1, -1, -1);

        for (int attempt = 0; attempt < 40; attempt++)
        {
            PwDump dump = await PwDump.CaptureAsync(ct);
            (int, int, int) now = (
                dump.OfKind("Node").Count(),
                dump.OfKind("Link").Count(),
                dump.OfKind("Client").Count()
            );

            if (now == previous)
            {
                return;
            }

            previous = now;
            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, ct);
        }
    }

    private static async Task MakeAndBreakAsync(
        PipeWireRegistry registry,
        ConcurrentBag<ulong> created,
        ConcurrentQueue<string> faults,
        CancellationToken ct
    )
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_actorPause, TimeProvider.System, ct);

                // No media.class: these are made and unmade continuously, and presenting each one
                // to the session manager as a routable sink is what fills its event queue with
                // activations it can never finish.
                PipeWireNode node = await registry.CreateVirtualSinkAsync(
                    "Soak",
                    new()
                    {
                        Name = GraphSession.UniqueName("pwnet_soak"),
                        Properties = new Dictionary<string, string> { ["media.class"] = "" },
                    },
                    ct
                );
                if (node.Serial is { } serial)
                {
                    created.Add(serial);
                }

                // ENOENT anywhere in here is the object having gone already, and under a soak
                // against a live session manager that is legitimate: WirePlumber destroys nodes
                // it cannot activate, and a virtual node it has decided against is reaped whenever
                // it gets around to it, including between the bind above and the writes below.
                // Narrowed to that code deliberately - a refusal (EACCES) or a protocol error is
                // still a fault, and swallowing every PipeWireException here would hide both.
                // The id is already in `created`, so the cleanup accounting is unaffected.
                try
                {
                    await using PipeWireNodeProxy control = await registry.BindAsync(node, ct);
                    for (int i = 0; i < 5 && !ct.IsCancellationRequested; i++)
                    {
                        await control.SetVolumeAsync(0.1f * (i + 1), ct);
                    }
                }
                catch (PipeWireException e) when (e.IsObjectGone)
                {
                    // Reaped between the create and the bind, or while its volume was being set.
                }

                // ENOENT is the object having gone already (see above); the destroy below keeps
                // its own tolerance rather than sharing the block's, because a create that never
                // finished binding must still be withdrawn.
                try
                {
                    await registry.DestroyAsync(node.Id, ct);
                }
                catch (PipeWireException e) when (e.IsObjectGone) { }
            }
        }
        catch (OperationCanceledException)
        { /* the soak's own clock */
        }
        catch (Exception ex)
        {
            faults.Enqueue($"maker: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static async Task InspectAsync(
        PipeWireRegistry registry,
        ConcurrentQueue<string> faults,
        CancellationToken ct
    )
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_actorPause, TimeProvider.System, ct);

                PipeWireGraphSnapshot graph = registry.Current;

                foreach (PipeWireNode node in graph.Nodes.Take(6))
                {
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    try
                    {
                        await using PipeWireNodeProxy control = await registry.BindAsync(node, ct);
                        _ = await control.GetVolumeAsync(ct);
                    }
                    catch (PipeWireException)
                    { /* it went away between the snapshot and the bind, or the daemon refused */
                    }
                }

                await registry.ReadyAsync(ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            faults.Enqueue($"inspector: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static async Task LinkAndUnlinkAsync(
        PipeWireRegistry registry,
        ConcurrentQueue<string> faults,
        CancellationToken ct
    )
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_actorPause, TimeProvider.System, ct);

                PipeWireGraphSnapshot graph = registry.Current;

                // Pairs that can negotiate, between two of the soak's own nodes. Arbitrary ports
                // from the whole graph mostly cannot (on a desktop the first pair was MIDI into
                // audio), so each attempt was a refusal the daemon logs as an error: hundreds per
                // run, burying any real one, and reaching into the machine's own devices.
                HashSet<uint> ours =
                [
                    .. graph
                        .Nodes.Where(n =>
                            n.Name?.StartsWith(SoakPrefix, StringComparison.Ordinal) == true
                        )
                        .Select(n => n.Id),
                ];

                PipeWirePort? output = graph.Ports.FirstOrDefault(p =>
                    p.Direction == SpaDirection.Output
                    && ours.Contains(p.NodeId)
                    && p.DspFormat is not null
                );
                PipeWirePort? input = output is null
                    ? null
                    : graph.Ports.FirstOrDefault(p =>
                        p.Direction == SpaDirection.Input
                        && ours.Contains(p.NodeId)
                        && p.NodeId != output.NodeId
                        && string.Equals(p.DspFormat, output.DspFormat, StringComparison.Ordinal)
                    );

                if (output is null || input is null)
                {
                    await registry.ReadyAsync(ct);
                    continue;
                }

                try
                {
                    PipeWireLink link = await registry.CreateLinkAsync(
                        output,
                        input,
                        cancellationToken: ct
                    );
                    await registry.DestroyAsync(link.Id, ct);
                }
                catch (PipeWireException)
                {
                    // One end destroyed between the snapshot and the link: the maker is unmaking
                    // these nodes continuously, and WirePlumber reaps some on its own.
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            faults.Enqueue($"linker: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static async Task ExternalToolsAsync(
        PipeWireRegistry registry,
        ConcurrentQueue<string> faults,
        CancellationToken ct
    )
    {
        try
        {
            // The test-level gate already required an audio route, so the session manager
            // links these loopback processes and they earn ports to exercise.
            while (!ct.IsCancellationRequested)
            {
                // Processes that are not us, changing the same graph. This is what makes the soak
                // more than four threads sharing one library.
                await using (
                    PwTools.Loopback loop = await PwTools.StartLoopbackAsync(
                        GraphSession.UniqueName("pwnet_soak_lb"),
                        ct
                    )
                )
                {
                    await registry.ReadyAsync(ct);
                }

                List<(uint Link, uint Output, uint Input)> links = await PwTools.ListLinksAsync(ct);
                Assert.IsNotNull(links);

                await registry.ReadyAsync(ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (AssertInconclusiveException)
        { /* a tool is missing; the other actors carry the soak */
        }
        catch (Exception ex)
        {
            faults.Enqueue($"external: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private readonly record struct Census(
        int Fds,
        int Threads,
        long Heap,
        int Nodes,
        int Links,
        int Clients,
        Dictionary<string, int> FdTargets
    )
    {
        public override string ToString() =>
            $"leakable-fds={Fds} loop-threads={Threads} heap={Heap / 1024}KB nodes={Nodes} links={Links} clients={Clients}";
    }
}
