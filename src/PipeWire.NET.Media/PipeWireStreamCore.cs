#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Media;

/// <summary>
/// A native <c>pw_stream</c> and everything that can be asked of it. What the daemon sends goes to the
/// <see cref="PipeWireStream"/> that owns it.
/// </summary>
/// <remarks>
/// <para>
/// Every call into the stream holds the loop's lock (<see cref="Enter"/>). The lock is recursive, so the same methods work
/// from the callbacks, which already hold it.
/// </para>
/// <para>
/// Cycles run on the loop thread, like the callbacks that add and remove buffers; the owners keep their buffers in plain
/// collections because of that. <c>PW_STREAM_FLAG_RT_PROCESS</c> would move the cycles to the data loop, so
/// <see cref="Connect"/> refuses it. <see cref="PipeWireFilter"/> is the realtime surface.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1031",
    Justification = "An exception that leaves a native callback ends the process, so what the callback raised is recorded instead."
)]
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Maintainability",
    "CA1506",
    Justification = "Most of the types are the native structures of one stream."
)]
internal sealed partial class PipeWireStreamCore : IDisposable
{
    // SAFETY: the handle keeps the stream and the listener's memory, every call is made under the loop's lock or
    // on the loop, and strings and pods are pinned for it.
    private readonly PipeWireContext _context;
    private readonly PipeWireStream _owner;
    private readonly string _name;
    private readonly ILogger _logger;
    private readonly PipeWireStreamHandle _handle;

    private int _disposed;
    private bool _hasNode;

    /// <param name="context">A started context.</param>
    /// <param name="properties">The stream's properties.</param>
    /// <param name="name">The name of its node.</param>
    /// <param name="owner">Whom the daemon's messages go to.</param>
    internal PipeWireStreamCore(
        PipeWireContext context,
        IReadOnlyDictionary<string, string> properties,
        string name,
        PipeWireStream owner
    )
    {
        _context = context;
        _owner = owner;
        _name = name;
        _logger = context.LoggerFactory.CreateLogger($"PipeWire.NET.{name}");
        Cycles = new StreamCycles(this, _logger);
        Buffers = new StreamBuffers(this, owner, _logger);
        Events = new StreamEvents(this, owner, name, _logger);

        _handle = Create(properties);
    }

    /// <summary>Gets how the stream starts.</summary>
    internal NodeStart Start { get; } = new();

    /// <summary>Gets the cycles of the stream.</summary>
    internal StreamCycles Cycles { get; }

    /// <summary>Gets the buffers of the stream.</summary>
    internal StreamBuffers Buffers { get; }

    /// <summary>Gets the controls of the stream.</summary>
    internal StreamControls Controls { get; } = new();

    /// <summary>Gets what the daemon's messages do.</summary>
    internal StreamEvents Events { get; }

    /// <summary>Gets the signal that the queue has played out.</summary>
    internal LoopSignal Drained { get; } = new();

    /// <summary>Gets the node the stream was connected to, or <c>PW_ID_ANY</c>.</summary>
    internal uint TargetNodeId { get; private set; }

    /// <summary>Gets what the handlers threw.</summary>
    internal HandlerFaults Faults { get; } = new();

    /// <summary>Gets a value indicating whether the stream has a node, which the connect makes.</summary>
    /// <remarks>
    /// Upstream reads the node and the data loop without asking whether there are any (pw_stream_is_driving in stream.c), and
    /// handlers already run before the connect has succeeded.
    /// </remarks>
    internal bool HasNode => Volatile.Read(ref _hasNode);

    /// <summary>Gets a value indicating whether the stream is gone or going.</summary>
    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Gets a value indicating whether this is the thread the callbacks run on.</summary>
    internal bool IsOnLoopThread => _context.IsOnLoopThread;

    /// <summary>Gets the stream, for what runs under its loop's lock already.</summary>
    /// <safety>
    /// The pointer is valid while the handle is: the caller holds the loop's lock, or is on the loop.
    /// </safety>
    internal unsafe pw_stream* Stream
    {
        get
        {
            unsafe
            {
                return _handle.Stream;
            }
        }
    }

