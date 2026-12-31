#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PipeWire.NET.Interop;

/// <summary>Something asked of the daemon, with a listener on the connection until it is answered.</summary>
/// <remarks>
/// The listener is attached before anything is sent, under the same hold of the lock: a refusal is dispatched as soon as the
/// daemon answers, and one that came first would be missed.
/// </remarks>
/// <param name="context">The connection.</param>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1031",
    Justification = "An exception that leaves a native callback ends the process, so what the callback raised is recorded instead."
)]
internal abstract class CoreRequest(PipeWireContext context) : IDisposable
{
    // SAFETY: the callbacks are static functions, and the user data is a handle the listener frees after it is
    // removed.
    private PipeWireCoreListenerHandle? _listener;

    private protected PipeWireContext Context { get; } = context;

    /// <summary>Gets whether a result code means that the connection itself is gone.</summary>
    /// <remarks>
    /// The transport's own codes only. A refusal has another one, EACCES for a denied write or ENOENT for an object that is
    /// not there, and leaves the connection working. EBADF can be a refusal as well: it also stands for a bad descriptor the
    /// caller passed.
    /// </remarks>
    /// <param name="result">The negative errno.</param>
    internal static bool IsConnectionLost(int result) =>
        result
            is -NativeLibc.EPIPE
                or -NativeLibc.ECONNABORTED
                or -NativeLibc.ECONNRESET
                or -NativeLibc.ENOTCONN;

    /// <summary>Detaches the listener.</summary>
    public void Dispose() => _listener?.Dispose();

    /// <summary>The daemon has dealt with everything sent before a <see cref="Synchronize"/>.</summary>
    /// <param name="sequence">What that call returned.</param>
    private protected abstract void OnDone(int sequence);

    /// <summary>The daemon reports an error to this client, about this request or about another one.</summary>
    /// <param name="id">The object it is about.</param>
    /// <param name="sequence">The call it answers.</param>
    /// <param name="result">The negative errno.</param>
    /// <param name="message">What the daemon says about it.</param>
    private protected abstract void OnError(uint id, int sequence, int result, string? message);

    /// <summary>Ends the wait.</summary>
    /// <param name="exception">Why there will be no answer.</param>
    private protected abstract void Fail(Exception exception);

    /// <summary>Attaches the listener. Under the loop lock, and before anything is sent.</summary>
    /// <exception cref="PipeWireConnectionClosedException">The connection is gone, so nothing would ever answer.</exception>
    private protected void Listen()
    {
        if (Context.ConnectionFault is { } lost)
        {
            throw lost;
        }

        _listener = new PipeWireCoreListenerHandle(
            Context.LoopOwner,
            Context.CoreOwner
                ?? throw new InvalidOperationException("The context has not been started.")
        );
        unsafe
        {
            _listener.Attach(&OnDoneCallback, &OnErrorCallback, this);
        }
    }

    /// <summary>Asks the daemon to answer once it has dealt with everything sent so far. Under the loop lock.</summary>
    /// <remarks>
    /// Methods and events are delivered in order, so the answer also proves that every event the earlier requests produced
    /// has been dispatched.
    /// </remarks>
    /// <returns>The sequence <see cref="OnDone"/> gets.</returns>
    private protected int Synchronize()
    {
        unsafe
        {
            int sequence = Native.pw_core_sync(Context.CoreHandle, NativeConstants.PW_ID_CORE, 0);
            return sequence < 0
                ? throw new PipeWireInteropException("pw_core_sync", sequence)
                : sequence;
        }
    }

    /// <summary>Waits for an answer, which does not come any more once the context is disposed.</summary>
    /// <param name="answer">Ends with the answer, or through <see cref="Fail"/>.</param>
    /// <param name="cancellationToken">Abandons the wait.</param>
    private protected async Task WaitAsync(Task answer, CancellationToken cancellationToken)
    {
        using CancellationTokenRegistration shutdown = Context.Shutdown.UnsafeRegister(
            static state =>
                ((CoreRequest)state!).Fail(
                    new ObjectDisposedException(
                        nameof(PipeWireContext),
                        "The context was disposed while a request to the daemon was outstanding."
                    )
                ),
            this
        );
        await answer.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnDoneCallback(void* data, uint id, int sequence)
    {
        unsafe
        {
            if (id != NativeConstants.PW_ID_CORE || Resolve(data) is not { } self)
            {
                return;
            }

            try
            {
                self.OnDone(sequence);
            }
            catch (Exception exception)
            {
                self.Fail(exception);
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnErrorCallback(
        void* data,
        uint id,
        int sequence,
        int result,
        sbyte* message
    )
    {
        unsafe
        {
            if (Resolve(data) is not { } self)
            {
                return;
            }

            try
            {
                string? text = DaemonText.String(message);

                // The code says that the connection is gone. The object does not: refusals are reported against the core too.
                if (IsConnectionLost(result))
                {
                    self.Fail(new PipeWireConnectionClosedException("request", result, id, text));
                }
                else
                {
                    self.OnError(id, sequence, result, text);
                }
            }
            catch (Exception exception)
            {
                self.Fail(exception);
            }
        }
    }

    private static unsafe CoreRequest? Resolve(void* data)
    {
        unsafe
        {
            return GCHandle.FromIntPtr((nint)data).Target as CoreRequest;
        }
    }
}
