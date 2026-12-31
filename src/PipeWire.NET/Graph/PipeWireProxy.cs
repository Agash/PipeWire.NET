#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Graph;

/// <summary>An object of the graph this program has bound, so it can be asked and told things.</summary>
/// <remarks>
/// <para>
/// The registry says which objects exist. A node's volume, a link's state or the entries of a metadata store are only
/// reachable through a proxy bound to that object, which a <see cref="PipeWireRegistry"/> creates.
/// </para>
/// <para>
/// A proxy is a native object with a listener. Bind the objects being worked with and dispose their proxies afterwards;
/// a <see cref="PipeWireGraphSnapshot"/> is enough for watching.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
public abstract partial class PipeWireProxy : IDisposable, IAsyncDisposable
{
    // SAFETY: the callbacks are static functions, what PipeWire hands them is valid for the call, and the user
    // data is a handle that is freed after the listener is removed. A call reaches the proxy under the loop's
    // lock, while its handle is held, and strings and pods are pinned for it.
    private readonly ILogger _logger;

    [SuppressMessage(
        "Usage",
        "CA2213",
        Justification = "Dispose does it through a local, on another thread when it runs on the loop's."
    )]
    private PipeWireProxyHandle? _handle;
    private Task _teardown = Task.CompletedTask;
    private volatile bool _removed;
    private int _disposed;

    private protected PipeWireProxy(PipeWireContext context, uint id, ILogger logger)
    {
        Context = context;
        Id = id;
        _logger = logger;
    }

    /// <summary>Raised on the loop thread when the daemon destroys the object.</summary>
    /// <remarks>
    /// It can happen at any time: a device is unplugged, a client disconnects. The proxy stays, and every request through
    /// it fails from then on.
    /// </remarks>
    public event EventHandler? Removed;

    /// <summary>Gets the global id of the object.</summary>
    public uint Id { get; }

    /// <summary>Gets a value indicating whether the daemon has destroyed the object.</summary>
    public bool IsRemoved => _removed;

    /// <summary>Gets or initializes what takes the properties an <c>info</c> event carries, set by the registry that made this proxy.</summary>
    /// <remarks>
    /// The registry only gets some of an object's properties; the rest arrive here. Only the first info after a bind
    /// carries them, and it can come as soon as the bind is sent, so this has to be set before binding.
    /// </remarks>
    internal Action<uint, PipeWireProperties>? PropertiesObserved { get; init; }

    private protected PipeWireContext Context { get; }

    private protected bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Gets the interface to bind, such as <see cref="PipeWireInterfaces.Node"/>.</summary>
    private protected abstract string InterfaceType { get; }

    /// <summary>Gets the newest version of the interface this library knows.</summary>
    private protected abstract uint InterfaceVersion { get; }

    /// <summary>Gets the size of the interface's table of events.</summary>
    private protected abstract int EventsSize { get; }