    /// <summary>Gets what native callbacks get to find this object by (<see cref="StreamListener.Resolve"/>).</summary>
    /// <safety>Valid as user data until the stream's handle is released.</safety>
    internal unsafe void* CallbackData { get; private set; }

    /// <summary>Gets the stream's node, null until the daemon has made one.</summary>
    internal uint? NodeId
    {
        get
        {
            using StreamAccess access = Enter();
            if (!access.IsOpen)
            {
                return null;
            }

            unsafe
            {
                uint id = Native.pw_stream_get_node_id(access.Stream);
                return id == NativeConstants.PW_ID_ANY ? null : id;
            }
        }
    }

    /// <summary>Gets a value indicating whether cycles happen on request.</summary>
    internal bool IsLazy
    {
        get
        {
            using StreamAccess access = Enter();
            unsafe
            {
                return access.IsOpen && HasNode && Native.pw_stream_is_lazy(access.Stream);
            }
        }
    }

    /// <summary>Gets the clock of the stream and what it holds, null when it cannot be read.</summary>
    internal PipeWireStreamTime? Time
    {
        get
        {
            using StreamAccess access = Enter();
            unsafe
            {
                return access.IsOpen ? StreamClock.Read(access.Stream)?.ToStreamTime() : null;
            }
        }
    }

    /// <summary>Destroys the stream.</summary>
    /// <exception cref="InvalidOperationException">Called from a callback of the stream.</exception>
    public void Dispose()
    {
        // The callback's own frame still uses the stream: a cycle queues its buffer after the handler returns.
        if (IsOnLoopThread)
        {
            throw new InvalidOperationException(
                "A stream cannot be disposed from its own callback, which still uses it. "
                    + "Signal your own code from the handler and dispose there."
            );
        }

        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        unsafe
        {
            pw_stream* stream = _handle.Stream;
            if (_context.TryLock(out PipeWireLoopLock held))
            {
                using (held)
                {
                    Cycles.StopTimer(stream);
                }
            }

            if (HasNode)
            {
                StreamCycles.Flush(stream);
            }
        }

        // Disconnects and destroys under the loop lock, whichever of stream and context is disposed first.
        _handle.Dispose();
        FailWaits(new ObjectDisposedException(_owner.GetType().FullName));
    }

    /// <summary>Refuses <c>PW_STREAM_FLAG_RT_PROCESS</c>, which would run the cycles on another thread than the callbacks.</summary>
    /// <param name="flags">How a stream is to be connected.</param>
    /// <exception cref="ArgumentException">The flag is set.</exception>
    internal static void RequireLoopThreadProcess(PipeWireStreamFlags flags)
    {
        if (flags.HasFlag(PipeWireStreamFlags.RtProcess))
        {
            throw new ArgumentException(
                "These streams process on the loop thread; RT_PROCESS would race their buffers.",
                nameof(flags)
            );
        }
    }

    /// <summary>The stream under the loop lock, closed when the stream or its context is gone.</summary>
    internal StreamAccess Enter()
    {
        if (IsDisposed || !_context.TryLock(out PipeWireLoopLock held))
        {
            return default;
        }

        // Asked again under the lock: it may have been disposed while this waited.
        if (IsDisposed)
        {
            held.Dispose();
            return default;
        }

        unsafe
        {
            return new StreamAccess(held, _handle.Stream);
        }
    }

    /// <summary>Asks the daemon to connect the stream. What comes of it arrives as state changes.</summary>
    /// <param name="direction">Whether the stream takes media in or gives it out.</param>
    /// <param name="targetNodeId">The node to link to, or <c>PW_ID_ANY</c>.</param>
    /// <param name="flags">How to connect.</param>
    /// <param name="parameters">The formats offered, most preferred first, and a Capability param where one is wanted.</param>
    /// <param name="cancellationToken">Gives up before the request is sent.</param>
    internal void Connect(
        SpaDirection direction,
        uint targetNodeId,
        PipeWireStreamFlags flags,
        ImmutableArray<SpaObject> parameters,
        CancellationToken cancellationToken
    )
    {
        RequireLoopThreadProcess(flags);
        using Activity? span = PipeWireDiagnostics.Source.StartActivity("pipewire.stream.connect");
        span?.SetTag("pipewire.stream.name", _name);
        span?.SetTag("pipewire.stream.direction", direction.ToString());
        span?.SetTag("pipewire.target.node", targetNodeId);
        TargetNodeId = targetNodeId;

        var pods = new NativePods(parameters);
        using StreamAccess access = EnterOrThrow(cancellationToken);
        unsafe
        {
            int result = Native.pw_stream_connect(
                access.Stream,
                direction,
                targetNodeId,
                flags,
                pods.Pointer,
                pods.Count
            );
            GC.KeepAlive(pods);
            PipeWireException.ThrowIfFailed(result, "pw_stream_connect");
            Volatile.Write(ref _hasNode, value: true);
        }
    }

