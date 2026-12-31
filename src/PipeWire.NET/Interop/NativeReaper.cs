using System.Collections.Concurrent;

namespace PipeWire.NET.Interop;

/// <summary>
/// Off-thread teardown for natively owned handles the finalizer reclaims.
/// </summary>
/// <remarks>
/// <para>
/// Destroying a proxy, stream, core, context or loop needs the PipeWire loop mutex, and taking
/// it can block behind a busy loop. From deterministic disposal that wait is correct; from the
/// finalizer thread it stalls every finalizer behind one abandoned handle. The finalizer therefore
/// never destroys: it hands the whole release to this single background thread and returns, and
/// the reaper waits whatever the loop needs.
/// </para>
/// <para>
/// A loop is destroyed only after the objects bound to it have drained. That wait must never hold
/// the only worker hostage: a loop item whose objects are still queued is parked, and the worker
/// keeps draining; the release that brings the loop's count to zero puts the parked item back on the
/// queue. Abandonment is finite - every dropped handle enqueues exactly once - so a parked loop item
/// always runs. Counts only fall on the worker, so parking needs no lock.
/// Finalizer order is still arbitrary, so the guards inside every release stay load-bearing: an
/// object whose loop already went skips its destroy and just releases its references.
/// </para>
/// </remarks>
internal static class NativeReaper
{
    private sealed record WorkItem(Action Release, nint Loop, bool WaitForDrain);

    private static readonly BlockingCollection<WorkItem> _queue = new();
    private static readonly ConcurrentDictionary<nint, int> _pending = new();

    // Loop destroys waiting for their objects to drain; touched only by the worker.
    private static readonly Dictionary<nint, List<WorkItem>> _parked = [];
    private static readonly Thread _thread = new(Run)
    {
        IsBackground = true,
        Name = "PipeWire.NET native reaper",
    };

    static NativeReaper() => _thread.Start();

    /// <summary>Enqueues a handle release, counted against its loop until it runs.</summary>
    internal static void Enqueue(nint loop, Action release)
    {
        if (loop != 0)
            _pending.AddOrUpdate(loop, 1, static (_, n) => n + 1);

        // The queue holds the handle, the target of the release, until it has run, which is what keeps the native
        // pointers and the SafeHandle references it carries valid in between.
        _queue.Add(new WorkItem(release, loop, WaitForDrain: false));
    }

    /// <summary>
    /// Enqueues a loop destroy, which runs once nothing bound to the loop is still queued.
    /// The loop's own item is deliberately not counted: waiting on a count that includes
    /// itself would never reach zero.
    /// </summary>
    internal static void EnqueueLoop(nint loop, Action release) =>
        _queue.Add(new WorkItem(release, loop, WaitForDrain: true));

    /// <summary>How many enqueued releases for this loop have not run yet.</summary>
    internal static int PendingFor(nint loop) => _pending.TryGetValue(loop, out int n) ? n : 0;

    private static void Run()
    {
        foreach (WorkItem work in _queue.GetConsumingEnumerable())
        {
            if (work.WaitForDrain && PendingFor(work.Loop) > 0)
            {
                if (!_parked.TryGetValue(work.Loop, out List<WorkItem>? waiting))
                {
                    _parked[work.Loop] = waiting = [];
                }

                waiting.Add(work);
                continue;
            }

            try
            {
                work.Release();
            }
#pragma warning disable CA1031 // A release that fails must not end the thread that runs all the others.
            catch
#pragma warning restore CA1031
            {
                // Last resort already: there is nothing to report a late teardown failure to,
                // and letting it escape would take the reaper - and every release behind it -
                // down with it.
            }

            if (!work.WaitForDrain && work.Loop != 0)
            {
                CountDown(work.Loop);
            }
        }
    }

    // After the last release on a loop, the work that waited for them can run.
    private static void CountDown(nint loop)
    {
        if (_pending.AddOrUpdate(loop, 0, static (_, n) => n - 1) > 0)
        {
            return;
        }

        _pending.TryRemove(loop, out _);
        if (_parked.Remove(loop, out List<WorkItem>? waiting))
        {
            foreach (WorkItem work in waiting)
            {
                _queue.Add(work);
            }
        }
    }
}
