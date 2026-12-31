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
/// <param name="logger">Where the store logs.</param>
[SupportedOSPlatform("linux")]
internal sealed partial class MetadataDelivery(
    PipeWireContext context,
    string name,
    Action<uint, string?> emit,
    ILogger logger
)
{
    private readonly ILogger _logger = logger;

    // Each change with its place in the order of sending, until it is known to have arrived.
    private readonly Dictionary<(uint Subject, string? Key), long> _unconfirmed = [];
    private long _sent;
    private long _binds;
    private int _bindsInProgress;
    private bool _confirming;

    /// <summary>Sends a change, now or once the bind in progress is over.</summary>
    /// <param name="subject">The object it is about.</param>
    /// <param name="key">What changed, null when everything about the subject went.</param>
    internal void Send(uint subject, string? key)
    {
        if (key is null)
        {
            // Replaces what came before it. Sent again on their own, the removals would let a client see the subject half
            // cleared.
            foreach (
                (uint, string?) earlier in _unconfirmed
                    .Keys.Where(change => change.Subject == subject)
                    .ToArray()
            )
            {
                _unconfirmed.Remove(earlier);
            }
        }

        _unconfirmed[(subject, key)] = ++_sent;
        if (_bindsInProgress > 0)
        {
            return;
        }

        emit(subject, key);
        Confirm();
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

        (uint Subject, string? Key)[] changes =
        [
            .. _unconfirmed
                .OrderBy(static change => change.Value)
                .Select(static change => change.Key),
        ];
        foreach ((uint Subject, string? Key) change in changes)
        {
            emit(change.Subject, change.Key);
            _unconfirmed[change] = ++_sent;
        }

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
                foreach (((uint, string?) change, long sent) in _unconfirmed.ToArray())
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