    /// <summary>Sends params: buffer requirements once a format is set, or other formats to negotiate again.</summary>
    /// <param name="parameters">The params.</param>
    /// <returns>Zero or more, or a negative errno when they were refused or the stream is gone.</returns>
    internal int UpdateParameters(ImmutableArray<SpaObject> parameters)
    {
        var pods = new NativePods(parameters);
        using StreamAccess access = Enter();
        if (!access.IsOpen || pods.Count == 0)
        {
            return -NativeLibc.EINVAL;
        }

        unsafe
        {
            int result = Native.pw_stream_update_params(access.Stream, pods.Pointer, pods.Count);
            GC.KeepAlive(pods);
            return result;
        }
    }

    /// <summary>Starts a stream that was connected inactive.</summary>
    internal void Activate()
    {
        using StreamAccess access = Enter();
        if (access.IsOpen)
        {
            unsafe
            {
                PipeWireException.ThrowIfFailed(
                    Native.pw_stream_set_active(access.Stream, active: true),
                    "pw_stream_set_active"
                );
            }
        }
    }

    /// <summary>Puts the stream into its error state.</summary>
    /// <param name="result">A negative errno.</param>
    /// <param name="message">What went wrong.</param>
    /// <param name="cancellationToken">Gives up before the call.</param>
    internal void SetError(int result, string message, CancellationToken cancellationToken)
    {
        using StreamAccess access = EnterOrThrow(cancellationToken);
        unsafe
        {
            Native.pw_stream_set_error(access.Stream, result, message);
        }
    }

    /// <summary>Plays faster or slower, 1 being neither.</summary>
    /// <param name="rate">The factor.</param>
    /// <param name="cancellationToken">Gives up before the call.</param>
    /// <returns>Whether the stream has a resampler to do it.</returns>
    internal bool TrySetRate(double rate, CancellationToken cancellationToken)
    {
        using StreamAccess access = EnterOrThrow(cancellationToken);
        unsafe
        {
            // It refuses for one reason: there is no rate match area, which the resampler brings.
            return Native.pw_stream_set_rate(access.Stream, rate) >= 0;
        }
    }

    /// <summary>Tells the graph what latency the stream adds. Upstream's rtp and tunnel modules send both kinds together.</summary>
    /// <param name="latency">The latency.</param>
    /// <param name="process">The latency per cycle, null for none.</param>
    /// <param name="cancellationToken">Gives up before the call.</param>
    internal void AnnounceLatency(
        PipeWireLatency latency,
        PipeWireProcessLatency? process,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(IsDisposed, _owner);
        _ = UpdateParameters(
            process is null
                ? [latency.ToParameter()]
                : [latency.ToParameter(), process.ToParameter()]
        );
    }

    /// <summary>Sets or removes properties of the running stream.</summary>
    /// <param name="properties">The keys with their values; an empty value removes the key.</param>
    /// <returns>How many changed.</returns>
    internal int UpdateProperties(IReadOnlyDictionary<string, string> properties)
    {
        var dictionary = new NativeDictionary(properties);
        using StreamAccess access = EnterOrThrow(CancellationToken.None);
        unsafe
        {
            int changed = Native.pw_stream_update_properties(access.Stream, dictionary.Pointer);
            GC.KeepAlive(dictionary);
            return changed;
        }
    }

