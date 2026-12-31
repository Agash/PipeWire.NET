#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace PipeWire.NET;

/// <summary>A connection to a PipeWire daemon, and the loop its events arrive on.</summary>
/// <remarks>
/// <para>
/// Everything else is made on a context: a registry to see the graph, streams to send and receive media, providers to be part
/// of the graph. One is enough for a program. Dispose it last.
/// </para>
/// <para>
/// Events are raised on the loop's thread, one after the other, so a handler hands long work to another thread. Every method
/// of this library takes the loop's lock where it needs it; <see cref="Lock"/> is for making several calls as one.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1003",
    Justification = "The event hands over one value, and EventHandler<T> takes any type: a class around it would only be unwrapped again."
)]
public sealed partial class PipeWireContext : IDisposable, IAsyncDisposable
{
    // SAFETY: the handles keep the loop, the context and the connection until they are destroyed in that order,
    // and calls are made under the loop's lock.
    private readonly ContextLifecycle _lifecycle = new();
    private readonly PipeWireContextHandle _contextHandle;
    private readonly string _name;
    private readonly ILogger _logger;
    private int _modulesLoaded;

    private PipeWireConnectionClosedException? _fault;

    private long _refusedUnlocks;

    /// <summary>Initializes a new instance of the <see cref="PipeWireContext"/> class, not connected yet.</summary>
    /// <param name="name">What the client calls itself, as other programs see it.</param>
    /// <param name="loggerFactory">Where the context and everything made on it log to, nowhere by default.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    /// <exception cref="PipeWireException">libpipewire is older than <see cref="PipeWireLibrary.MinimumVersion"/>.</exception>
    public PipeWireContext(string name = "PipeWire.NET", ILoggerFactory? loggerFactory = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        _name = name;
        LoggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _logger = LoggerFactory.CreateLogger<PipeWireContext>();
        PipeWireLibrary.Initialize();
        ReadOnlySpan<byte> threadName = Encoding.UTF8.GetBytes(name + '\0');
        unsafe
        {
            pw_thread_loop* loop;
            fixed (byte* pinned = threadName)
            {
                loop = Native.pw_thread_loop_new((sbyte*)pinned, props: null);
            }

            if (loop is null)
            {
                throw new PipeWireInteropException("pw_thread_loop_new", -NativeLibc.ENOMEM);
            }

            LoopOwner = new PipeWireLoopHandle(loop) { RefusedUnlock = ReportRefusedUnlock };
            pw_context* context = Native.pw_context_new(
                Native.pw_thread_loop_get_loop(loop),
                props: null,
                user_data_size: 0
            );
            if (context is null)
            {
                LoopOwner.Dispose();
                throw new PipeWireInteropException("pw_context_new", -NativeLibc.ENOMEM);
            }

            _contextHandle = new PipeWireContextHandle(context, LoopOwner);
        }
    }

    /// <summary>Raised once, on the loop thread, when the connection to the daemon is lost.</summary>
    /// <remarks>
    /// <para>
    /// A connection can die between requests: the daemon exits, restarts, or destroys this client.
    /// Without this an application learns about it only when its next call throws
    /// <see cref="PipeWireConnectionClosedException"/>, which may be much later, or never for one
    /// that is only consuming callbacks. Everything built on this context is dead once it fires -
    /// reconnecting means a new <see cref="PipeWireContext"/>.
    /// </para>
    /// <para>
    /// Raised on the loop thread, so the handler follows the same rules as any other callback here:
    /// hand off rather than block. A handler that throws is caught and logged, not rethrown.
    /// </para>
    /// </remarks>
    public event EventHandler<PipeWireConnectionClosedException>? ConnectionLost;

    /// <summary>
    /// Gets the fault that ended this connection, or <see langword="null"/> while it is usable.
    /// </summary>
    /// <remarks>
    /// Set once, from the loop thread, and readable from anywhere. A request issued after this is
    /// set cannot be answered, so the library refuses it rather than let the caller wait for a
    /// reply that is not coming - which is how an application usually finds out, by catching. Read
    /// this to find out without making a call, or subscribe to <see cref="ConnectionLost"/>.
    /// </remarks>
    public PipeWireConnectionClosedException? ConnectionFault => Volatile.Read(ref _fault);

