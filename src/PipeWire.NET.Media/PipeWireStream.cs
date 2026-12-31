#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Media;

/// <summary>
/// A stream of audio or video in the graph: what <see cref="PipeWireAudioCapture"/>, <see cref="PipeWireAudioOutput"/>,
/// <see cref="PipeWireVideoCapture"/> and <see cref="PipeWireVideoOutput"/> have in common.
/// </summary>
/// <remarks>
/// <para>
/// A stream connects once and disposal is final. For another device or format, make another stream.
/// </para>
/// <para>
/// Events are raised on the context's loop thread, one at a time. What a handler throws is not lost:
/// <see cref="LastProcessError"/> has it. A handler cannot dispose the stream it is called by.
/// </para>
/// <para>
/// Dispose every stream. The daemon refers to it weakly, so a stream the application lets go of is collected and just stops.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1003",
    Justification = "The event hands over one value, and EventHandler<T> takes any type: a class around it would only be unwrapped again."
)]
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Naming",
    "CA1711",
    Justification = "A stream is what PipeWire calls a connection that carries media."
)]
public abstract class PipeWireStream : IDisposable, IAsyncDisposable
{
    private readonly PipeWireContext _context;
    private PipeWireStreamCore? _core;
    private bool _disposed;

    private protected PipeWireStream(PipeWireContext context, string name)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(name);
        _context = context;
        Name = name;
        Logger = context.LoggerFactory.CreateLogger($"PipeWire.NET.{name}");
    }

    /// <summary>Raised when the stream goes from one state to another.</summary>
    public event EventHandler<PipeWireStreamStateChange>? StateChanged;

    /// <summary>
    /// Raised when the daemon sends the stream's node a command. <see cref="SpaNodeCommand.Suspend"/> says why a stream
    /// stopped, <see cref="SpaNodeCommand.RequestProcess"/> asks a lazy driver for a cycle.
    /// </summary>
    public event EventHandler<SpaNodeCommand>? CommandReceived;

    /// <summary>Gets the name of the stream's node.</summary>
    public string Name { get; }

    /// <summary>
    /// Gets or initializes properties for the node besides the ones the stream sets, which they replace: <c>media.role</c>, for one, or tags
    /// like <c>media.title</c>. <see cref="UpdateProperties"/> changes them later.
    /// </summary>
    public IReadOnlyDictionary<string, string>? ExtraProperties { get; init; }

    /// <summary>
    /// Gets the stream's node in the graph, null until the daemon has made it: <see cref="WaitForNodeIdAsync"/> waits for that.
    /// </summary>
    public uint? NodeId => _core?.NodeId;

    /// <summary>Gets a value indicating whether the stream drives the graph: asked for when it connects, decided by the daemon.</summary>
    public bool IsDriving => _core?.Cycles.IsDriving ?? false;

    /// <summary>
    /// Gets a value indicating whether the graph runs cycles on request only. A driver then answers <see cref="SpaNodeCommand.RequestProcess"/>
    /// instead of pacing itself.
    /// </summary>
    public bool IsLazy => _core?.IsLazy ?? false;

    /// <summary>
    /// Gets or sets how often a stream that drives the graph runs a cycle by itself, on the loop it processes on; null, the default, for
    /// never. Can be set before the stream runs.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The interval is not positive.</exception>
    public TimeSpan? DriveInterval
    {
        get;
        set
        {
            if (value is { } interval)
            {
                ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(
                    interval,
                    TimeSpan.Zero,
                    nameof(value)
                );
            }

            field = value;
            _core?.Cycles.DriveInterval = value;
        }
    }

    /// <summary>Gets what the stream holds, null when it cannot be read. <see cref="PipeWireRateController"/> steers by it.</summary>
    public PipeWireStreamQueue? Queue => Time?.Queue;

    /// <summary>Gets the stream's position, its latency to the hardware and what it holds; null when they cannot be read.</summary>
    public PipeWireStreamTime? Time => _core?.Time;

    /// <summary>
    /// Gets the clock of the graph in the last cycle, null before there was one. Streams of one graph share it, so audio and
    /// video line up on it.
    /// </summary>
    public PipeWireGraphClock? GraphClock => _core?.Cycles.GraphClock;

    /// <summary>Gets what the graph's resampler does for the stream, null when nothing resamples it.</summary>
    public PipeWireRateMatch? RateMatch => _core?.Cycles.RateMatch;

    /// <summary>Gets the controls of the stream, volume for one, as the daemon last reported them.</summary>
    public ImmutableArray<PipeWireStreamControl> Controls => _core?.Controls.All ?? [];

    /// <summary>
    /// Gets the last exception one of the stream's handlers threw, null when none did. Handlers run on the thread that processes
    /// media, where nothing can be logged or rethrown, so look here when a stream seems to do nothing.
    /// </summary>
    public Exception? LastProcessError => _core?.Faults.Last;

    /// <summary>Gets how many exceptions the stream's handlers threw.</summary>
    public long ProcessErrorCount => _core?.Faults.Count ?? 0;

    // What the daemon sends, on the loop thread with the loop's lock held.

    /// <summary>Gets a value indicating whether a backlog is skipped to its newest buffer, as live video wants it.</summary>
    internal virtual bool WantsNewestOnly => false;

    private protected ILogger Logger { get; }

    // For orders, which make no sense without a stream; what only reads answers without one.
    private protected PipeWireStreamCore Core
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _core
                ?? throw new InvalidOperationException(
                    "The stream is not connected. Connect it first."
                );
        }
    }

    private protected PipeWireStreamCore? CoreOrNull => _core;

    /// <summary>Waits until the format is negotiated and the stream runs.</summary>
    /// <param name="cancellationToken">Ends the wait; the stream goes on negotiating.</param>
    /// <returns>A task that ends when the stream runs.</returns>
    /// <exception cref="InvalidOperationException">The stream is not connected.</exception>
    /// <exception cref="PipeWireException">The stream failed.</exception>
    public Task WaitForStreamingAsync(CancellationToken cancellationToken = default) =>
        Core.Start.WaitUntilRunningAsync(cancellationToken);

    /// <summary>Waits until the daemon has made the stream's node, to link it or to find its ports.</summary>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>The node's id.</returns>
    /// <exception cref="InvalidOperationException">The stream is not connected.</exception>
    /// <exception cref="PipeWireException">The stream failed.</exception>
    public Task<uint> WaitForNodeIdAsync(CancellationToken cancellationToken = default) =>
        Core.Start.WaitForNodeIdAsync(cancellationToken);

    /// <summary>
    /// Runs a cycle now, on any thread. Does nothing while the stream does not drive the graph (<see cref="IsDriving"/>).
    /// </summary>
    public void TriggerCycle() => _core?.Cycles.Trigger();

    /// <summary>Runs a cycle and waits until it has ended.</summary>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>A task that ends with the cycle.</returns>
    /// <exception cref="InvalidOperationException">The stream is not connected or does not drive the graph.</exception>
    public Task RunCycleAsync(CancellationToken cancellationToken = default) =>
        Core.Cycles.RunAsync(cancellationToken);

    /// <summary>
    /// Puts the stream into its error state and tells the graph why, so a peer does not wait for media that will not come.
    /// </summary>
    /// <param name="result">A negative errno.</param>
    /// <param name="message">What went wrong.</param>
    /// <param name="cancellationToken">Gives up while the loop is busy.</param>
    /// <exception cref="InvalidOperationException">The stream is not connected.</exception>
    public void SetError(int result, string message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        Core.SetError(result, message, cancellationToken);
    }

    /// <summary>Sets or removes properties of the running stream.</summary>
    /// <param name="properties">The keys with their values; an empty value removes the key.</param>
    /// <returns>How many properties changed.</returns>
    /// <exception cref="InvalidOperationException">The stream is not connected.</exception>
    public int UpdateProperties(IReadOnlyDictionary<string, string> properties)
    {
        ArgumentNullException.ThrowIfNull(properties);
        return Core.UpdateProperties(properties);
    }

    /// <summary>A control of the stream, null when it has no such one.</summary>
    /// <param name="key">What it controls, such as <see cref="SpaProp.Volume"/>.</param>
    /// <returns>The control.</returns>
    public PipeWireStreamControl? GetControl(SpaKey key) => _core?.Controls.Find(key);

    /// <summary>Sets a control. The daemon applies it with the next cycle and then reports it in <see cref="Controls"/>.</summary>
    /// <param name="key">What it controls, such as <see cref="SpaProp.Volume"/>.</param>
    /// <param name="values">One value, or one per channel.</param>
    /// <param name="cancellationToken">Gives up while the loop is busy.</param>
    /// <exception cref="ArgumentException">There is no value.</exception>
    /// <exception cref="InvalidOperationException">The stream is not connected.</exception>
    public void SetControl(
        SpaKey key,
        ReadOnlySpan<float> values,
        CancellationToken cancellationToken = default
    )
    {
        if (values.IsEmpty)
        {
            throw new ArgumentException("A control needs at least one value.", nameof(values));
        }

        Core.SetControl(key, values, cancellationToken);
    }

    /// <summary>
    /// Plays slightly faster or slower than the graph, to follow a clock outside it, such as that of a network sender.
    /// <see cref="PipeWireRateController"/> computes smooth corrections.
    /// </summary>
    /// <param name="rate">The factor, 1 for the graph's own speed.</param>
    /// <param name="cancellationToken">Gives up while the loop is busy.</param>
    /// <returns>
    /// False when nothing resamples the stream: it is not linked yet, or its format has the graph's rate
    /// (<see cref="RateMatch"/> is null).
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="rate"/> is not a positive number.</exception>
    /// <exception cref="InvalidOperationException">The stream is not connected.</exception>
    public bool TrySetRate(double rate, CancellationToken cancellationToken = default)
    {
        if (!double.IsFinite(rate) || rate <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(rate),
                rate,
                "The rate is a positive factor."
            );
        }

        return Core.TrySetRate(rate, cancellationToken);
    }

    /// <summary>
    /// Tells the graph what latency the application adds, a network queue or an encoder for example, so the graph can keep
    /// audio and video together.
    /// </summary>
    /// <param name="latency">The latency.</param>
    /// <param name="processLatency">The latency that grows with the length of a cycle, null for none.</param>
    /// <param name="cancellationToken">Gives up while the loop is busy.</param>
    /// <exception cref="InvalidOperationException">The stream is not connected.</exception>
    public void AnnounceLatency(
        PipeWireLatency latency,
        PipeWireProcessLatency? processLatency = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(latency);
        Core.AnnounceLatency(latency, processLatency, cancellationToken);
    }

    /// <summary>Disconnects the stream.</summary>
    /// <exception cref="InvalidOperationException">Called from one of the stream's handlers.</exception>
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Disconnects the stream; the same as <see cref="Dispose()"/>, for <see langword="await"/> <see langword="using"/>.</summary>
    /// <returns>A finished task.</returns>
    public ValueTask DisposeAsync()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    /// <summary>A buffer was skipped because a newer one had already arrived.</summary>
    internal virtual void OnBufferSkipped() { }

    /// <summary>A cycle has a buffer: read from it, or fill it. It is queued afterwards, even when this throws.</summary>
    /// <param name="data">The first block of the buffer.</param>
    /// <param name="buffer">The buffer, with its metadata.</param>
    /// <param name="clock">The time of the cycle.</param>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal abstract unsafe void OnBuffer(spa_data* data, pw_buffer* buffer, in StreamClock clock);

    /// <summary>A format was agreed on, or withdrawn.</summary>
    /// <param name="param">The format, null when nothing negotiated before holds any more.</param>
    internal abstract void OnFormat(SpaObject? param);

    /// <summary>
    /// The format of <see cref="OnFormat"/> is in place: the time to say what the buffers have to be. By default they carry
    /// a header, for the presentation time.
    /// </summary>
    internal virtual void OnFormatSet() =>
        _ = CoreOrNull?.UpdateParameters([SpaBufferParameters.Header]);

    /// <summary>
    /// The peer's capabilities. A stream connected inactive announces its formats and activates here, as upstream's
    /// video-src-fixate.c and video-play-fixate.c do. It comes whatever the peer: pw_stream makes one up for a peer without
    /// capabilities (emit_dummy_peer_capability in stream.c).
    /// </summary>
    /// <param name="param">The capabilities, null when they cannot be read.</param>
    internal virtual void OnPeerCapability(SpaObject? param) { }

    /// <summary>A buffer joined the pool. A producer with memory of its own gives it here.</summary>
    /// <param name="buffer">The buffer.</param>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal virtual unsafe void OnAddBuffer(pw_buffer* buffer) { }

    /// <summary>A buffer leaves the pool, and is freed after this returns.</summary>
    /// <param name="buffer">The buffer.</param>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal virtual unsafe void OnRemoveBuffer(pw_buffer* buffer) { }

    /// <summary>The stream went from one state to another.</summary>
    /// <param name="change">Which.</param>
    internal virtual void OnStateChanged(PipeWireStreamStateChange change) =>
        StateChanged?.Invoke(this, change);

    /// <summary>The daemon sent the node a command.</summary>
    /// <param name="command">The command.</param>
    internal void OnCommand(SpaNodeCommand command) => CommandReceived?.Invoke(this, command);

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1063",
        Justification = "Only the streams of this library override it."
    )]
    private protected virtual void Dispose(bool disposing)
    {
        _core?.Dispose();
        _disposed = true;
    }

    /// <summary>Connects.</summary>
    /// <param name="direction">Whether the stream takes media in or gives it out.</param>
    /// <param name="media">What kind of media.</param>
    /// <param name="target">What to connect to.</param>
    /// <param name="flags">How to connect.</param>
    /// <param name="parameters">The formats offered, and a Capability param where one is wanted.</param>
    /// <param name="cancellationToken">Gives up before the request is sent.</param>
    private protected void Connect(
        SpaDirection direction,
        StreamMediaType media,
        PipeWireTarget target,
        PipeWireStreamFlags flags,
        ImmutableArray<SpaObject> parameters,
        CancellationToken cancellationToken
    )
    {
        RequireUnconnected();
        var core = new PipeWireStreamCore(
            _context,
            StreamProperties.For(direction, media, Name, target, ExtraProperties),
            Name,
            this
        );

        // In place before the request: the daemon's answers can arrive on the loop thread before it returns.
        if (Interlocked.CompareExchange(ref _core, core, comparand: null) is not null)
        {
            core.Dispose();
            RequireUnconnected();
        }

        try
        {
            core.Cycles.DriveInterval = DriveInterval;
            core.Connect(direction, target.NativeId, flags, parameters, cancellationToken);
        }
        catch
        {
            // A connect that failed can be tried again.
            _core = null;
            core.Dispose();
            throw;
        }
    }

    /// <summary>Refuses a second connect.</summary>
    private protected void RequireUnconnected()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_core is not null)
        {
            throw new InvalidOperationException(
                "The stream is connected already. Make another stream for another connection."
            );
        }
    }
}
