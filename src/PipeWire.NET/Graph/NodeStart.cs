namespace PipeWire.NET.Graph;

/// <summary>What a stream or a filter reaches after its connect: a node in the graph, and then its first run.</summary>
/// <remarks>A state can come twice, and an error can follow the first run: the first outcome counts.</remarks>
internal sealed class NodeStart
{
    // Continuations run elsewhere: on the loop thread they would wait for the lock the callback holds.
    private readonly TaskCompletionSource<uint> _bound = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly TaskCompletionSource _running = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    /// <summary>Waits until the daemon has made the node.</summary>
    /// <param name="cancellationToken">Ends the wait.</param>
    internal Task<uint> WaitForNodeIdAsync(CancellationToken cancellationToken) =>
        _bound.Task.WaitAsync(cancellationToken);

    /// <summary>Waits until the node runs.</summary>
    /// <param name="cancellationToken">Ends the wait; the node keeps negotiating.</param>
    internal Task WaitUntilRunningAsync(CancellationToken cancellationToken) =>
        _running.Task.WaitAsync(cancellationToken);

    /// <summary>The daemon has made the node.</summary>
    /// <param name="node">Its id.</param>
    internal void Bound(uint node) => _bound.TrySetResult(node);

    /// <summary>The node runs.</summary>
    internal void Running() => _running.TrySetResult();

    /// <summary>The node will not get there.</summary>
    /// <param name="exception">Why.</param>
    internal void Fail(Exception exception)
    {
        // Observed here: most applications wait for one of these or none.
        if (_bound.TrySetException(exception))
        {
            _ = _bound.Task.Exception;
        }

        if (_running.TrySetException(exception))
        {
            _ = _running.Task.Exception;
        }
    }
}