    /// <summary>
    /// Gets or initializes a value indicating whether this context is its own daemon, rather than connecting to one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The graph then lives entirely in this process: nothing is shared with
    /// the session, nothing needs a socket, and there is no daemon to be running. Upstream's
    /// <see langword="internal"/> example is exactly this.
    /// </para>
    /// <para>
    /// Such a graph starts empty, without even a factory to make nodes with. <see cref="Modules"/> says what to load:
    /// <c>libpipewire-module-spa-node-factory</c> and <c>libpipewire-module-link-factory</c> are enough to make nodes and link
    /// them.
    /// </para>
    /// </remarks>
    public bool RunInProcess { get; init; }

    /// <summary>Gets or initializes the modules to load when the context starts, before it connects.</summary>
    /// <remarks>For <see cref="RunInProcess"/>. A daemon has its own, which these do not add to.</remarks>
    public IReadOnlyList<PipeWireModuleSpec> Modules { get; init; } = [];

    /// <summary>
    /// Gets or initializes a value indicating whether a thread of the application drives the loop, through
    /// <see cref="HostLoop"/>. The context has a thread for it by default.
    /// </summary>
    public bool DriveExternally
    {
        get => HostLoop is not null;
        init => HostLoop = value ? new PipeWireHostLoop(this) : null;
    }

    /// <summary>Gets the loop to drive with <see cref="DriveExternally"/>, null when the context has its own thread.</summary>
    public PipeWireHostLoop? HostLoop { get; private init; }

    /// <summary>
    /// Gets a value indicating whether the context has been disposed and its loop destroyed.
    /// </summary>
    /// <remarks>
    /// Exists for teardown paths. A caller disposing in the wrong order - the context before
    /// something built on it - would otherwise have its own disposal throw, and there is nothing
    /// useful for it to do about that: the loop is gone, so the native objects it wanted to destroy
    /// went with it.
    /// </remarks>
    public bool IsDisposed => _lifecycle.IsStopped;

    /// <summary>Gets where everything made on this context logs to.</summary>
    internal ILoggerFactory LoggerFactory { get; }

    /// <summary>Gets how many loop unlocks the loop has refused; anything but 0 is a held mutex.</summary>
    internal long RefusedUnlocks => Interlocked.Read(ref _refusedUnlocks);

    /// <summary>Gets a token that is cancelled when the context is disposed.</summary>
    internal CancellationToken Shutdown => _lifecycle.Shutdown;

