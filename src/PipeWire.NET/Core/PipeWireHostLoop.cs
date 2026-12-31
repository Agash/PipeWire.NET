#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.Versioning;

namespace PipeWire.NET;

/// <summary>A context's loop, driven by a thread of the application.</summary>
/// <remarks>
/// <para>
/// For a program that already has an event loop and wants PipeWire's events on its thread: a window toolkit, a game. That
/// thread calls <see cref="Enter"/> once, waits on <see cref="Descriptor"/> together with everything else it waits on, and
/// calls <see cref="Dispatch"/> when it is readable. Nothing arrives while it does not.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
public sealed class PipeWireHostLoop
{
    // SAFETY: the context keeps the loop, and only the thread that entered it dispatches it.
    private const int NoThread = 0;

    private readonly PipeWireContext _context;
    private volatile int _dispatchingThread = NoThread;

    internal PipeWireHostLoop(PipeWireContext context) => _context = context;

    /// <summary>Gets the file descriptor that is readable when there is something to dispatch. Poll it, never read it.</summary>
    /// <exception cref="ObjectDisposedException">The context has been disposed.</exception>
    public int Descriptor
    {
        get
        {
            unsafe
            {
                return Native.spa_loop_control_get_fd(Loop);
            }
        }
    }

    /// <summary>Gets a value indicating whether the caller is inside a handler that <see cref="Dispatch"/> runs.</summary>
    internal bool IsDispatchingHere => _dispatchingThread == Environment.CurrentManagedThreadId;

    private unsafe spa_loop_control* Loop
    {
        get
        {
            unsafe
            {
                return Native.pw_thread_loop_get_loop(_context.LoopHandle)->control;
            }
        }
    }

    /// <summary>Makes the calling thread the loop's, before it dispatches for the first time.</summary>
    /// <exception cref="ObjectDisposedException">The context has been disposed.</exception>
    public void Enter()
    {
        unsafe
        {
            Native.spa_loop_control_enter(Loop);
        }
    }

    /// <summary>Ends what <see cref="Enter"/> began, on the same thread.</summary>
    /// <exception cref="ObjectDisposedException">The context has been disposed.</exception>
    public void Leave()
    {
        unsafe
        {
            Native.spa_loop_control_leave(Loop);
        }
    }

    /// <summary>Runs the handlers of everything that has happened.</summary>
    /// <param name="timeout">
    /// How long to wait when nothing has: not at all by default, for as long as it takes with
    /// <see cref="Timeout.InfiniteTimeSpan"/>.
    /// </param>
    /// <returns>How many event sources were dispatched.</returns>
    /// <exception cref="ObjectDisposedException">The context has been disposed.</exception>
    /// <exception cref="PipeWireInteropException">Waiting failed.</exception>
    public int Dispatch(TimeSpan timeout = default)
    {
        int dispatched;
        int outer = _dispatchingThread;
        _dispatchingThread = Environment.CurrentManagedThreadId;
        try
        {
            unsafe
            {
                dispatched = Native.spa_loop_control_iterate(Loop, (int)timeout.TotalMilliseconds);
            }
        }
        finally
        {
            _dispatchingThread = outer;
        }

        return dispatched switch
        {
            >= 0 => dispatched,

            // A signal ended the wait.
            -NativeLibc.EINTR => 0,
            _ => throw new PipeWireInteropException("spa_loop_control_iterate", dispatched),
        };
    }
}
