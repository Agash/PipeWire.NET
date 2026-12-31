namespace PipeWire.NET.Media;

/// <summary>
/// Something the daemon reports each time it has happened. Everyone waiting is told by the next report; a wait begun after
/// it waits for the one after.
/// </summary>
internal sealed class LoopSignal
{
    private TaskCompletionSource? _pending;

    /// <summary>Gets a value indicating whether someone waits.</summary>
    internal bool IsAwaited => Volatile.Read(ref _pending) is not null;

    /// <summary>The next report.</summary>
    internal Task NextAsync()
    {
        TaskCompletionSource? pending = Volatile.Read(ref _pending);
        while (pending is null)
        {
            // Continuations run elsewhere: on the loop thread they would wait for the lock the callback holds.
            var created = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            pending = Interlocked.CompareExchange(ref _pending, created, comparand: null)
                ?? created;
        }

        return pending.Task;
    }

    /// <summary>It has happened.</summary>
    internal void Report() => Interlocked.Exchange(ref _pending, value: null)?.TrySetResult();

    /// <summary>It will not happen any more.</summary>
    /// <param name="exception">Why.</param>
    internal void Fail(Exception exception) =>
        Interlocked.Exchange(ref _pending, value: null)?.TrySetException(exception);
}
