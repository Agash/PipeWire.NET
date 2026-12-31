#pragma warning disable VSTHRD100, CA1508 // An event handler returns nothing and records what it caught; the analysis does not see that the handler sets the variable.
#pragma warning disable MA0045 // What is tested is the blocking disposal, from inside a callback.
#pragma warning disable CA1031 // Whatever is thrown is what the test reports.
using System.Collections.Concurrent;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;

namespace PipeWire.NET.Tests;

/// <summary>
/// Lifecycle operations performed from inside the callbacks that report them.
/// </summary>
/// <remarks>
/// Handlers run on the loop thread. Anything they call that takes the loop lock succeeds, because
/// the lock is recursive, but anything that waits for the daemon to answer cannot: the thread that
/// would dispatch the answer is the one blocked waiting for it. That distinction is invisible from
/// the call site, so it is pinned here rather than left to be discovered in a host application.
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class ReentrancyTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(60);

    [TestMethod]
    public async Task ReadingAndBindingFromInsideAGraphCallback_Works()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-reentrant-read",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        var faults = new ConcurrentQueue<string>();
        int bound = 0;

        async void OnAdded(object? sender, PipeWireNode n)
        {
            try
            {
                // Reading the snapshot and binding both take the loop lock, which this thread
                // already holds. Recursive, so both are legal here.
                _ = registry.Current.GetNode(n.Id);
                _ = registry.Current.GetPortsForNode(n.Id);

                await using PipeWireNodeProxy control = await registry.BindAsync(n, cts.Token);
                Interlocked.Increment(ref bound);
            }
            catch (PipeWireException e) when (e.IsObjectGone)
            {
                // The node went away between the event and the bind. Not a fault.
            }
            catch (Exception ex)
            {
                faults.Enqueue($"{ex.GetType().Name}: {ex.Message}");
            }
        }

        registry.NodeAdded += OnAdded;
        try
        {
            for (int i = 0; i < 10; i++)
            {
                PipeWireNode node = await registry.CreateVirtualSinkAsync(
                    "Reentrant",
                    new() { Name = GraphSession.UniqueName("pwnet_reentrant") },
                    cts.Token
                );
                await registry.DestroyAsync(node.Id, cts.Token);
            }

            await registry.ReadyAsync(cts.Token);
        }
        finally
        {
            registry.NodeAdded -= OnAdded;
        }

        Assert.IsTrue(faults.IsEmpty, string.Join("; ", faults));
        Assert.IsGreaterThan(0, Volatile.Read(ref bound), "no callback ever bound a node");
    }

    [TestMethod]
    public async Task SubscribingAndUnsubscribingFromInsideAHandler_DoesNotDisturbTheOthers()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-reentrant-sub",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        // Mutating the invocation list while it is being invoked. A delegate is immutable, so
        // the in-flight invocation runs the list it started with; what must not happen is a
        // handler being skipped or the mutation throwing.
        int stable = 0;
        var faults = new ConcurrentQueue<string>();
        EventHandler<PipeWireNode>? transient = null;

        void Stable(object? sender, PipeWireNode e) => Interlocked.Increment(ref stable);

        void Mutating(object? sender, PipeWireNode e)
        {
            try
            {
                if (transient is null)
                {
                    transient = static (_, _) => { };
                    registry.NodeAdded += transient;
                }
                else
                {
                    registry.NodeAdded -= transient;
                    transient = null;
                }
            }
            catch (Exception ex)
            {
                faults.Enqueue($"{ex.GetType().Name}: {ex.Message}");
            }
        }

        registry.NodeAdded += Mutating;
        registry.NodeAdded += Stable;
        try
        {
            for (int i = 0; i < 10; i++)
            {
                PipeWireNode node = await registry.CreateVirtualSinkAsync(
                    "Mutate",
                    new() { Name = GraphSession.UniqueName("pwnet_mutate") },
                    cts.Token
                );
                await registry.DestroyAsync(node.Id, cts.Token);
            }

            await registry.ReadyAsync(cts.Token);
        }
        finally
        {
            registry.NodeAdded -= Stable;
            registry.NodeAdded -= Mutating;
            registry.NodeAdded -= transient;
        }

        Assert.IsTrue(faults.IsEmpty, string.Join("; ", faults));
        Assert.IsGreaterThan(
            0,
            Volatile.Read(ref stable),
            "the handler that never moved stopped being invoked"
        );
    }

    [TestMethod]
    public async Task AMetadataHandlerWritingBackToTheStore_DoesNotDeadlock()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession ctxSession = await GraphSession.ConnectAsync(
            "pwnet-reentrant-meta",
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
            string trigger = GraphSession.UniqueName("pwnet.reentrant.trigger");
            string echo = GraphSession.UniqueName("pwnet.reentrant.echo");
            var wrote = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var faults = new ConcurrentQueue<string>();

            void OnChanged(object? sender, PipeWireMetadataEntry e)
            {
                if (e.Key != trigger || e.Value is null)
                {
                    return;
                }

                // A write from inside the handler. It must not be awaited here: this is the
                // loop thread, and the round-trip it waits on is answered by this same thread.
                _ = Task.Run(
                    async () =>
                    {
                        try
                        {
                            await store.SetAsync(echo, "seen", cancellationToken: cts.Token);
                            wrote.TrySetResult();
                        }
                        catch (Exception ex)
                        {
                            faults.Enqueue($"{ex.GetType().Name}: {ex.Message}");
                        }
                    },
                    cts.Token
                );
            }

            store.EntryChanged += OnChanged;
            try
            {
                await store.SetAsync(trigger, "go", cancellationToken: cts.Token);
                await wrote.Task.WaitAsync(
                    TimeSpan.FromSeconds(20),
                    TimeProvider.System,
                    cts.Token
                );

                Assert.IsTrue(faults.IsEmpty, string.Join("; ", faults));
                Assert.AreEqual("seen", store.Get(echo));
            }
            finally
            {
                store.EntryChanged -= OnChanged;
                await store.SetAsync(
                    trigger,
                    value: null,
                    cancellationToken: CancellationToken.None
                );
                await store.SetAsync(echo, value: null, cancellationToken: CancellationToken.None);
            }
        }
    }

    [TestMethod]
    public async Task DisposingAControlFromInsideItsOwnCallback_TearsDownWithoutCrashing()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-reentrant-dispose",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;
        // Destroying a proxy on the loop thread can happen while the daemon dispatches through
        // that proxy's own listener, and the destroy frees the hook the dispatch is walking.
        var faults = new ConcurrentQueue<string>();

        for (int round = 0; round < 6; round++)
        {
            PipeWireNode node = await registry.CreateVirtualSinkAsync(
                "SelfDispose",
                new() { Name = GraphSession.UniqueName("pwnet_selfdispose") },
                cts.Token
            );

            PipeWireNodeProxy control = await registry.BindAsync(node, cts.Token);
            var attempted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );

            control.InfoChanged += (_, _) =>
            {
                try
                {
                    control.Dispose();
                    attempted.TrySetResult();
                }
                catch (Exception ex)
                {
                    faults.Enqueue($"{ex.GetType().Name}: {ex.Message}");
                    attempted.TrySetResult();
                }
            };

            await attempted.Task.WaitAsync(
                TimeSpan.FromSeconds(15),
                TimeProvider.System,
                cts.Token
            );

            // Disposing again from a normal thread must be a no-op, not a second teardown.
            await control.DisposeAsync();

            await registry.DestroyAsync(node.Id, cts.Token);
        }

        Assert.IsTrue(faults.IsEmpty, string.Join("; ", faults));

        // And the connection still works, which a corrupted listener list would not leave it.
        await registry.ReadyAsync(cts.Token);
        Assert.IsNotEmpty(registry.Current.Nodes);
    }

    [TestMethod]
    public async Task DisposingTheContextFromItsOwnCallback_SaysSoRatherThanHanging()
    {
        // pw_thread_loop_stop joins the loop thread. Asked for from inside a callback, that is the
        // thread waiting for itself: the process stops with nothing in the log to explain it, and
        // no timeout anywhere to break it. There is no correct way to satisfy the request, so the
        // only useful answer is a clear refusal. The wait below is the real assertion: if this ever
        // regresses to a join, the test times out instead of hanging the run for ever.
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);
        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-dispose-self",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry registry = session.Registry;

        var attempted = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        void OnAdded(object? sender, PipeWireNode e)
        {
            if (attempted.Task.IsCompleted)
            {
                return;
            }

            try
            {
                ctx.Dispose();
                attempted.TrySetResult(null);
            }
            catch (Exception ex)
            {
                attempted.TrySetResult(ex);
            }
        }

        registry.NodeAdded += OnAdded;
        try
        {
            PipeWireNode node = await registry.CreateVirtualSinkAsync(
                "DisposeSelf",
                new() { Name = GraphSession.UniqueName("pwnet_dispose_self") },
                cts.Token
            );

            Exception? thrown = await attempted.Task.WaitAsync(
                TimeSpan.FromSeconds(20),
                TimeProvider.System,
                cts.Token
            );

            Assert.IsInstanceOfType<InvalidOperationException>(
                thrown,
                "disposing from the loop thread has to be refused, not attempted"
            );
            Assert.Contains("its own loop", thrown.Message, StringComparison.Ordinal);

            // Refused, so the context is untouched and still works.
            await registry.ReadyAsync(cts.Token);
            Assert.IsNotNull(registry.Current.GetNode(node.Id));
            await registry.DestroyAsync(node.Id, cts.Token);
        }
        finally
        {
            registry.NodeAdded -= OnAdded;
            await registry.DisposeAsync();
            await ctx.DisposeAsync();
        }
    }
}
