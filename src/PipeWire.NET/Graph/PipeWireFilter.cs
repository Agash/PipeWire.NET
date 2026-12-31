#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Graph;

/// <summary>
/// A node that processes media inside the graph, in ports that other nodes are linked to: an equaliser, a mixer, a
/// synthesizer.
/// </summary>
/// <remarks>
/// <para>
/// Add ports, set <see cref="ProcessCallback"/> and connect. The graph then calls it once in every cycle.
/// </para>
/// <para>
/// Events are raised on the loop thread. Dispose the filter when it is no longer needed: one that is only forgotten stops
/// processing when it is collected.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1003",
    Justification = "The event hands over one value, and EventHandler<T> takes any type: a class around it would only be unwrapped again."
)]
public sealed partial class PipeWireFilter : IDisposable, IAsyncDisposable
{
    // SAFETY: the handle keeps the filter and the listener's memory, calls are made under the loop's lock, and
    // what a callback gets is valid for it.
    private readonly PipeWireContext _context;
    private readonly ILogger _logger;
    private readonly PipeWireFilterHandle _handle;
    private readonly FilterPorts _ports;
    private readonly NodeStart _start = new();
    private readonly HandlerFaults _faults = new();

    private PipeWireFilterOptions? _options;
    private volatile int _processingThread;
    private volatile bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="PipeWireFilter"/> class. It joins the graph with <see cref="ConnectAsync"/>.</summary>
    /// <param name="context">A started context.</param>
    /// <param name="name">The name of the filter's node.</param>
    /// <param name="properties">Further properties for the node, such as <see cref="PipeWireKeys.MediaName"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">The context has not been started.</exception>
    /// <exception cref="PipeWireException">PipeWire refused the filter.</exception>
    public PipeWireFilter(
        PipeWireContext context,
        string name,
        IReadOnlyDictionary<string, string>? properties = null
    )
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(name);
        _context = context;
        _logger = context.LoggerFactory.CreateLogger<PipeWireFilter>();
        Name = name;

