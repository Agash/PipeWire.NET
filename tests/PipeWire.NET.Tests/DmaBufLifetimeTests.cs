#pragma warning disable MSTEST0058 // What the machine lacks shows only as this exception.
#pragma warning disable SA1300 // The C functions keep their own names.
#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>
/// What a DMA-BUF session leaves behind, and how its buffer pool behaves while it runs.
/// </summary>
/// <remarks>
/// A working round trip says frames arrive. It says nothing about whether the descriptors backing
/// them come back, and a descriptor leak on this path is the expensive kind: each one pins GPU
/// memory, the process hits its limit after a few hundred reconnects, and nothing before that point
/// looks wrong. The buffer pool is the other half. Indexes are handed out by the daemon, reused as
/// buffers cycle, and reissued from zero after a reconnect, so an allocator that assumes they only
/// grow corrupts whichever buffer it kept under the old meaning.
/// </remarks>
[TestClass]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[TestCategory("RequiresGpu")]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class DmaBufLifetimeTests : PipeWireTestBase
{
    private const int Width = 320;
    private const int Height = 240;
    private const int PoolCap = 8;

    [TestMethod]
    public async Task ADmaBufSessionTornDown_ReturnsEveryDescriptorItTook()
    {
        var gbm = GbmAllocator.OpenOrSkip();
        var buffers = new List<GbmAllocator.Buffer>();

        try
        {
            // One session first, so the descriptors the runtime and the driver open once are not
            // counted against the session that follows.
            _ = await RunSessionAsync(gbm, buffers, "pwnet-dmabuf-warm");

            Garbage.CollectAndFinalize();

            int before = OpenDescriptors();

            for (int round = 0; round < 3; round++)
            {
                _ = await RunSessionAsync(
                    gbm,
                    buffers,
                    string.Create(CultureInfo.InvariantCulture, $"pwnet-dmabuf-fd-{round}")
                );
            }

            Garbage.CollectAndFinalize();

            int after = OpenDescriptors();

            TestContext.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"three dmabuf sessions: fds {before} -> {after}"
                )
            );

            // The buffers themselves are owned by this test and deliberately still alive, so what
            // is being measured is whether the streams gave back what they imported.
            Assert.IsLessThanOrEqualTo(
                before + 2,
                after,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"three connect/teardown cycles left {after - before} descriptors behind"
                )
            );
        }
        finally
        {
            foreach (GbmAllocator.Buffer b in buffers)
            {
                b.Dispose();
            }

            gbm.Dispose();
        }
    }

    [TestMethod]
    public async Task ABufferPool_ReusesItsIndexesRatherThanGrowing()
    {
        var gbm = GbmAllocator.OpenOrSkip();
        var buffers = new List<GbmAllocator.Buffer>();

        try
        {
            (int frames, int dmaBufFrames, IReadOnlyList<int> indexes) = await RunSessionAsync(
                gbm,
                buffers,
                "pwnet-dmabuf-pool"
            );

            if (dmaBufFrames == 0)
            {
                Assert.Inconclusive(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"no dmabuf frames arrived ({frames} total), so the pool never cycled."
                    )
                );
            }

            Assert.IsNotEmpty(indexes, "no buffer was ever allocated");

            // The daemon asks for a bounded set and reuses it. An index beyond the pool means it
            // kept asking for new ones, which is the shape a leak takes on this path.
            int highest = indexes.Max();
            Assert.IsLessThan(
                PoolCap,
                highest,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"the daemon asked for buffer index {highest}, beyond the pool of {PoolCap}"
                )
            );

            // And far more frames than buffers, which is what proves the buffers are being cycled
            // rather than one being used per frame.
            Assert.IsGreaterThan(
                indexes.Count,
                dmaBufFrames,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{dmaBufFrames} frames from {indexes.Count} allocations, so nothing was reused"
                )
            );

            TestContext.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"pool: {indexes.Count} allocations, highest index {highest}, {dmaBufFrames} dmabuf frames"
                )
            );
        }
        finally
        {
            foreach (GbmAllocator.Buffer b in buffers)
            {
                b.Dispose();
            }

            gbm.Dispose();
        }
    }

    [TestMethod]
    public async Task ABufferRemovedWhileTheApplicationHoldsItsFd_LeavesThatFdUsable()
    {
        // The ownership question, which the round trip does not ask. A consumer that imports a
        // plane into a GPU keeps the descriptor for as long as the texture lives, and that can
        // outlast the buffer being removed from the pool or the stream being torn down. If teardown
        // closed a descriptor the application still holds, the next use of that texture reads freed
        // memory, and the crash lands nowhere near the cause.
        var gbm = GbmAllocator.OpenOrSkip();
        var buffers = new List<GbmAllocator.Buffer>();
        var held = new List<int>();

        try
        {
            (_, int dmaBufFrames, IReadOnlyList<int> indexes) = await RunSessionAsync(
                gbm,
                buffers,
                "pwnet-dmabuf-hold"
            );

            if (dmaBufFrames == 0 || indexes.Count == 0)
            {
                Assert.Inconclusive("no dmabuf frames arrived, so no descriptor was ever shared.");
            }

            // Duplicated while the session was alive is what an importing consumer effectively does.
            // The session above has now been torn down around them.
            foreach (GbmAllocator.Buffer buffer in buffers)
            {
                int duplicate = Duplicate((int)buffer.Fd);
                if (duplicate >= 0)
                {
                    held.Add(duplicate);
                }
            }

            Assert.IsNotEmpty(held, "no descriptor could be duplicated, so nothing was tested");

            // Still usable after the stream that published them is gone: fstat succeeds on a live
            // descriptor and fails with EBADF on a closed one, which is exactly the distinction.
            foreach (int duplicate in held)
            {
                Assert.AreEqual(
                    0,
                    FStatSucceeds(duplicate) ? 0 : 1,
                    $"descriptor {duplicate} was closed underneath a holder that still had it"
                );
            }

            // And the originals too: teardown must not have closed what the allocator owns.
            foreach (GbmAllocator.Buffer buffer in buffers)
            {
                Assert.IsTrue(
                    FStatSucceeds((int)buffer.Fd),
                    "the stream closed a descriptor the allocator owns"
                );
            }
        }
        finally
        {
            foreach (int duplicate in held)
            {
                Close(duplicate);
            }

            foreach (GbmAllocator.Buffer b in buffers)
            {
                b.Dispose();
            }

            gbm.Dispose();
        }
    }

    [TestMethod]
    public async Task BufferIndexesAfterAReconnect_StartAgainRatherThanContinuing()
    {
        // The index is the producer's, handed out per pool buffer and recycled when one is removed.
        // Two separate producer instances is what this measures; one instance renegotiating is
        // ARenegotiatingProducer_KeepsItsPoolBoundedAndBalanced below. What this pins is that a
        // fresh producer starts from zero and stays inside the pool, so an allocator keying a GPU
        // surface by index cannot carry one session's surface into the next.
        var gbm = GbmAllocator.OpenOrSkip();
        var buffers = new List<GbmAllocator.Buffer>();

        try
        {
            (_, int firstDmaBuf, IReadOnlyList<int> first) = await RunSessionAsync(
                gbm,
                buffers,
                "pwnet-dmabuf-reconnect-a"
            );

            (_, int secondDmaBuf, IReadOnlyList<int> second) = await RunSessionAsync(
                gbm,
                buffers,
                "pwnet-dmabuf-reconnect-b"
            );

            if (firstDmaBuf == 0 || secondDmaBuf == 0)
            {
                Assert.Inconclusive(
                    "a session produced no dmabuf frames, so there is nothing to compare."
                );
            }

            Assert.IsTrue(first.Count > 0 && second.Count > 0, "a session allocated nothing");

            Assert.AreEqual(
                0,
                second.Min(),
                "the second session's indexes did not start again from zero"
            );
            Assert.IsLessThan(
                PoolCap,
                second.Max(),
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"the second session asked for index {second.Max()}, beyond the pool"
                )
            );
        }
        finally
        {
            foreach (GbmAllocator.Buffer b in buffers)
            {
                b.Dispose();
            }

            gbm.Dispose();
        }
    }

    /// <summary>
    /// One producer, renegotiated again and again while it keeps running, keeps its pool bounded
    /// and every buffer it backed is released exactly once.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The renegotiation is upstream's own. When a port loses its last link,
    /// <c>pw_impl_port_release_mix</c> clears its format (impl-port.c), and for a stream that is
    /// <c>clear_buffers</c>: every buffer removed. The next consumer negotiates a format and a pool
    /// from scratch, <c>impl_port_use_buffers</c> adding them again. So a consumer connecting and
    /// going away, round after round, is the same producer instance renegotiating each time.
    /// </para>
    /// <para>
    /// That is the path the free-index stack and the plane-layout table exist for. Both are touched
    /// by add_buffer and remove_buffer, which upstream emits from inside one node method on the main
    /// loop, and read lock-free by the process callback. A stack that leaked an index would grow the
    /// pool past the consumer's allocation within a few rounds; one that handed an index out twice
    /// would back two live buffers with one GPU surface, and the release count would not match.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task ARenegotiatingProducer_KeepsItsPoolBoundedAndBalanced()
    {
        const int Rounds = 6;
        var gbm = GbmAllocator.OpenOrSkip();
        var buffers = new List<GbmAllocator.Buffer>();
        const ulong Modifier = GbmAllocator.LinearModifier;

        object gate = new();
        var live = new HashSet<int>();
        var violations = new List<string>();
        int allocations = 0,
            releases = 0,
            highest = -1;

        try
        {
            await using var ctx = new PipeWireContext(
                "pwnet-dmabuf-churn",
                ConsoleTestLoggerFactory.Instance
            );
            await ctx.StartAsync(TestContext.CancellationToken);

            await using var output = new PipeWireVideoOutput(
                ctx,
                "pwnet-dmabuf-churn-src",
                Width,
                Height,
                [PixelFormat.Bgra],
                30
            );

            var outputMemory = new TestAllocator(request =>
            {
                if (request.BufferIndex >= PoolCap)
                {
                    return null;
                }

                lock (gate)
                {
                    if (!live.Add(request.BufferIndex))
                    {
                        violations.Add(
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"request.BufferIndex {request.BufferIndex} handed out while still live"
                            )
                        );
                    }

                    allocations++;
                    highest = Math.Max(highest, request.BufferIndex);
                }

                while (buffers.Count <= request.BufferIndex)
                {
                    buffers.Add(gbm.CreateBgra(Width, Height));
                }

                GbmAllocator.Buffer b = buffers[request.BufferIndex];
                return new DmaBufAllocation([
                    new VideoPlane((int)b.Fd, b.Offset, b.Stride, b.Size),
                ]);
            });

            using var released = new SemaphoreSlim(0);
            outputMemory.Released = index =>
            {
                lock (gate)
                {
                    if (!live.Remove(index))
                    {
                        violations.Add(
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"index {index} released without being live"
                            )
                        );
                    }

                    releases++;
                }

                released.Release();
            };

            output.FillDmaBuf = _ => true;
            output.ConnectDmaBufWithoutDevice(
                outputMemory,
                [Modifier],
                cancellationToken: TestContext.CancellationToken
            );

            uint nodeId = await output.WaitForNodeIdAsync(TestContext.CancellationToken);

            for (int round = 0; round < Rounds; round++)
            {
                var dmaBufFrames = new Tally();

                await using (
                    var capture = new PipeWireVideoCapture(
                        ctx,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"pwnet-dmabuf-churn-sink-{round}"
                        )
                    )
                )
                {
                    capture.FrameReady += (_, frame) =>
                    {
                        if (frame.BufferType == PipeWireBufferType.DmaBuf)
                        {
                            dmaBufFrames.Increment();
                        }
                    };

                    capture.Connect(
                        PipeWireTarget.Id(nodeId),
                        new() { PreferredFormats = [PixelFormat.Bgra], Modifiers = [Modifier] },
                        TestContext.CancellationToken
                    );

                    _ = await dmaBufFrames
                        .AtLeast(10)
                        .Within(TimeSpan.FromMilliseconds(5000), CancellationToken.None);
                }

                if (round == 0 && dmaBufFrames.Value == 0)
                {
                    Assert.Inconclusive(
                        "the first round produced no dmabuf frames, so there is no pool to churn."
                    );
                }

                Assert.IsGreaterThanOrEqualTo(
                    10,
                    dmaBufFrames.Value,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"round {round}: only {dmaBufFrames} dmabuf frames after the producer was renegotiated"
                    )
                );

                // The consumer is gone, so its link is, and upstream clears the producer's format
                // and every buffer with it. Waiting for that is the proof the round renegotiated.
                using (
                    var limit = new CancellationTokenSource(
                        TimeSpan.FromSeconds(5),
                        TimeProvider.System
                    )
                )
                {
                    while (true)
                    {
                        lock (gate)
                        {
                            if (live.Count == 0)
                            {
                                break;
                            }
                        }

                        try
                        {
                            await released.WaitAsync(limit.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            // Out of time: the assertion below names what is still live.
                            break;
                        }
                    }
                }

                lock (gate)
                {
                    Assert.IsEmpty(
                        live,
                        $"round {round}: buffers {string.Join(",", live)} were never released after the consumer left"
                    );
                }
            }

            lock (gate)
            {
                TestContext.WriteLine(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"churn: {Rounds} rounds, {allocations} allocations, {releases} releases, highest index {highest}"
                    )
                );

                Assert.IsEmpty(violations, string.Join("; ", violations));
                Assert.AreEqual(allocations, releases, "allocations and releases do not balance");
                Assert.IsGreaterThanOrEqualTo(
                    Rounds,
                    allocations,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{allocations} allocations over {Rounds} rounds, so the pool was not rebuilt each round"
                    )
                );
                Assert.IsLessThan(
                    PoolCap,
                    highest,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"index {highest} after {Rounds} renegotiations, so freed indexes were not reused"
                    )
                );
            }
        }
        finally
        {
            foreach (GbmAllocator.Buffer b in buffers)
            {
                b.Dispose();
            }

            gbm.Dispose();
        }
    }

    /// <summary>An allocator that misbehaves leaves the pool unbacked rather than half-backed.</summary>
    /// <remarks>
    /// <para>
    /// The allocator is the application's, so every wrong answer it can give is an input this
    /// library has to survive: declining, backing fewer planes than the format needs, handing back
    /// a descriptor that is not one, and throwing. None of these is a library bug, and all of them
    /// reach a consumer as a deep EINVAL inside its importer if the buffer is published anyway.
    /// </para>
    /// <para>
    /// Every-block-or-none is the rule being pinned: a partially backed buffer leaves a tail
    /// <c>spa_data</c> with no fd, which is exactly the shape that fails far from its cause. The
    /// index going back on the free list is the other half, so a refused buffer is retried rather
    /// than burned.
    /// </para>
    /// </remarks>
    [TestMethod]
    [DataRow("declines", 0)]
    [DataRow("backs too few planes", -1)]
    [DataRow("hands back a bad descriptor", -2)]
    [DataRow("throws", -3)]
    public async Task AnAllocatorThatMisbehaves_LeavesTheBufferUnbacked(string how, int mode)
    {
        using var gbm = GbmAllocator.OpenOrSkip();
        var buffers = new List<GbmAllocator.Buffer>();

        try
        {
            const ulong Modifier = GbmAllocator.LinearModifier;
            int calls = 0,
                framesSeen = 0;

            await using var ctx = new PipeWireContext(
                string.Create(CultureInfo.InvariantCulture, $"pwnet-badalloc-{mode}"),
                ConsoleTestLoggerFactory.Instance
            );
            await ctx.StartAsync(TestContext.CancellationToken);

            await using var output = new PipeWireVideoOutput(
                ctx,
                string.Create(CultureInfo.InvariantCulture, $"pwnet-badalloc-src-{mode}"),
                Width,
                Height,
                [PixelFormat.Bgra],
                30
            );

            var outputMemory = new TestAllocator(request =>
            {
                Interlocked.Increment(ref calls);

                switch (mode)
                {
                    case 0:
                        return null;

                    case -3:
                        throw new InvalidOperationException($"an allocator that {how}");

                    case -2:
                        return new DmaBufAllocation([
                            new VideoPlane(-1, 0, Width * 4, Width * 4 * Height),
                        ]);

                    default:
                        // A real plane too many for the format.
                        while (buffers.Count <= request.BufferIndex)
                        {
                            buffers.Add(gbm.CreateBgra(Width, Height));
                        }

                        GbmAllocator.Buffer b = buffers[request.BufferIndex];
                        var plane = new VideoPlane((int)b.Fd, b.Offset, b.Stride, b.Size);
                        return new DmaBufAllocation([plane, plane]);
                }
            });

            output.FillDmaBuf = _ => true;
            output.ConnectDmaBufWithoutDevice(
                outputMemory,
                [Modifier],
                cancellationToken: TestContext.CancellationToken
            );

            uint nodeId = await output
                .WaitForNodeIdAsync(TestContext.CancellationToken)
                .WaitAsync(
                    TimeSpan.FromSeconds(10),
                    TimeProvider.System,
                    TestContext.CancellationToken
                )
                .OrFail("the producer was never given a node id");

            await using var capture = new PipeWireVideoCapture(
                ctx,
                string.Create(CultureInfo.InvariantCulture, $"pwnet-badalloc-sink-{mode}")
            );
            capture.FrameReady += (_, _) => Interlocked.Increment(ref framesSeen);
            capture.Connect(
                PipeWireTarget.Id(nodeId),
                new() { PreferredFormats = [PixelFormat.Bgra], Modifiers = [Modifier] },
                TestContext.CancellationToken
            );

            // An absence is asserted below: nothing may be published, which only a window shows.
            await Task.Delay(
                TimeSpan.FromSeconds(3),
                TimeProvider.System,
                TestContext.CancellationToken
            );

            Assert.AreNotEqual(
                0,
                Volatile.Read(ref calls),
                "the daemon never asked for a buffer, so nothing was actually exercised"
            );

            Assert.AreEqual(
                0,
                Volatile.Read(ref framesSeen),
                $"a producer whose allocator {how} published a frame anyway"
            );

            // The stream is still the library's to talk to: a refused pool is not a torn-down one.
            Assert.IsNotNull(output.NodeId, "the producer fell out of the graph");

            // Declining is an answer and throwing is a fault, and the two are told apart rather
            // than both going quiet: an allocator with a bug in it should be visible to its host.
            if (mode == -3)
            {
                Assert.IsNotNull(
                    output.LastProcessError,
                    "an allocator that threw was contained but never reported"
                );
            }
            else
            {
                Assert.IsNull(
                    output.LastProcessError,
                    "an allocator that refused cleanly was recorded as a fault"
                );
            }
        }
        finally
        {
            foreach (GbmAllocator.Buffer b in buffers)
            {
                b.Dispose();
            }
        }
    }

    private static int OpenDescriptors() => Directory.GetFiles("/proc/self/fd").Length;

    /// <summary>One producer and consumer pair, run to a frame count and then torn down.</summary>
    private static async Task<(
        int Frames,
        int DmaBufFrames,
        IReadOnlyList<int> Indexes
    )> RunSessionAsync(GbmAllocator gbm, List<GbmAllocator.Buffer> buffers, string name)
    {
        const ulong Modifier = GbmAllocator.LinearModifier;
        var indexes = new ConcurrentQueue<int>();
        bool streaming = false;
        int frames = 0;
        var dmaBufFrames = new Tally();

        await using var ctx = new PipeWireContext(name, ConsoleTestLoggerFactory.Instance);
        await ctx.StartAsync();

        await using var output = new PipeWireVideoOutput(
            ctx,
            $"{name}-src",
            Width,
            Height,
            [PixelFormat.Bgra],
            30
        );

        var outputMemory = new TestAllocator(request =>
        {
            indexes.Enqueue(request.BufferIndex);

            // The daemon chooses the request.BufferIndex. An allocator that grew an array per request.BufferIndex rather than
            // reusing one would be the leak this is looking for, so the cap is enforced here and
            // the assertions below check it was never approached from the other side.
            if (request.BufferIndex >= PoolCap)
            {
                return null;
            }

            while (buffers.Count <= request.BufferIndex)
            {
                buffers.Add(gbm.CreateBgra(Width, Height));
            }

            GbmAllocator.Buffer b = buffers[request.BufferIndex];
            return new DmaBufAllocation([new VideoPlane((int)b.Fd, b.Offset, b.Stride, b.Size)]);
        });

        output.FillDmaBuf = _ => true;
        output.StateChanged += (_, s) => streaming = s.Current == PipeWireStreamState.Streaming;
        output.ConnectDmaBufWithoutDevice(outputMemory, [Modifier]);

        uint nodeId = await output
            .WaitForNodeIdAsync()
            .WaitAsync(TimeSpan.FromSeconds(10), TimeProvider.System)
            .OrFail("the producer was never given a node id");

        await using var capture = new PipeWireVideoCapture(ctx, $"{name}-sink");
        capture.FrameReady += (_, frame) =>
        {
            Interlocked.Increment(ref frames);
            if (frame.BufferType == PipeWireBufferType.DmaBuf)
            {
                dmaBufFrames.Increment();
            }
        };

        capture.Connect(
            PipeWireTarget.Id(nodeId),
            new() { PreferredFormats = [PixelFormat.Bgra], Modifiers = [Modifier] }
        );

        // Not driven from here. This node is not the graph's driver, and pw_stream_trigger_process
        // on a node that is not one reaches the real driver as RequestProcess, which an audio
        // adapter refuses - once per call, logged as an error. The consumer drives the graph.
        // Streamed until the pool has turned over several times.
        _ = await dmaBufFrames
            .AtLeast(4 * PoolCap)
            .Within(TimeSpan.FromSeconds(5), CancellationToken.None);

        return (Volatile.Read(ref frames), dmaBufFrames.Value, [.. indexes]);
    }

    private static int Duplicate(int fd)
    {
        unsafe
        {
            return dup(fd);
        }
    }

    private static void Close(int fd)
    {
        unsafe
        {
            _ = close(fd);
        }
    }

    /// <summary>True when a descriptor is still open.</summary>
    /// <remarks>
    /// fstat is the cheapest question that distinguishes a live descriptor from a closed one:
    /// EBADF means closed, anything else means it is still there.
    /// </remarks>
    private static bool FStatSucceeds(int fd)
    {
        Span<byte> statbuf = stackalloc byte[512];
        unsafe
        {
            fixed (byte* p = statbuf)
            {
                return fstat(fd, p) == 0;
            }
        }
    }

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern unsafe int dup(int fd);

    [System.Runtime.InteropServices.DllImport("libc")]
    private static extern unsafe int close(int fd);

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern unsafe int fstat(int fd, byte* buf);
}