    /// <summary>Sets a control.</summary>
    /// <remarks>
    /// As the <c>Props</c> object <c>pw_stream_set_control</c> would build from its variadic arguments (stream.c), which
    /// cannot be called safely from here: a Float for one value, an Array of them for several.
    /// </remarks>
    /// <param name="key">What it controls.</param>
    /// <param name="values">One value, or one per channel.</param>
    /// <param name="cancellationToken">Gives up before the call.</param>
    internal void SetControl(
        SpaKey key,
        ReadOnlySpan<float> values,
        CancellationToken cancellationToken
    )
    {
        SpaValue value =
            values.Length == 1 ? new SpaFloat(values[0]) : SpaObjectValues.Array(values);
        byte[] pod = SpaPod.ToBytes(
            new SpaObject(SpaType.ObjectProps, SpaParamType.Props, [new(key, value)])
        );
        using StreamAccess access = EnterOrThrow(cancellationToken);
        unsafe
        {
            fixed (byte* pinned = pod)
            {
                int result = Native.pw_stream_set_param(
                    access.Stream,
                    (uint)SpaParamType.Props,
                    (spa_pod*)pinned
                );
                PipeWireException.ThrowIfFailed(result, "pw_stream_set_param");
            }
        }
    }

    /// <summary>Plays out what is queued and waits for the end of it.</summary>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <exception cref="PipeWireInteropException">The stream refused.</exception>
    internal async Task DrainAsync(CancellationToken cancellationToken)
    {
        Task drained;
        using (StreamAccess access = EnterOrThrow(cancellationToken))
        {
            drained = Drained.NextAsync();
            unsafe
            {
                PipeWireException.ThrowIfFailed(
                    Native.pw_stream_flush(access.Stream, drain: true),
                    "pw_stream_flush"
                );
            }
        }

        await drained.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Signals a release point; a refusal is logged.</summary>
    /// <param name="release">The release point, or none.</param>
    internal void Signal(SyncRelease release)
    {
        if (!release.Signal())
        {
            LogReleaseSignalFailed();
        }
    }

    /// <summary>Ends every wait for the stream.</summary>
    /// <param name="exception">Why.</param>
    internal void FailWaits(Exception exception)
    {
        Start.Fail(exception);
        Drained.Fail(exception);
        Cycles.Fail(exception);
    }

    // The native stream with its listener.
    private PipeWireStreamHandle Create(IReadOnlyDictionary<string, string> properties)
    {
        byte[] name = Encoding.UTF8.GetBytes(_name + '\0');
        using PipeWireLoopLock _ = _context.Lock();
        unsafe
        {
            pw_stream* stream;
            int error;
            fixed (byte* pinned = name)
            {
                stream = Native.pw_stream_new(
                    _context.CoreHandle,
                    (sbyte*)pinned,
                    NativeDictionary.CopyToProperties(properties)
                );
                error = Marshal.GetLastSystemError();
            }

            if (stream is null)
            {
                throw new PipeWireInteropException("pw_stream_new", -error);
            }

            PipeWireStreamHandle handle;
            try
            {
                handle = new PipeWireStreamHandle(stream, _context.LoopOwner, _context.CoreOwner);
            }
            catch
            {
                // The context is being disposed, and nothing else knows this stream.
                Native.pw_stream_destroy(stream);
                throw;
            }

            CallbackData = handle.CreateCallbackData(this);
            var events = (pw_stream_events*)
                handle.AllocateListener((nuint)sizeof(pw_stream_events), out spa_hook* hook);
            StreamListener.FillEvents(events);
            Native.pw_stream_add_listener(stream, hook, events, CallbackData);
            return handle;
        }
    }

    // For what makes no sense any more on a disposed stream.
    private StreamAccess EnterOrThrow(CancellationToken cancellationToken)
    {
        // Before the lock, which can take as long as a callback runs.
        cancellationToken.ThrowIfCancellationRequested();
        StreamAccess access = Enter();
        ObjectDisposedException.ThrowIf(!access.IsOpen, _owner);
        return access;
    }

    [LoggerMessage(
        EventId = 2013,
        Level = LogLevel.Warning,
        Message = "signalling a frame's release point was refused; the producer waits until its release timeout for that buffer"
    )]
    private partial void LogReleaseSignalFailed();
}
