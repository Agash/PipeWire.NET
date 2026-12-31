#pragma warning disable MSTEST0064, MSTEST0067, VSTHRD002, MA0045 // A held lock belongs to its thread, so these tests block where others await.
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>
/// The context's lifecycle protocol: admission order, one-shot scopes, start/dispose races.
/// </summary>
/// <remarks>
/// Start and lock scopes must take the lifecycle gate and native loop mutex in the same order.
/// Every test here joins its threads with a timeout and unblocks on failure, so a regression
/// fails the test rather than the run.
/// </remarks>
[TestClass]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class LifecycleLockTests : PipeWireTestBase
{
    private static readonly TimeSpan _joinBudget = TimeSpan.FromSeconds(15);

    [TestMethod]
    public async Task HoldingAScopeAcrossAnotherThreadsStart_CompletesBoth()
    {
        await using var ctx = new PipeWireContext("PipeWire.NET.Test.LifecycleStart");
        using var starterEntered = new ManualResetEventSlim(initialState: false);

        // Holds the native lock while a second thread starts the context, then re-locks on the
        // same thread.
        var holder = Task.Run(
            () =>
            {
                using (ctx.Lock())
                {
                    starterEntered.Set();
                    TestContext.CancellationToken.WaitHandle.WaitOne(
                        TimeSpan.FromMilliseconds(500)
                    );
                    using (ctx.Lock())
                    {
                        // The thread that has the lock gets it again.
                    }
                }
            },
            TestContext.CancellationToken
        );

        starterEntered.Wait(_joinBudget, TestContext.CancellationToken);
        var starter = Task.Run(
            () =>
            {
                Task t = ctx.StartAsync(TestContext.CancellationToken);
                t.GetAwaiter().GetResult();
            },
            TestContext.CancellationToken
        );

        await holder.WaitAsync(_joinBudget, TimeProvider.System, TestContext.CancellationToken);
        await starter.WaitAsync(_joinBudget, TimeProvider.System, TestContext.CancellationToken);
        await ctx.DisposeAsync();
    }

    [TestMethod]
    public async Task TwoConcurrentStarts_BothReportSuccess()
    {
        await using var ctx = new PipeWireContext("PipeWire.NET.Test.LifecycleRacingStarts");

        var first = Task.Run(
            () => ctx.StartAsync(TestContext.CancellationToken),
            TestContext.CancellationToken
        );
        var second = Task.Run(
            () => ctx.StartAsync(TestContext.CancellationToken),
            TestContext.CancellationToken
        );

        await first.WaitAsync(_joinBudget, TimeProvider.System, TestContext.CancellationToken);
        await second.WaitAsync(_joinBudget, TimeProvider.System, TestContext.CancellationToken);
        await ctx.DisposeAsync();
    }

    [TestMethod]
    public void DisposingWhileAScopeIsHeld_WaitsForTheScope()
    {
        using var ctx = new PipeWireContext("PipeWire.NET.Test.LifecycleDrain");
        using var cts = new CancellationTokenSource(_joinBudget, TimeProvider.System);
        ctx.StartAsync(cts.Token).GetAwaiter().GetResult();

        // A ref struct cannot cross an await, so this test blocks instead.
        Assert.IsTrue(ctx.TryLock(out PipeWireLoopLock scope));

        // Disposal must wait the scope out rather than tear the loop down under it. It runs on
        // its own thread because the wait is the behavior under test.
        var disposal = Task.Run(ctx.Dispose, TestContext.CancellationToken);
        TestContext.CancellationToken.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(300));
        Assert.IsFalse(disposal.IsCompleted, "disposal tore down while a scope was still held");

        scope.Dispose();
        Assert.IsTrue(
            disposal.Wait(_joinBudget, TestContext.CancellationToken),
            "disposal did not finish after its scope closed"
        );
    }

    [TestMethod]
    public async Task DisposingACopyAndTheOriginal_UnlocksExactlyOnce()
    {
        await using var ctx = new PipeWireContext("PipeWire.NET.Test.LifecycleCopy");
        using var cts = new CancellationTokenSource(_joinBudget, TimeProvider.System);
        await ctx.StartAsync(cts.Token);

        // Copies share one lease: both disposals together release exactly once. A double unlock
        // corrupts the native mutex, which surfaces as a hang or crash in later scopes - so the
        // proof is that the context keeps working afterwards and disposes cleanly.
        PipeWireLoopLock original = ctx.Lock();
        PipeWireLoopLock copy = original;
        copy.Dispose();
        original.Dispose();

        using (ctx.Lock())
        {
            // The thread that has the lock gets it again.
        }

        await ctx.DisposeAsync();
        Assert.IsTrue(ctx.IsDisposed);
    }

    [TestMethod]
    public async Task AbandonedStreamsAndFilters_FinalizeWithoutWaitingForABusyLoop()
    {
        // Stream and filter destroys are heavier (disconnect plus listener teardown).
        await using var ctx = new PipeWireContext("PipeWire.NET.Test.LifecycleReaperMedia");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60), TimeProvider.System);
        await ctx.StartAsync(cts.Token);

        List<WeakReference> abandoned = AbandonMedia(ctx);
        Garbage.Collect();

        Assert.IsTrue(ctx.TryLock(out PipeWireLoopLock scope));

        var finalize = Task.Run(GC.WaitForPendingFinalizers, TestContext.CancellationToken);
