#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.Versioning;

namespace PipeWire.NET;

/// <summary>The lock of a context's loop, held until it is disposed. <see cref="PipeWireContext.Lock"/> takes it.</summary>
/// <remarks>A copy is the same lock: it is released once, by whichever is disposed first.</remarks>
[SupportedOSPlatform("linux")]
public readonly ref struct PipeWireLoopLock
{
    // SAFETY: the loop's handle is held for as long as the lock is.
    private readonly Hold? _hold;

    /// <summary>Waits for the lock.</summary>
    /// <param name="lifecycle">Where the caller has entered; releasing the lock leaves it.</param>
    /// <param name="loop">The loop, which exists until the caller has left.</param>
    internal PipeWireLoopLock(ContextLifecycle lifecycle, PipeWireLoopHandle loop)
    {
        unsafe
        {
            Native.pw_thread_loop_lock(loop.Loop);
        }

        _hold = new Hold(lifecycle, loop);
    }

    /// <summary>Releases the lock.</summary>
    public void Dispose() => _hold?.Release();

    private sealed class Hold(ContextLifecycle lifecycle, PipeWireLoopHandle loop)
    {
        private int _released;

        internal void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            try
            {
                loop.Unlock();
            }
            finally
            {
                lifecycle.Leave();
            }
        }
    }
}
