using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Graph;

/// <summary>Brings the changes of an exported metadata store to every client, one that is just binding it included.</summary>
/// <remarks>
/// <para>
/// From a client's bind until the store has answered the ping that follows, the daemon's metadata module passes changes to
/// that client only, and the clients bound before miss them for good. A change is therefore sent again, as the store then
/// holds it, unless a round trip proved that the daemon had it before any bind; changes made during a bind wait for its end.
/// </para>
/// <para>All of it happens under the loop lock.</para>
/// </remarks>
/// <param name="context">The connection.</param>
/// <param name="name">The store's name, for the log.</param>
/// <param name="emit">Sends one change: its subject and its key, null for everything about the subject.</param>
/// <param name="isEmpty">Whether the store holds nothing about a subject.</param>
/// <param name="logger">Where the store logs.</param>
[SupportedOSPlatform("linux")]
internal sealed partial class MetadataDelivery(
    PipeWireContext context,
    string name,
    Action<uint, string?> emit,
    Func<uint, bool> isEmpty,
    ILogger logger
)
{
    private readonly ILogger _logger = logger;

    // Each changed key with its place in the order of sending, until the change is known to have arrived.
    private readonly Dictionary<(uint Subject, string Key), long> _unconfirmed = [];

    // The subjects cleared during a bind, which no client has been told of.
    private readonly HashSet<uint> _heldClears = [];
    private long _sent;
    private long _binds;
    private int _bindsInProgress;
    private bool _confirming;

    /// <summary>Sends a change, now or once the bind in progress is over.</summary>
    /// <param name="subject">The object it is about.</param>
    /// <param name="key">What changed.</param>
    internal void Send(uint subject, string key)
    {
        _unconfirmed[(subject, key)] = ++_sent;
        if (_bindsInProgress == 0)
        {
            emit(subject, key);
            Confirm();
        }
    }

    /// <summary>Sends that everything about a subject went, now or once the bind in progress is over.</summary>
    /// <param name="subject">The subject.</param>
    /// <param name="keys">The keys that went.</param>
    internal void SendClear(uint subject, IEnumerable<string> keys)
    {
        foreach (string key in keys)
        {
            _unconfirmed[(subject, key)] = ++_sent;
        }

        if (_bindsInProgress > 0)
        {
            _heldClears.Add(subject);
        }
        else
        {
            emit(subject, null);
            Confirm();
        }
    }

    /// <summary>A client is binding the store.</summary>
    internal void OnBinding()
    {
        _binds++;
        _bindsInProgress++;
        _ = EndBindAsync();
    }

    private async Task EndBindAsync()
    {
        // The daemon pings the store straight after asking it for its entries, and answers a round trip started now after
        // that ping. When this comes back, the pong is out ahead of whatever is sent next.
        if (!await RoundTripAsync().ConfigureAwait(false))
        {
            return;
        }

        if (!context.TryLock(out PipeWireLoopLock held))
        {
            return;
        }

        using (held)
        {
            if (--_bindsInProgress == 0)
            {
                SendAgain();
            }
        }
    }

    private void SendAgain()
    {
        if (_unconfirmed.Count == 0)
        {
            return;
        }

        IGrouping<uint, string>[] changes =
        [
            .. _unconfirmed
                .OrderBy(static change => change.Value)
                .GroupBy(static change => change.Key.Subject, static change => change.Key.Key),
        ];
        foreach (IGrouping<uint, string> subject in changes)
        {
            // An empty subject goes as one clear, so that no client sees it half cleared. A clear that was sent before and
            // followed by new entries is not sent again: a client that has them would see them go and come back.
            bool asClear = _heldClears.Contains(subject.Key) || isEmpty(subject.Key);
            if (asClear)
            {
                emit(subject.Key, null);
            }

            foreach (string key in subject)
            {
                if (!asClear)
                {
                    emit(subject.Key, key);
                }

                _unconfirmed[(subject.Key, key)] = ++_sent;
            }
        }

        _heldClears.Clear();
        Confirm();
    }

    // One round trip covers everything sent before it: without a bind since it started, the daemon passed all of that on
    // before any bind, to every client there was.
    private void Confirm()
    {
        if (!_confirming)
        {
            _confirming = true;
            _ = ConfirmAsync(_sent, _binds);
        }
    }

    private async Task ConfirmAsync(long upTo, long binds)
    {
        if (!await RoundTripAsync().ConfigureAwait(false))
        {
            return;
        }

        if (!context.TryLock(out PipeWireLoopLock held))
        {
            return;
        }

        using (held)
        {
            _confirming = false;
            if (_binds == binds)
            {
                foreach (((uint, string) change, long sent) in _unconfirmed.ToArray())
                {
                    if (sent <= upTo)
                    {
                        _unconfirmed.Remove(change);
                    }
                }
            }

            if (_bindsInProgress == 0 && _unconfirmed.Count > 0 && _sent > upTo)
            {
                Confirm();
            }
        }
    }

    private async Task<bool> RoundTripAsync()
    {
        try
        {
            await CoreSync.RoundTripAsync(context, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is PipeWireException or ObjectDisposedException)
        {
            // The connection or the context went away, and every client with it.
            LogRoundTripFailed(name, exception);
            return false;
        }
    }

    [LoggerMessage(
        EventId = 1445,
        Level = LogLevel.Debug,
        Message = "metadata store {Name} could not confirm its changes reached the daemon; the connection is gone"
    )]
    private partial void LogRoundTripFailed(string name, Exception exception);
}