#pragma warning disable CA1849, VSTHRD103 // The loop lock is held here, and it belongs to this thread.
        bool done = finalize.Wait(TimeSpan.FromSeconds(30), TestContext.CancellationToken);
#pragma warning restore CA1849, VSTHRD103
        scope.Dispose();

        Assert.IsTrue(
            done,
            "finalizers never finished; abandoned handles are waiting on the held loop"
        );

        Garbage.CollectAndFinalize();
        foreach (WeakReference w in abandoned)
        {
            Assert.IsFalse(w.IsAlive, "an abandoned stream or filter was never collected");
        }

        await ctx.DisposeAsync();
        Assert.IsTrue(ctx.IsDisposed);
    }

    [TestMethod]
    public async Task LockingAfterDispose_RefusesInsteadOfLocking()
    {
        var ctx = new PipeWireContext("PipeWire.NET.Test.LifecycleAfterDispose");
        using var cts = new CancellationTokenSource(_joinBudget, TimeProvider.System);
        await ctx.StartAsync(cts.Token);
        await ctx.DisposeAsync();

        Assert.IsFalse(ctx.TryLock(out _));
        Assert.ThrowsExactly<ObjectDisposedException>(() => ctx.Lock());
        Assert.ThrowsExactly<ObjectDisposedException>(() =>
            ctx.StartAsync(TestContext.CancellationToken).GetAwaiter().GetResult()
        );
    }

    [TestMethod]
    public void ADisposedUnstartedContext_RefusesItsHandles()
    {
        // No daemon needed: construction alone takes no connection, and disposal tears down
        // nothing but the loop. Every handle accessor after that must refuse rather than hand
        // out a pointer from under teardown. Pointer accessors assert by hand: a lambda cannot
        // carry a native pointer.
        var ctx = new PipeWireContext("PipeWire.NET.Test.LifecycleHandles");
        ctx.Dispose();

        Assert.IsTrue(ctx.IsDisposed);
        Assert.IsFalse(ctx.TryLock(out _));
        Assert.ThrowsExactly<ObjectDisposedException>(() => ctx.Lock());
        Assert.IsTrue(ctx.LoopOwner.IsClosed);
        Assert.IsFalse(ctx.IsOnLoopThread);

        unsafe
        {
            try
            {
                _ = (nint)ctx.CoreHandle;
                Assert.Fail("CoreHandle must refuse");
            }
            catch (ObjectDisposedException) { }

            try
            {
                _ = (nint)ctx.ContextHandle;
                Assert.Fail("ContextHandle must refuse");
            }
            catch (ObjectDisposedException) { }

            try
            {
                _ = (nint)ctx.LoopHandle;
                Assert.Fail("LoopHandle must refuse");
            }
            catch (ObjectDisposedException) { }
        }
    }

    [TestMethod]
    public async Task AbandonedHandles_FinalizeWithoutWaitingForABusyLoop()
    {
        // The finalizer must never block on the loop mutex: abandoned proxy handles go to the
        // reaper, which waits off-thread.
        await using var ctx = new PipeWireContext("PipeWire.NET.Test.LifecycleReaper");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60), TimeProvider.System);
        await ctx.StartAsync(cts.Token);
        await using var registry = new PipeWireRegistry(ctx);
        await registry.ReadyAsync(cts.Token);

        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "ReaperSrc",
            new() { Name = "pwnet_reaper_src" },
            cts.Token
        );

        // Abandoned in a separate frame: values created inside this async method can stay rooted
        // by its state machine, which would make the collection below vacuous. Nothing here
        // outlives the call, so everything it made is collectable when it returns.
        List<WeakReference> abandoned = await AbandonBindingsAsync(registry, node.Id, cts.Token);

        // On a stack of its own: the frames that completed the bind still hold its result.
        await Task.Yield();

        // Queue the finalizers without running them: allocated but unreachable after this.
        Garbage.Collect();

        Assert.IsTrue(ctx.TryLock(out PipeWireLoopLock scope));

        long startedAt = TimeProvider.System.GetTimestamp();

        // Bounded so a failure fails the test instead of hanging the run.
        var finalize = Task.Run(GC.WaitForPendingFinalizers, TestContext.CancellationToken);
