#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PipeWire.NET.Interop;

/// <summary>
/// Owns a <c>pw_thread_loop</c>. Every proxy handle takes a reference on this one, so the loop
/// cannot be released while an object that needs its lock is still alive.
/// </summary>
/// <remarks>
/// For that guarantee to hold, this must be the <em>only</em> path that destroys the loop.
/// <see cref="PipeWireContext"/> therefore hands ownership over rather than calling
/// <c>pw_thread_loop_destroy</c> itself.
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed class PipeWireLoopHandle : SafeHandle
{
    // SAFETY: the loop is stopped before it is destroyed, and never by its own thread.

    /// <safety>The object exists, and nothing else destroys it.</safety>
    internal unsafe PipeWireLoopHandle(pw_thread_loop* loop)
        : base((IntPtr)loop, ownsHandle: true) { }

    public override bool IsInvalid => handle == IntPtr.Zero;

    /// <safety>
    /// The pointer is valid while the handle is: the caller holds the loop's lock, or is on the loop.
    /// </safety>
    internal unsafe pw_thread_loop* Loop => (pw_thread_loop*)handle;

    /// <summary>Told when this loop refuses an unlock; the owning context logs it.</summary>
    internal Action<int>? RefusedUnlock { get; set; }

    /// <summary>Releases one hold of the loop's lock, and reports it when the loop refuses.</summary>
    /// <remarks>
    /// <c>pw_thread_loop_unlock</c> drops the result. The loop refuses when its count of holds, which all threads share, is
    /// already zero (<c>loop_unlock</c> in <c>support/loop.c</c>). The calling thread then keeps the mutex, and the next one to
    /// need it waits for ever.
    /// </remarks>
    internal void Unlock()
    {
        unsafe
        {
            int result = Native.spa_loop_control_unlock(
                Native.pw_thread_loop_get_loop(Loop)->control
            );
            if (result < 0)
            {
                RefusedUnlock?.Invoke(result);
            }
        }
    }

    // Set by deterministic disposal before the base runs. Stopping joins the loop thread, so a
    // finalizer doing it stalls every finalizer behind one abandoned loop. Only a deterministic
    // release stops inline; an abandoned loop goes to the reaper. Dispose the context explicitly
    // and neither path runs.
    private bool _deterministic;
    private bool _enqueued;
    private unsafe pw_thread_loop* _reapLoop;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _deterministic = true;
        base.Dispose(disposing);
    }

    /// <remarks>
    /// Stopping joins the loop thread, so a finalizer doing it inline stalls every finalizer
    /// behind one abandoned loop. Only a deterministic release stops inline; an abandoned loop
    /// goes to the reaper, which joins off-thread. Dispose the context explicitly and neither
    /// path runs.
    /// </remarks>
    protected override bool ReleaseHandle()
    {
        unsafe
        {
            var loop = (pw_thread_loop*)handle;
            handle = IntPtr.Zero;
            if (loop is null)
                return true;

            if (!_deterministic && !_enqueued)
            {
                _enqueued = true;
                _reapLoop = loop;
                NativeReaper.EnqueueLoop((nint)loop, ReleaseReaped);
                return true;
            }

            ReleaseLoop(loop);
        }

        return true;
    }

    private void ReleaseReaped()
    {
        // The reaper only hands this over once nothing bound to the loop is still queued; the
        // guards inside ReleaseLoop stay load-bearing for a loop that lost the finalizer race.
        unsafe
        {
            ReleaseLoop(_reapLoop);
        }
    }

    private static unsafe void ReleaseLoop(pw_thread_loop* loop)
    {
        // Stopping the loop from inside it is the thread waiting for itself, which hangs with
        // nothing in the log to say why. There is no version of this that works, so the loop is
        // deliberately left running and leaked: a leaked thread is recoverable and a hung process
        // is not. PipeWireContext refuses disposal on this thread for the same reason, which is why
        // reaching here means something bypassed it.
        unsafe
        {
            if (Native.pw_thread_loop_in_thread(loop))
                return;

            Native.pw_thread_loop_stop(loop);
            Native.pw_thread_loop_destroy(loop);
        }
    }
}
