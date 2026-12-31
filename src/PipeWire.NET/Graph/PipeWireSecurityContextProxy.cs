#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Graph;

/// <summary>
/// Creates sandboxed connection points on the daemon's security context.
/// </summary>
/// <remarks>
/// <para>
/// Hands a sandbox a connection it cannot escape. The caller passes a listening socket and a
/// lifetime descriptor. Clients connecting through that socket get the permissions named here, not
/// the creator's, and the daemon drops them all when the lifetime descriptor closes.
/// </para>
/// <para>
/// The descriptors stay the caller's. The daemon duplicates what it needs, so closing the lifetime
/// one is how you end a sandbox.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
public sealed partial class PipeWireSecurityContextProxy : PipeWireProxy
{
    // SAFETY: the callbacks are static functions, what PipeWire hands them is valid for the call, and the user
    // data is a handle that is freed after the listener is removed. A call reaches the proxy under the loop's
    // lock, while its handle is held, and strings and pods are pinned for it.
    private readonly ILogger _logger;

    internal PipeWireSecurityContextProxy(PipeWireContext context, uint id, ILogger logger)
        : base(context, id, logger) => _logger = logger;

    private protected override string InterfaceType => PipeWireInterfaces.SecurityContext;

    private protected override uint InterfaceVersion => NativeConstants.PW_VERSION_SECURITY_CONTEXT;

    private protected override int EventsSize
    {
        get
        {
            unsafe
            {
                return sizeof(pw_security_context_events);
            }
        }
    }

    /// <summary>
    /// Opens a sandboxed connection point.
    /// </summary>
    /// <param name="listeningSocket">A listening socket the daemon accepts sandboxed clients on.</param>
    /// <param name="closeSignal">Closing this tells the daemon the sandbox is gone.</param>
    /// <param name="properties">
    /// The properties every client connecting through <paramref name="listeningSocket"/> is given, such as
    /// <c>pipewire.access</c> and <c>pipewire.sec.engine</c>.
    /// </param>
    /// <param name="cancellationToken">
    /// Abandons the wait. The request is already on its way, so cancelling does not recall
    /// it: the daemon can still apply the change after this throws.
    /// </param>
    /// <exception cref="ArgumentNullException">A handle is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// A handle is invalid, or <paramref name="listeningSocket"/> is not a listening socket.
    /// </exception>
    /// <exception cref="ObjectDisposedException">This control has been disposed.</exception>
    /// <exception cref="PipeWireException">The daemon refused the request.</exception>
    public Task CreateAsync(
        SafeHandle listeningSocket,
        SafeHandle closeSignal,
        IReadOnlyDictionary<string, string> properties,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(listeningSocket);
        ArgumentNullException.ThrowIfNull(closeSignal);
        if (listeningSocket.IsInvalid)
        {
            throw new ArgumentException(
                "the handle does not carry a valid descriptor",
                nameof(listeningSocket)
            );
        }

        if (closeSignal.IsInvalid)
        {
            throw new ArgumentException(
                "the handle does not carry a valid descriptor",
                nameof(closeSignal)
            );
        }

        // Held for the whole round trip, not just the call that starts it: the daemon receives
        // copies over the socket and closes those, never these.
        return FdInterop.BorrowAsync(listeningSocket, closeSignal, (listen, close) =>
            CreateAsync(listen, close, properties, cancellationToken)
        );
    }

    /// <summary>
    /// Raw-descriptor counterpart of
    /// <see cref="CreateAsync(SafeHandle, SafeHandle, IReadOnlyDictionary{string, string}, CancellationToken)"/>.
    /// </summary>
    /// <remarks>
    /// Not public: a caller holding the numbers is responsible for keeping them open across the
    /// call, which a handle does on its own.
    /// </remarks>
    internal async Task CreateAsync(
        int listeningSocket,
        int closeSignal,
        IReadOnlyDictionary<string, string> properties,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(properties);
        ArgumentOutOfRangeException.ThrowIfNegative(listeningSocket);
        ArgumentOutOfRangeException.ThrowIfNegative(closeSignal);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        // The daemon does not check this and cannot recover: it ends up calling accept4 on
        // whatever it was given, forever, which costs the whole session.
        if (!FdInterop.IsListeningSocket(listeningSocket))
        {
            throw new ArgumentException(
                "the descriptor must be a listening socket",
                nameof(listeningSocket)
            );
        }

        var native = new NativeDictionary(properties);
        await RequestAsync(() => Create(listeningSocket, closeSignal, native), cancellationToken)
            .ConfigureAwait(false);

        LogCreated(Id, properties.Count);
    }

    private protected override unsafe void FillEvents(void* events) { }

    // The interface has no events.
    private protected override unsafe int AddListener(
        void* proxy,
        spa_hook* hook,
        void* events,
        void* data
    ) => 0;

    private int Create(int listeningSocket, int closeSignal, NativeDictionary properties)
    {
        using NativeCall call = Enter();
        unsafe
        {
            int result = Native.pw_security_context_create(
                (pw_security_context*)call.Proxy,
                listeningSocket,
                closeSignal,
                properties.Pointer
            );
            GC.KeepAlive(properties);
            return result;
        }
    }

    [LoggerMessage(
        EventId = 1270,
        Level = LogLevel.Information,
        Message = "security context {ContextId} opened a sandbox with {PropertyCount} properties"
    )]
    private partial void LogCreated(uint contextId, int propertyCount);
}