    /// <summary>Gets the native connection, never null.</summary>
    /// <exception cref="InvalidOperationException">The context has not been started.</exception>
    /// <exception cref="ObjectDisposedException">The context has been disposed.</exception>
    /// <safety>
    /// The pointer is valid while the handle is: the caller holds the loop's lock, or is on the loop.
    /// </safety>
    internal unsafe pw_core* CoreHandle
    {
        get
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            unsafe
            {
                return CoreOwner is { } owner
                    ? owner.Core
                    : throw new InvalidOperationException(
                        "The context has not been started. Call StartAsync first."
                    );
            }
        }
    }

    /// <summary>Gets the connection, for objects that must keep it alive for their own lifetime.</summary>
    internal PipeWireCoreHandle? CoreOwner { get; private set; }

    /// <summary>Gets a value indicating whether the caller is the loop thread, i.e. inside a callback.</summary>
    internal bool IsOnLoopThread
    {
        get
        {
            if (HostLoop is { IsDispatchingHere: true })
            {
                return true;
            }

            // Not after the context is disposed: then the loop has no thread.
            if (!_lifecycle.TryEnter())
            {
                return false;
            }

            try
            {
                unsafe
                {
                    return Native.pw_thread_loop_in_thread(LoopOwner.Loop);
                }
            }
            finally
            {
                _lifecycle.Leave();
            }
        }
    }

    /// <summary>Gets the context, for objects this client implements rather than binds.</summary>
    /// <safety>
    /// The pointer is valid while the handle is: the caller holds the loop's lock, or is on the loop.
    /// </safety>
    internal unsafe pw_context* ContextHandle
    {
        get
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            unsafe
            {
                return _contextHandle.Context;
            }
        }
    }

    /// <safety>
    /// The pointer is valid while the handle is: the caller holds the loop's lock, or is on the loop.
    /// </safety>
    internal unsafe pw_thread_loop* LoopHandle
    {
        get
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            unsafe
            {
                return LoopOwner.Loop;
            }
        }
    }

    /// <summary>Gets the loop's owning handle, for objects whose lifetime must not outlive it.</summary>
    internal PipeWireLoopHandle LoopOwner { get; }

    /// <summary>Gets the metadata stores this connection exports, which it must not bind itself.</summary>
    /// <remarks>
    /// Kept by the providers (added on export, removed on dispose) and read by the registry, which
    /// refuses to bind one of these through this connection: module-metadata would stop reading the
    /// connection until it answered a ping it can then never be heard answering.
    /// </remarks>
    internal System.Collections.Concurrent.ConcurrentDictionary<
        Graph.PipeWireMetadataProvider,
        byte
    > ServedStores { get; } = new();

    /// <summary>Starts the loop and connects to the daemon. Does nothing when the context is running.</summary>
    /// <param name="cancellationToken">Ends the wait for another caller that is starting it.</param>
    /// <exception cref="ObjectDisposedException">The context has been disposed.</exception>
    /// <exception cref="PipeWireConnectFailedException">No daemon answers.</exception>
    /// <exception cref="PipeWireException">A module cannot be loaded.</exception>
    /// <remarks>After a failure it can be tried again.</remarks>
    public Task StartAsync(CancellationToken cancellationToken = default) =>
        ConnectAsync(socket: null, cancellationToken);

    /// <summary>Starts the loop and connects over a socket that is already connected to a daemon.</summary>
    /// <param name="socket">
    /// The socket, such as the one the desktop portals hand out for a screen cast or a camera. The context uses a copy: it
    /// stays the caller's, to dispose at any time.
    /// </param>
    /// <param name="cancellationToken">Ends the wait for another caller that is starting it.</param>
    /// <exception cref="ArgumentException"><paramref name="socket"/> is invalid.</exception>
    /// <exception cref="ObjectDisposedException">The context has been disposed.</exception>
    /// <exception cref="PipeWireException">The connection could not be made.</exception>
    /// <remarks>
    /// A descriptor of something else can be accepted here and fail with the first request, because nothing is exchanged
    /// before that. After a failure it can be tried again.
    /// </remarks>
    public Task StartAsync(SafeHandle socket, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(socket);
        return socket.IsInvalid
            ? throw new ArgumentException("The handle has no descriptor.", nameof(socket))
            : ConnectAsync(socket, cancellationToken);
    }

    /// <summary>Waits for the loop's lock. Until it is released no event is raised, and other threads wait.</summary>
    /// <returns>The lock. Dispose it on the same thread, and before the context: disposing that waits for it.</returns>
    /// <exception cref="ObjectDisposedException">The context has been disposed.</exception>
    public PipeWireLoopLock Lock()
    {
        ObjectDisposedException.ThrowIf(!TryLock(out PipeWireLoopLock held), this);
        return held;
    }

    /// <summary>Waits for the loop's lock, unless the context has been disposed.</summary>
    /// <param name="held">The lock when this returns <see langword="true"/>.</param>
    /// <returns>False when the context has been disposed.</returns>
    public bool TryLock(out PipeWireLoopLock held)
    {
        held = default;
        if (!_lifecycle.TryEnter())
        {
            return false;
        }

        var taken = new PipeWireLoopLock(_lifecycle, LoopOwner);
        if (_lifecycle.IsStopped)
        {
            // Disposed while this waited, and that waits for this now.
            taken.Dispose();
            return false;
        }

        held = taken;
        return true;
    }

    /// <summary>Changes this client's own properties on a live connection.</summary>
    /// <param name="properties">The keys to set, and their new values.</param>
    /// <returns>How many of them the daemon took.</returns>
    /// <remarks>
    /// <para>
    /// The connection presents itself to the graph with properties of its own -
    /// <c>application.name</c> and the rest - which is what every other client sees in a listing.
    /// They are set when the context connects; this is how they change afterwards, for an
    /// application that renames itself or learns what it is doing only once it is running.
    /// </para>
    /// <para>
    /// Streams and filters carry their own properties and are retagged through their own
    /// <c>UpdateProperties</c>; this one is the connection, not the media on it.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="properties"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The context has not been started.</exception>
    public int UpdateProperties(IReadOnlyDictionary<string, string> properties)
    {
        ArgumentNullException.ThrowIfNull(properties);
        if (properties.Count == 0)
        {
            return 0;
        }

        var native = new NativeDictionary(properties);
        using (Lock())
        {
            unsafe
            {
                int changed = Native.pw_core_update_properties(CoreHandle, native.Pointer);
                GC.KeepAlive(native);
                return changed;
            }
        }
    }

    /// <summary>Disconnects and stops the loop, once everybody who has its lock has released it.</summary>
    /// <exception cref="InvalidOperationException">
    /// This is a handler of an event: the loop it would wait for is running it. Hand the disposal to another thread.
    /// </exception>
    [SuppressMessage(
        "Design",
        "CA1065",
        Justification = "Going on would wait for the thread that is calling, or free what it still uses."
    )]
    public void Dispose()
    {
        // First of all, so that a refusal changes nothing.
        if (IsOnLoopThread)
        {
            throw new InvalidOperationException(
                "A PipeWire context cannot be disposed on its own loop: stopping the loop would wait for this very call. "
                    + "Dispose it on another thread."
            );
        }

        if (!_lifecycle.TryStop())
        {
            return;
        }

        unsafe
        {
            // Waits for the thread, so no callback runs afterwards.
            Native.pw_thread_loop_stop(LoopOwner.Loop);
        }

        CoreOwner?.HangUp(LoopOwner);

        // Each goes when what was made from it is gone: disconnecting earlier would abandon the proxies of the connection.
        CoreOwner?.Dispose();
        _contextHandle.Dispose();
        LoopOwner.Dispose();
    }

    /// <inheritdoc cref="Dispose"/>
    /// <returns>A completed task: there is nothing to wait for.</returns>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>The daemon reporting an error against the connection, from the loop thread.</summary>
    /// <remarks>
    /// Only transport errnos end the connection. A refusal - EACCES on a denied write, ENOENT for
    /// an object that is gone - is an answer, and the connection carries on serving.
    /// </remarks>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnConnectionError(
        void* data,
        uint id,
        int seq,
        int res,
        sbyte* message
    )
    {
        // A native callback frame: an escaping exception aborts the process.
        try
        {
            if (data is null)
            {
                return;
            }

            unsafe
            {
                if (GCHandle.FromIntPtr((nint)data).Target is not PipeWireContext self)
                {
                    return;
                }

                if (!CoreRequest.IsConnectionLost(res))
                {
                    return;
                }

                var fault = new PipeWireConnectionClosedException(
                    "connection",
                    res,
                    id,
                    message is null ? null : DaemonText.String(message)
                );

                // First one wins: the errno that ended it is the useful one, and a closing connection
                // can report several.
                if (
                    Interlocked.CompareExchange(ref self._fault, fault, comparand: null) is not null
                )
                {
                    return;
                }

                SafeCallback.Raise(self.ConnectionLost, self, fault, self.LogHandlerFaulted);
            }
        }
#pragma warning disable CA1031 // An exception that leaves a native callback ends the process.
        catch (Exception)
#pragma warning restore CA1031
        {
            // Deliberately not logged: this frame has no logger, and the fault it failed to record
            // surfaces as the request that never gets refused.
        }
    }

    /// <summary>
    /// Records a loop unlock the loop refused. The mutex is still held by this thread when this
    /// runs, so whatever next needs it will wait; this is the only moment the cause is visible.
    /// </summary>
    private void ReportRefusedUnlock(int result)
    {
        Interlocked.Increment(ref _refusedUnlocks);
        LogRefusedUnlock(Environment.CurrentManagedThreadId, result, Environment.StackTrace);
    }

    private async Task ConnectAsync(SafeHandle? socket, CancellationToken cancellationToken)
    {
        if (!await _lifecycle.TryBeginStartAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        bool connected = false;
        try
        {
            Connect(socket);
            connected = true;
        }
        finally
        {
            _lifecycle.EndStart(connected);
        }

        ObjectDisposedException.ThrowIf(IsDisposed, this);
    }

    private void Connect(SafeHandle? socket)
    {
        // Before connecting: an in-process graph is made of what the context has by then.
        // An earlier attempt that failed later on has loaded some already.
        for (; _modulesLoaded < Modules.Count; _modulesLoaded++)
        {
            Load(Modules[_modulesLoaded]);
        }

        unsafe
        {
            // With a host's thread the loop must not have one of its own as well.
            if (HostLoop is null && Native.pw_thread_loop_start(LoopOwner.Loop) < 0)
            {
                throw new PipeWireInteropException("pw_thread_loop_start", -NativeLibc.EAGAIN);
            }
        }

        try
        {
            CoreOwner = PipeWireCoreHandle.Connect(
                _contextHandle,
                LoopOwner,
                _name,
                RunInProcess,
                socket
            );
            WatchConnection(CoreOwner);
        }
        catch
        {
            unsafe
            {
                Native.pw_thread_loop_stop(LoopOwner.Loop);
            }

            CoreOwner?.Dispose();
            CoreOwner = null;
            throw;
        }
    }

    private void Load(PipeWireModuleSpec module)
    {
        ReadOnlySpan<byte> name = Encoding.UTF8.GetBytes(module.Name + '\0');
        ReadOnlySpan<byte> arguments = module.Arguments is null
            ? default
            : Encoding.UTF8.GetBytes(module.Arguments + '\0');
        unsafe
        {
            pw_impl_module* loaded;
            fixed (byte* pinnedName = name)
            fixed (byte* pinnedArguments = arguments)
            {
                loaded = Native.pw_context_load_module(
                    _contextHandle.Context,
                    (sbyte*)pinnedName,
                    (sbyte*)pinnedArguments,
                    properties: null
                );
            }

            int error = Marshal.GetLastSystemError();
            if (loaded is null)
            {
                throw new PipeWireInteropException(
                    "pw_context_load_module",
                    -error,
                    daemonMessage: $"the module '{module.Name}' could not be loaded."
                );
            }
        }
    }

    /// <summary>Listens to the connection for as long as it lasts, next to the listener each request attaches.</summary>
    /// <remarks>
    /// A connection can die between requests: the daemon destroys this client, or the socket goes. Without this the next
    /// request would go out on a socket that never answers.
    /// </remarks>
    private void WatchConnection(PipeWireCoreHandle connection)
    {
        unsafe
        {
            var events = (pw_core_events*)
                connection.AllocateListener((nuint)sizeof(pw_core_events), out spa_hook* hook);
            events->version = NativeConstants.PW_VERSION_CORE_EVENTS;
            events->error = &OnConnectionError;
            int result = Native.pw_core_add_listener(
                connection.Core,
                hook,
                events,
                connection.CreateCallbackData(this)
            );
            if (result < 0)
            {
                throw new PipeWireInteropException("pw_core_add_listener", result);
            }
        }
    }

    [LoggerMessage(
        EventId = 1003,
        Level = LogLevel.Error,
        Message = "A handler of the lost connection threw"
    )]
    private partial void LogHandlerFaulted(Exception exception);

    [LoggerMessage(
        EventId = 1000,
        Level = LogLevel.Error,
        Message = "the loop refused an unlock ({Result}) on managed thread {ThreadId}; the loop mutex is still held by that thread and the next thread that needs it will wait for ever. At: {StackTrace}"
    )]
    private partial void LogRefusedUnlock(int threadId, int result, string stackTrace);
}
