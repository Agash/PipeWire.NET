using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace PipeWire.NET.Graph;

/// <summary>Everyone who follows the graph with <c>await foreach</c>.</summary>
/// <remarks>
/// A watcher is woken and reads the graph itself, so the loop thread builds no snapshot for it, and one that is slow
/// finds the newest graph when it comes back.
/// </remarks>
internal sealed class GraphWatchers(GraphStore graph)
{
    private readonly Lock _gate = new();
    private readonly HashSet<ChannelWriter<bool>> _watchers = [];
    private bool _ended;

    /// <summary>Wakes everyone: the graph changed.</summary>
    internal void Publish()
    {
        lock (_gate)
        {
            foreach (ChannelWriter<bool> watcher in _watchers)
                watcher.TryWrite(true);
        }
    }

    /// <summary>Ends every enumeration: the graph does not change any more.</summary>
    internal void End()
    {
        lock (_gate)
        {
            _ended = true;
            foreach (ChannelWriter<bool> watcher in _watchers)
                watcher.TryComplete();
        }
    }

    /// <summary>Yields the current graph and then every newer one the consumer is in time for.</summary>
    internal async IAsyncEnumerable<PipeWireGraphSnapshot> WatchAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        // One place is enough: a wake-up says only that there is something newer.
        var changes = Channel.CreateBounded<bool>(
            new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropWrite,
                SingleReader = true,
            }
        );
        lock (_gate)
        {
            if (_ended)
                yield break;
            _watchers.Add(changes.Writer);
        }

        try
        {
            long seen = -1;
            do
            {
                PipeWireGraphSnapshot current = graph.Current;
                if (current.Version > seen)
                {
                    seen = current.Version;
                    yield return current;
                }
            } while (
                await changes.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)
                && changes.Reader.TryRead(out _)
            );
        }
        finally
        {
            lock (_gate)
                _watchers.Remove(changes.Writer);
        }
    }
}