#pragma warning disable CA1849, VSTHRD103 // The loop lock is held here, and it belongs to this thread.
        bool done = finalize.Wait(TimeSpan.FromSeconds(30), TestContext.CancellationToken);
#pragma warning restore CA1849, VSTHRD103
        TimeSpan took = TimeProvider.System.GetElapsedTime(startedAt);

        scope.Dispose();

        Assert.IsTrue(
            done,
            "finalizers never finished; abandoned handles are waiting on the held loop"
        );
        Assert.IsLessThan(
            TimeSpan.FromSeconds(4),
            took,
            $"finalizers took {took} with the loop held; abandoned handles must not block on it"
        );

        // And they really did run: still-alive references mean the measurement above was vacuous.
        Garbage.CollectAndFinalize();
        foreach (WeakReference w in abandoned)
        {
            Assert.IsFalse(w.IsAlive, "an abandoned binding was never collected");
        }

        // The loop still works afterwards, and everything tears down cleanly.
        await registry.DestroyAsync(node.Id, cts.Token);
        await ctx.DisposeAsync();
        Assert.IsTrue(ctx.IsDisposed);
    }

    private static System.Collections.Generic.List<WeakReference> AbandonMedia(PipeWireContext ctx)
    {
        var abandoned = new List<WeakReference>();

        var output = new PipeWireAudioOutput(
            ctx,
            "PipeWire.NET.Test.Abandoned",
            sampleRate: 48000,
            channels: 2,
            format: PipeWire.NET.Media.AudioSampleFormat.F32Le
        );
        output.Connect(options: new() { AutoConnect = false });
        abandoned.Add(new WeakReference(output));

        var filter = new PipeWireFilter(ctx, "pwnet_abandoned_filter");
        abandoned.Add(new WeakReference(filter));

        return abandoned;
    }

    private static async Task<List<WeakReference>> AbandonBindingsAsync(
        PipeWireRegistry registry,
        uint nodeId,
        CancellationToken cancellationToken
    )
    {
        var abandoned = new List<WeakReference>();
        for (int i = 0; i < 8; i++)
        {
            // ! The graph held it when this was reached; without it the test fails here.
            abandoned.Add(
                new WeakReference(
                    await registry.BindAsync(registry.Current.GetNode(nodeId)!, cancellationToken)
                )
            );
        }

        return abandoned;
    }
}