        using PipeWireLoopLock _ = context.Lock();
        unsafe
        {
            _handle = Create(properties);
            _ports = new FilterPorts(_handle, _logger);

            // Last: the callbacks need everything above.
            var events = (pw_filter_events*)
                _handle.AllocateListener((nuint)sizeof(pw_filter_events), out spa_hook* hook);
            FilterListener.FillEvents(events);
            Native.pw_filter_add_listener(
                _handle.Filter,
                hook,
                events,
                _handle.CreateCallbackData(this)
            );
        }
    }

    /// <summary>Raised when the filter goes from one state to another.</summary>
    public event EventHandler<PipeWireFilterStateChange>? StateChanged;

    /// <summary>
    /// Raised when the daemon sends the filter's node a command. <see cref="SpaNodeCommand.RequestProcess"/> asks a driver for
    /// a cycle (<see cref="TriggerCycle"/>).
    /// </summary>
    public event EventHandler<SpaNodeCommand>? CommandReceived;

    /// <summary>Gets the name of the filter's node.</summary>
    public string Name { get; }

    /// <summary>Gets the ports in the order they were added.</summary>
    public ImmutableArray<PipeWireFilterPort> Ports => _ports.All;

    /// <summary>Gets or sets what processes each cycle, null for nothing.</summary>
    /// <remarks>What it throws is kept in <see cref="LastProcessError"/>, and the cycle has no output.</remarks>
    public PipeWireFilterProcessHandler? ProcessCallback { get; set; }

    /// <summary>Gets the filter's node in the graph, null before it is connected.</summary>
    public uint? NodeId
    {
        get
        {
            if (!TryEnter(out PipeWireLoopLock held))
            {
                return null;
            }

            using (held)
            {
                unsafe
                {
                    uint id = Native.pw_filter_get_node_id(_handle.Filter);
                    return id == NativeConstants.PW_ID_ANY ? null : id;
                }
            }
        }
    }

    /// <summary>Gets the state of the filter, <see cref="PipeWireFilterState.Unconnected"/> once it is disposed.</summary>
    public PipeWireFilterState State
    {
        get
        {
            if (!TryEnter(out PipeWireLoopLock held))
            {
                return PipeWireFilterState.Unconnected;
            }

            using (held)
            {
                unsafe
                {
                    return Native.pw_filter_get_state(_handle.Filter, error: null);
                }
            }
        }
    }

    /// <summary>Gets a value indicating whether the filter drives the graph: asked for when it connects, decided by the daemon.</summary>
    public bool IsDriving
    {
        get
        {
            if (!TryEnter(out PipeWireLoopLock held))
            {
                return false;
            }

            using (held)
            {
                unsafe
                {
                    // Upstream reads the node without asking whether there is one, and the connect makes it.
                    return _options is not null && Native.pw_filter_is_driving(_handle.Filter);
                }
            }
        }
    }

    /// <summary>
    /// Gets the last exception <see cref="ProcessCallback"/> threw, null when it threw none. Nothing can be logged or rethrown on
    /// the realtime thread, so look here when a filter seems to do nothing.
    /// </summary>
    public Exception? LastProcessError => _faults.Last;

    /// <summary>Gets how many exceptions <see cref="ProcessCallback"/> threw.</summary>
    public long ProcessErrorCount => _faults.Count;

    /// <summary>Gets a value indicating whether the filter is gone or going.</summary>
    internal bool IsDisposed => _disposed;

    /// <summary>Adds a port for one channel of audio.</summary>
    /// <param name="direction">Whether the filter takes audio in or gives it out.</param>
    /// <param name="name">The name of the port.</param>
    /// <param name="properties">Further properties, such as <see cref="PipeWireKeys.AudioChannel"/>.</param>
    /// <returns>The port.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    /// <exception cref="PipeWireException">PipeWire refused the port.</exception>
    public PipeWireAudioPort AddAudioPort(
        SpaDirection direction,
        string name,
        IReadOnlyDictionary<string, string>? properties = null
    ) => Add(new PipeWireAudioPort(this, direction, name), properties);

    /// <summary>Adds a port for video.</summary>
    /// <param name="direction">Whether the filter takes frames in or gives them out.</param>
    /// <param name="name">The name of the port.</param>
    /// <param name="properties">Further properties.</param>
    /// <returns>The port.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    /// <exception cref="PipeWireException">PipeWire refused the port.</exception>
    public PipeWireVideoPort AddVideoPort(
        SpaDirection direction,
        string name,
        IReadOnlyDictionary<string, string>? properties = null
    ) => Add(new PipeWireVideoPort(this, direction, name), properties);

    /// <summary>Adds a port for MIDI or control events.</summary>
    /// <param name="direction">Whether the filter takes events in or gives them out.</param>
    /// <param name="name">The name of the port.</param>
    /// <param name="format">What the events are.</param>
    /// <param name="properties">Further properties.</param>
    /// <returns>The port.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    /// <exception cref="PipeWireException">PipeWire refused the port.</exception>
    public PipeWireEventPort AddEventPort(
        SpaDirection direction,
        string name,
        PipeWireEventFormat format,
        IReadOnlyDictionary<string, string>? properties = null
    ) =>
        Enum.IsDefined(format)
            ? Add(new PipeWireEventPort(this, direction, name, format), properties)
            : throw new ArgumentOutOfRangeException(nameof(format), format, message: null);

    /// <summary>Takes a port out of the graph. Its links go with it, those of the other ports stay.</summary>
    /// <param name="port">A port of this filter.</param>
    /// <returns>False when it was removed before.</returns>
    /// <exception cref="ArgumentException">The port belongs to another filter.</exception>
    /// <exception cref="PipeWireException">PipeWire refused it.</exception>
    public bool RemovePort(PipeWireFilterPort port)
    {
        ArgumentNullException.ThrowIfNull(port);
        if (port.Filter != this)
        {
            throw new ArgumentException("The port belongs to another filter.", nameof(port));
        }

        using PipeWireLoopLock _ = Enter();
        return _ports.Remove(port);
    }

    /// <summary>Joins the graph and waits until the daemon has made the filter's node.</summary>
    /// <param name="options">How to join, null for <see cref="PipeWireFilterOptions.Default"/>.</param>
    /// <param name="cancellationToken">Ends the wait; the filter still joins.</param>
    /// <returns>The node's id, to link it or to find its ports.</returns>
    /// <exception cref="InvalidOperationException">The filter has been connected before.</exception>
    /// <exception cref="PipeWireException">The daemon refused the filter.</exception>
    public async Task<uint> ConnectAsync(
        PipeWireFilterOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        Connect(options ?? PipeWireFilterOptions.Default);
        uint node = await _start.WaitForNodeIdAsync(cancellationToken).ConfigureAwait(false);
        LogConnected(Name, node, Ports.Length);
        return node;
    }

    /// <summary>Waits until the filter runs, which it does once a port is linked.</summary>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>A task that ends when the filter runs.</returns>
    /// <exception cref="InvalidOperationException">The filter is not connected.</exception>
    /// <exception cref="PipeWireException">The filter failed.</exception>
    public async Task WaitForStreamingAsync(CancellationToken cancellationToken = default)
    {
        EnterConnected().Dispose();
        await _start.WaitUntilRunningAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Pauses the filter or lets it process again. Its links stay.</summary>
    /// <param name="active">True to process.</param>
    /// <exception cref="InvalidOperationException">The filter is not connected.</exception>
    /// <exception cref="PipeWireException">PipeWire refused it.</exception>
    public void SetActive(bool active)
    {
        using PipeWireLoopLock _ = EnterConnected();
        unsafe
        {
            PipeWireException.ThrowIfFailed(
                Native.pw_filter_set_active(_handle.Filter, active),
                "pw_filter_set_active"
            );
        }
    }

    /// <summary>
    /// Runs a cycle now. Does nothing while the filter does not drive the graph (<see cref="IsDriving"/>), except for one with
    /// <see cref="PipeWireFilterOptions.RunsOnTrigger"/>, which completes its part of the current cycle.
    /// </summary>
    /// <exception cref="PipeWireException">PipeWire refused it.</exception>
    public void TriggerCycle()
    {
        if (!TryEnter(out PipeWireLoopLock held))
        {
            return;
        }

        using (held)
        {
            unsafe
            {
                // Upstream passes a request on to the driver otherwise, which most drivers refuse with a message in the
                // daemon's log.
                if (
                    _options is { } options
                    && (options.RunsOnTrigger || Native.pw_filter_is_driving(_handle.Filter))
                )
                {
                    PipeWireException.ThrowIfFailed(
                        Native.pw_filter_trigger_process(_handle.Filter),
                        "pw_filter_trigger_process"
                    );
                }
            }
        }
    }

    /// <summary>
    /// Puts the filter into its error state and tells the graph why, so a peer does not wait for media that will not come.
    /// </summary>
    /// <param name="result">A negative errno.</param>
    /// <param name="message">What went wrong.</param>
    /// <exception cref="InvalidOperationException">The filter is not connected.</exception>
    public void SetError(int result, string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        using PipeWireLoopLock held = EnterConnected();
        unsafe
        {
            _ = Native.pw_filter_set_error(_handle.Filter, result, message);
        }
    }

    /// <summary>Sets or removes properties of the filter's node.</summary>
    /// <param name="properties">The keys with their values; an empty value removes the key.</param>
    /// <returns>How many properties changed.</returns>
    /// <exception cref="ObjectDisposedException">The filter has been disposed.</exception>
    public int UpdateProperties(IReadOnlyDictionary<string, string> properties) =>
        UpdateProperties(properties, port: null);

    /// <summary>Takes the filter out of the graph.</summary>
    /// <exception cref="InvalidOperationException">Called from one of the filter's handlers.</exception>
    [SuppressMessage(
        "Design",
        "CA1065",
        Justification = "Going on would wait for the thread that is calling, or free what it still uses."
    )]
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        if (
            _processingThread == Environment.CurrentManagedThreadId
            || (_context.IsOnLoopThread && !_handle.IsInvalid)
        )
        {
            throw new InvalidOperationException(
                "A filter cannot be disposed from its own handlers."
            );
        }

        _disposed = true;
        _handle.Dispose();
        _start.Fail(new ObjectDisposedException(nameof(PipeWireFilter)));
    }

    /// <summary>Takes the filter out of the graph; the same as <see cref="Dispose"/>, for <see langword="await"/> <see langword="using"/>.</summary>
    /// <returns>A finished task.</returns>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>Sets or removes properties of the node or of a port.</summary>
    internal int UpdateProperties(
        IReadOnlyDictionary<string, string> properties,
        PipeWireFilterPort? port
    )
    {
        ArgumentNullException.ThrowIfNull(properties);
        var native = new NativeDictionary(properties);
        using PipeWireLoopLock _ = Enter();
        unsafe
        {
            // Not `port?.Native`: the .NET 10.0.1xx compiler rejects ?. over a pointer (CS8978).
            void* target = port is null ? null : port.Native;
            if (port is not null && target is null)
            {
                throw new InvalidOperationException($"Port '{port.Name}' has been removed.");
            }

            int changed = Native.pw_filter_update_properties(
                _handle.Filter,
                target,
                native.Pointer
            );
            GC.KeepAlive(native);
            PipeWireException.ThrowIfFailed(changed, "pw_filter_update_properties");
            return changed;
        }
    }

    /// <summary>One cycle, on the thread that processes.</summary>
    /// <safety>
    /// What the pointers lead to is valid for the length of the call, as it is in the callback this answers.
    /// </safety>
    internal unsafe void OnProcess(spa_io_position* position)
    {
        if (ProcessCallback is not { } callback || position is null)
        {
            return;
        }

        _processingThread = Environment.CurrentManagedThreadId;
        try
        {
            unsafe
            {
                callback(
                    this,
                    new PipeWireFilterCycle(
                        this,
                        PipeWireGraphClock.From(&position->clock),
                        PipeWireVideoGeometry.From(&position->video)
                    )
                );
            }
        }
        finally
        {
            _processingThread = 0;
        }
    }

    /// <summary>The graph hands over one of the areas it updates in place.</summary>
    /// <safety>The area stays valid until the filter announces another for the same id.</safety>
    internal unsafe void OnIoChanged(void* portData, SpaIoType id, void* area, uint size)
    {
        // The areas of the ports are pw_filter's own.
        if (portData is null && id == SpaIoType.Position)
        {
            unsafe
            {
                _ports.OnPosition(
                    size >= (uint)sizeof(spa_io_position) ? (spa_io_position*)area : null
                );
            }
        }
    }

    /// <summary>A param of the filter or of a port is set or withdrawn.</summary>
    /// <safety>
    /// What the pointers lead to is valid for the length of the call, as it is in the callback this answers.
    /// </safety>
    internal unsafe void OnParamChanged(void* portData, SpaParamType id, spa_pod* param)
    {
        if (portData is not null && param is not null && id == SpaParamType.Format)
        {
            unsafe
            {
                _ports.OnFormat(portData);
            }
        }
    }

    /// <summary>The filter's state changes.</summary>
    /// <safety>
    /// What the pointers lead to is valid for the length of the call, as it is in the callback this answers.
    /// </safety>
    internal unsafe void OnStateChanged(
        PipeWireFilterState old,
        PipeWireFilterState state,
        sbyte* error
    )
    {
        string? message;
        unsafe
        {
            message = error is null ? null : DaemonText.String(error);
        }

        LogStateChanged(Name, old, state, message);
        switch (state)
        {
            case PipeWireFilterState.Error:
                _start.Fail(
                    new PipeWireRequestRefusedException(
                        "pw_filter_connect",
                        0,
                        daemonMessage: message ?? $"filter '{Name}' reported no reason"
                    )
                );
                break;
            case PipeWireFilterState.Unconnected:
                _start.Fail(
                    new PipeWireConnectionClosedException(
                        "pw_filter",
                        -NativeLibc.EPIPE,
                        daemonMessage: message
                    )
                );
                break;
            case PipeWireFilterState.Paused or PipeWireFilterState.Streaming:
                // Upstream sets the node's id and then moves the filter to Paused (proxy_bound_props in filter.c).
                if (NodeId is { } node)
                {
                    _start.Bound(node);
                }

                if (state == PipeWireFilterState.Streaming)
                {
                    _start.Running();
                }

                break;
        }

        SafeCallback.Raise(
            StateChanged,
            this,
            new PipeWireFilterStateChange(old, state, message),
            LogHandlerFaulted
        );
    }

    /// <summary>The daemon sends the node a command.</summary>
    /// <safety>
    /// What the pointers lead to is valid for the length of the call, as it is in the callback this answers.
    /// </safety>
    internal unsafe void OnCommand(spa_command* command)
    {
        unsafe
        {
            // Commands for other objects use the same numbers for other things.
            if (command is not null && command->body.body.type == (uint)SpaType.CommandNode)
            {
                SafeCallback.Raise(
                    CommandReceived,
                    this,
                    (SpaNodeCommand)command->body.body.id,
                    LogHandlerFaulted
                );
            }
        }
    }

    /// <summary>Keeps what a cycle threw.</summary>
    internal void RecordFault(Exception exception) => _faults.Record(exception);

    /// <summary>Logs what a callback of this library threw, which must not reach the native caller.</summary>
    internal void OnCallbackFaulted(string callback, Exception exception) =>
        LogCallbackFaulted(Name, callback, exception);

    private PipeWireFilterHandle Create(IReadOnlyDictionary<string, string>? properties)
    {
        unsafe
        {
            pw_filter* filter;
            int error;
            fixed (byte* name = Encoding.UTF8.GetBytes(Name + '\0'))
            {
                filter = Native.pw_filter_new(
                    _context.CoreHandle,
                    (sbyte*)name,
                    NativeDictionary.CopyToProperties(
                        properties ?? ImmutableDictionary<string, string>.Empty
                    )
                );
                error = Marshal.GetLastSystemError();
            }

            if (filter is null)
            {
                throw new PipeWireInteropException("pw_filter_new", -error);
            }

            try
            {
                return new PipeWireFilterHandle(filter, _context.LoopOwner, _context.CoreOwner);
            }
            catch
            {
                // The context is being disposed, and nothing else knows this filter.
                Native.pw_filter_destroy(filter);
                throw;
            }
        }
    }

    private T Add<T>(T port, IReadOnlyDictionary<string, string>? properties)
        where T : PipeWireFilterPort
    {
        using PipeWireLoopLock _ = Enter();
        _ports.Add(port, properties);
        return port;
    }

    private void Connect(PipeWireFilterOptions options)
    {
        using PipeWireLoopLock _ = Enter();
        if (_options is not null)
        {
            throw new InvalidOperationException("The filter has been connected before.");
        }

        unsafe
        {
            PipeWireException.ThrowIfFailed(
                Native.pw_filter_connect(_handle.Filter, options.Flags, @params: null, n_params: 0),
                "pw_filter_connect"
            );
        }

        _options = options;
    }

    // For what only reads: false when the filter is disposed.
    private bool TryEnter(out PipeWireLoopLock held)
    {
        if (!_context.TryLock(out held))
        {
            return false;
        }

        if (!_handle.IsInvalid)
        {
            return true;
        }

        held.Dispose();
        held = default;
        return false;
    }

    private PipeWireLoopLock Enter()
    {
        ObjectDisposedException.ThrowIf(!TryEnter(out PipeWireLoopLock held), this);
        return held;
    }

    private PipeWireLoopLock EnterConnected()
    {
        PipeWireLoopLock held = Enter();
        if (_options is not null)
        {
            return held;
        }

        held.Dispose();
        throw new InvalidOperationException("The filter is not connected. Connect it first.");
    }

    [LoggerMessage(
        EventId = 1302,
        Level = LogLevel.Error,
        Message = "filter '{Name}': its {Callback} callback threw"
    )]
    private partial void LogCallbackFaulted(string name, string callback, Exception exception);

    [LoggerMessage(
        EventId = 1303,
        Level = LogLevel.Debug,
        Message = "filter '{Name}' is node {NodeId} with {PortCount} port(s)"
    )]
    private partial void LogConnected(string name, uint nodeId, int portCount);

    [LoggerMessage(
        EventId = 1304,
        Level = LogLevel.Debug,
        Message = "filter '{Name}' state {Old} -> {State} {Error}"
    )]
    private partial void LogStateChanged(
        string name,
        PipeWireFilterState old,
        PipeWireFilterState state,
        string? error
    );

    [LoggerMessage(
        EventId = 1305,
        Level = LogLevel.Error,
        Message = "a handler of a filter's event threw"
    )]
    private partial void LogHandlerFaulted(Exception exception);
}