    /// <summary>Lets go of the object.</summary>
    /// <remarks>On the loop thread, in a handler for example, the native proxy goes once the handler has returned.</remarks>
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Lets go of the object and waits until the native proxy is gone.</summary>
    /// <returns>A task that ends once the native proxy is destroyed.</returns>
    public ValueTask DisposeAsync()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
        return new ValueTask(_teardown);
    }

    /// <summary>Waits until the daemon has described the object, so its properties here can be read.</summary>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <exception cref="ObjectDisposedException">The proxy has been disposed.</exception>
    internal Task ReadyAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        // The daemon describes an object unasked when it is bound, and events are ordered: once a round-trip made after
        // the bind is answered, the description has been dispatched.
        return CoreSync.RoundTripAsync(Context, cancellationToken);
    }

    /// <summary>Binds the object and attaches the listeners.</summary>
    /// <param name="registry">The registry to bind through.</param>
    /// <param name="version">The version of the interface the daemon announced for the object.</param>
    /// <exception cref="PipeWireException">The daemon refused.</exception>
    /// <safety>The registry exists, and the caller holds the loop's lock.</safety>
    internal unsafe void Bind(pw_registry* registry, uint version)
    {
        try
        {
            using (Context.Lock())
            {
                byte[] type = Encoding.UTF8.GetBytes(InterfaceType + '\0');
                unsafe
                {
                    // The daemon's library calls as many events as the version asked for has, so asking for more than
                    // the table holds would make it read past the end.
                    pw_proxy* proxy;
                    fixed (byte* name = type)
                    {
                        proxy = (pw_proxy*)
                            Native.pw_registry_bind(
                                registry,
                                Id,
                                (sbyte*)name,
                                Math.Min(version, InterfaceVersion),
                                0
                            );
                    }

                    if (proxy is null)
                    {
                        throw new InvalidOperationException(
                            $"The daemon refused to bind object {Id} as {InterfaceType}."
                        );
                    }

                    _handle = new PipeWireProxyHandle(proxy, Context.LoopOwner, Context.CoreOwner);

                    void* data = _handle.CreateCallbackData(this);
                    void* events = _handle.AllocateListener((nuint)EventsSize, out spa_hook* hook);
                    FillEvents(events);
                    int result = AddListener(proxy, hook, events, data);
                    if (result < 0)
                    {
                        throw new PipeWireInteropException("add_listener", result);
                    }

                    // The end of the object is announced on the proxy itself and nowhere else.
                    var proxyEvents = (pw_proxy_events*)
                        _handle.AllocateListener(
                            (nuint)sizeof(pw_proxy_events),
                            out spa_hook* proxyHook
                        );
                    proxyEvents->version = NativeConstants.PW_VERSION_PROXY_EVENTS;
                    proxyEvents->removed = &OnRemovedCallback;
                    Native.pw_proxy_add_listener(proxy, proxyHook, proxyEvents, data);
                }
            }
        }
        catch
        {
            Dispose(disposing: true);
            throw;
        }
    }

    /// <summary>Lets go of the object.</summary>
    /// <param name="disposing">Whether <see cref="Dispose()"/> called this.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (!disposing || Interlocked.Exchange(ref _disposed, 1) != 0 || _handle is not { } handle)
        {
            return;
        }

        // The listener's memory goes with the proxy, and on the loop thread the daemon library may be walking it right
        // now. Another thread has to wait for the loop lock, which it gets when this dispatch is over.
        if (Context.IsOnLoopThread)
        {
            _teardown = Task.Run(handle.Dispose);
        }
        else
        {
            handle.Dispose();
        }
    }

    /// <summary>The proxy a native callback is for, null when it is disposed or collected.</summary>
    private protected static unsafe T? FromUserData<T>(void* data)
        where T : PipeWireProxy
    {
        unsafe
        {
            return
                data is not null
                && GCHandle.FromIntPtr((nint)data).Target is T { IsDisposed: false } self
                ? self
                : null;
        }
    }

    /// <summary>Writes the interface's version and callbacks into its zeroed table of events.</summary>
    private protected abstract unsafe void FillEvents(void* events);

    /// <summary>Calls the interface's <c>add_listener</c>.</summary>
    private protected abstract unsafe int AddListener(
        void* proxy,
        spa_hook* hook,
        void* events,
        void* data
    );

    /// <summary>Holds the loop lock and the native proxy for one call.</summary>
    /// <exception cref="ObjectDisposedException">The proxy has been disposed.</exception>
    private protected NativeCall Enter()
    {
        ObjectDisposedException.ThrowIf(IsDisposed || _handle is null, this);

        // The reference as well as the lock: disposal closes the handle before it waits for the lock.
        bool referenced = false;
        _handle.DangerousAddRef(ref referenced);
        try
        {
            return new NativeCall(_handle, Context.Lock());
        }
        catch
        {
            _handle.DangerousRelease();
            throw;
        }
    }

    /// <summary>Sends a request and waits until the daemon has dealt with it.</summary>
    /// <param name="request">Makes one native call, under the loop lock.</param>
    /// <param name="cancellationToken">Abandons the wait. The daemon may still do what was asked.</param>
    /// <exception cref="PipeWireRequestRefusedException">The daemon refused the request.</exception>
    private protected Task RequestAsync(Func<int> request, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        return CoreSync.RoundTripAsync(Context, request, cancellationToken);
    }

    /// <summary>Takes in the properties of an <c>info</c> event.</summary>
    /// <param name="native">The properties, null when they have not changed.</param>
    private protected unsafe void ObserveProperties(spa_dict* native)
    {
        if (native is null)
        {
            return;
        }

        PipeWireProperties properties;
        unsafe
        {
            properties = PipeWireProperties.From(native);
        }

        OnProperties(properties);
        PropertiesObserved?.Invoke(Id, properties);
    }

    /// <summary>Called on the loop thread with the object's properties when they change.</summary>
    private protected virtual void OnProperties(PipeWireProperties properties) { }

    /// <summary>Raises an event on the loop thread.</summary>
    private protected void Raise(EventHandler? handlers) =>
        SafeCallback.Raise(handlers, this, OnHandlerFaulted);

    /// <summary>Raises an event on the loop thread.</summary>
    private protected void Raise<T>(EventHandler<T>? handlers, T value) =>
        SafeCallback.Raise(handlers, this, value, OnHandlerFaulted);

    /// <summary>Logs what a callback of this library threw, which must not reach the native caller.</summary>
    private protected void OnCallbackFaulted(Exception exception) =>
        LogCallbackFaulted(InterfaceType, Id, exception);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnRemovedCallback(void* data)
    {
        PipeWireProxy? self;
        unsafe
        {
            self = FromUserData<PipeWireProxy>(data);
        }

        if (self is null || self._removed)
        {
            return;
        }

        self._removed = true;
        self.Raise(self.Removed);
    }

    private void OnHandlerFaulted(Exception exception) =>
        LogHandlerFaulted(InterfaceType, Id, exception);

    [LoggerMessage(
        EventId = 1200,
        Level = LogLevel.Error,
        Message = "A handler of {InterfaceType} {Id} threw"
    )]
    private partial void LogHandlerFaulted(string interfaceType, uint id, Exception exception);

    [LoggerMessage(
        EventId = 1201,
        Level = LogLevel.Error,
        Message = "An event of {InterfaceType} {Id} could not be read"
    )]
    private partial void LogCallbackFaulted(string interfaceType, uint id, Exception exception);

    /// <summary>The loop lock and a reference on the native proxy, for one call.</summary>
    private protected readonly ref struct NativeCall
    {
        private readonly PipeWireProxyHandle _handle;
        private readonly PipeWireLoopLock _lock;

        internal NativeCall(PipeWireProxyHandle handle, PipeWireLoopLock @lock)
        {
            _handle = handle;
            _lock = @lock;
        }

        /// <summary>Gets the native proxy, valid until this is disposed.</summary>
        /// <safety>
        /// The pointer is valid while the handle is: the caller holds the loop's lock, or is on the loop.
        /// </safety>
        internal unsafe void* Proxy
        {
            get
            {
                unsafe
                {
                    return _handle.Proxy;
                }
            }
        }

        /// <summary>Lets go of the lock and the proxy.</summary>
        public void Dispose()
        {
            _lock.Dispose();
            _handle.DangerousRelease();
        }
    }
}
