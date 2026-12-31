using System.Runtime.Versioning;

namespace PipeWire.NET.Interop;

/// <summary>A round trip to the daemon, on its own or around one request.</summary>
[SupportedOSPlatform("linux")]
internal sealed class CoreSync : CoreRequest
{
    private readonly TaskCompletionSource _done = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    // Set under the loop lock before anything can be answered. A round trip on its own takes no error as its own: the
    // connection carries every request this client has in flight.
    private bool _hasRequest;
    private int? _request;
    private int _sync;

    private CoreSync(PipeWireContext context)
        : base(context) { }

    /// <summary>Waits until the daemon has dealt with everything sent so far, and its events have been dispatched.</summary>
    /// <param name="context">The connection.</param>
    /// <param name="cancellationToken">Abandons the wait.</param>
    internal static Task RoundTripAsync(
        PipeWireContext context,
        CancellationToken cancellationToken
    ) => SendAsync(context, request: null, cancellationToken);

    /// <summary>Sends a request and waits until the daemon has dealt with it.</summary>
    /// <param name="context">The connection.</param>
    /// <param name="request">
    /// Makes one native call and returns its result. It runs under the loop lock: anything that blocks or waits for the loop
    /// stops the thread that would deliver the answer.
    /// </param>
    /// <param name="cancellationToken">Abandons the wait. The daemon may still do what was asked.</param>
    /// <exception cref="PipeWireRequestRefusedException">The daemon refused the request.</exception>
    internal static Task RoundTripAsync(
        PipeWireContext context,
        Func<int> request,
        CancellationToken cancellationToken
    ) => SendAsync(context, request, cancellationToken);

    /// <inheritdoc/>
    private protected override void OnDone(int sequence)
    {
        if (sequence == _sync)
        {
            _done.TrySetResult();
        }
    }

    /// <inheritdoc/>
    private protected override void OnError(uint id, int sequence, int result, string? message)
    {
        int answered = SpaResult.Sequence(sequence);

        // Every method needs X on its object (protocol-native's process_messages), so a client without it on the core cannot
        // even sync: the daemon answers that with EACCES, and no done follows.
        if (answered == SpaResult.Sequence(_sync))
        {
            Fail(new PipeWireRequestRefusedException("sync", result, id, message));
            return;
        }

        // A request that returned no sequence, such as destroying a global, can only be told from others by its time: two at
        // once on one connection can get each other's refusal. That is the lesser harm, as the other choice is to report a
        // refused request as done.
        if (_hasRequest && (_request is not { } request || answered == SpaResult.Sequence(request)))
        {
            Fail(new PipeWireRequestRefusedException("request", result, id, message));
        }
    }

    /// <inheritdoc/>
    private protected override void Fail(Exception exception) => _done.TrySetException(exception);

    private static async Task SendAsync(
        PipeWireContext context,
        Func<int>? request,
        CancellationToken cancellationToken
    )
    {
        using var sync = new CoreSync(context);
        sync.Send(request);
        await sync.WaitAsync(sync._done.Task, cancellationToken).ConfigureAwait(false);
    }

    private void Send(Func<int>? request)
    {
        using (Context.Lock())
        {
            Listen();
            if (request is not null)
            {
                _hasRequest = true;
                int result = request();
                if (result < 0)
                {
                    throw new PipeWireRequestRefusedException("request", result);
                }

                _request = SpaResult.IsPending(result) ? result : null;
            }

            _sync = Synchronize();
        }
    }
}
