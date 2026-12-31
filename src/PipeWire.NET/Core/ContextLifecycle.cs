namespace PipeWire.NET;

/// <summary>What a context is doing, and who is using it: it starts once, and stops only when nobody is inside.</summary>
/// <remarks>
/// The gate is held for moments and never while waiting for the loop's lock, so a thread that has that lock can always enter.
/// </remarks>
internal sealed class ContextLifecycle
{
    // An object, because the end of the last operation is waited for with Monitor.
    private readonly object _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private volatile State _state;

    // The start under way, ended whichever way it goes. Each has its own: a caller that finds one waits for that one and then
    // looks at the state again.
    private TaskCompletionSource? _attempt;
    private int _inside;

    internal ContextLifecycle() => Shutdown = _shutdown.Token;

    private enum State
    {
        Created,
        Starting,
        Running,
        Stopped,
    }

    /// <summary>Gets a token that is cancelled when the context is disposed, which ends every wait for the daemon.</summary>
    internal CancellationToken Shutdown { get; }

    /// <summary>Gets a value indicating whether the context is being disposed or has been.</summary>
    internal bool IsStopped => _state == State.Stopped;

    /// <summary>Begins an operation that needs the loop, which then exists until <see cref="Leave"/>.</summary>
    /// <returns>False when the context is disposed.</returns>
    internal bool TryEnter()
    {
        lock (_gate)
        {
            if (_state == State.Stopped)
            {
                return false;
            }

            _inside++;
            return true;
        }
    }

    /// <summary>Ends what <see cref="TryEnter"/> or <see cref="TryBeginStartAsync"/> began.</summary>
    internal void Leave()
    {
        lock (_gate)
        {
            if (--_inside == 0)
            {
                Monitor.PulseAll(_gate);
            }
        }
    }

    /// <summary>Becomes the one that starts the context, after the attempts of others.</summary>
    /// <param name="cancellationToken">Ends the wait for another caller's attempt.</param>
    /// <returns>False when the context is running. Otherwise the caller ends with <see cref="EndStart"/>.</returns>
    internal async Task<bool> TryBeginStartAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task other;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_state == State.Stopped, typeof(PipeWireContext));
                if (_state == State.Running)
                {
                    return false;
                }

                if (_attempt is null)
                {
                    _state = State.Starting;
                    _attempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    _inside++;
                    return true;
                }

                other = _attempt.Task;
            }

            await other.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Ends a start.</summary>
    /// <param name="succeeded">Whether the context runs now. If not, a later attempt may start it.</param>
    internal void EndStart(bool succeeded)
    {
        TaskCompletionSource? attempt;
        lock (_gate)
        {
            attempt = _attempt;
            _attempt = null;
            if (_state == State.Starting)
            {
                _state = succeeded ? State.Running : State.Created;
            }
        }

        attempt?.TrySetResult();
        Leave();
    }

    /// <summary>Stops the context: nobody enters from here on, and everybody inside has left when this returns.</summary>
    /// <returns>False when somebody else has stopped it.</returns>
    internal bool TryStop()
    {
        lock (_gate)
        {
            if (_state == State.Stopped)
            {
                return false;
            }

            _state = State.Stopped;
        }

        // Outside the gate, which what waits for this needs in order to leave.
        _shutdown.Cancel();
        lock (_gate)
        {
            while (_inside > 0)
            {
                Monitor.Wait(_gate);
            }
        }

        _shutdown.Dispose();
        return true;
    }
}
