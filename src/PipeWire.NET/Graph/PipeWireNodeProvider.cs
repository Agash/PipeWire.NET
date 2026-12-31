#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Graph;

/// <summary>
/// A node this process implements itself, published into the graph.
/// </summary>
/// <remarks>
/// <para>
/// The layer below <c>pw_stream</c>. A stream is a node libpipewire implements on the application's
/// behalf, with libpipewire's policy about formats, buffers and scheduling baked in; exporting means
/// being the node, and answering the graph's questions directly. That is what upstream's
/// <c>export-source</c> and <c>export-sink</c> examples do, and what a virtual device needs.
/// </para>
/// <para>
/// The technique is not new here even though the interface is: every <c>pw_*_events</c> struct this
/// library already fills is a table of function pointers, and <c>pw_stream</c> is itself an
/// implementation of this same <c>spa_node</c> interface (upstream <c>stream.c</c>). What differs is
/// that the graph calls in rather than out, several of the calls happen on the realtime thread, and
/// the buffer-negotiation state machine is the implementer's to run.
/// </para>
/// <para>
/// Of the fifteen methods on <c>spa_node_methods</c>, the eight upstream's export examples implement
/// are the ones a source or sink needs; the rest stay null, which the graph reads as unsupported.
/// </para>
/// </remarks>
/// <param name="context">The context to publish on.</param>
/// <param name="name">The node's name, as the graph shows it.</param>
/// <param name="format">The format the node prefers.</param>
/// <param name="direction">
/// <see cref="SpaDirection.Output"/> for a source the graph reads from, <see cref="SpaDirection.Input"/> for a sink it
/// writes to.
/// </param>
/// <param name="properties">Extra node properties, such as <c>media.class</c>.</param>
/// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
[SupportedOSPlatform("linux")]
public sealed partial class PipeWireNodeProvider(
    PipeWireContext context,
    string name,
    PipeWireExportedFormat format,
    SpaDirection direction = SpaDirection.Output,
    IReadOnlyDictionary<string, string>? properties = null
) : PipeWireProvider(context, name)
{
    // SAFETY: the graph calls with areas, buffers and pods that are valid for the call or until it replaces them,
    // and the node is withdrawn before its memory is freed.
    private readonly ILogger _logger = context.LoggerFactory.CreateLogger<PipeWireNodeProvider>();
    private readonly NodeCycle _cycle = new(direction);
    private readonly HandlerFaults _faults = new();

    // A follower's node info is where the adapter learns them, on every emission (module-adapter's info_event).
    private readonly ImmutableDictionary<string, string> _properties = (
        properties ?? ImmutableDictionary<string, string>.Empty
    )
        .ToImmutableDictionary(StringComparer.Ordinal)
        .SetItem(PipeWireKeys.NodeName, name);

    [SuppressMessage(
        "Usage",
        "CA2213",
        Justification = "The handle of the exported object owns it and disposes it."
    )]
    private NativeInterface? _served;

    // What the graph wants to be called on. A null `ready` is how a node asks for synchronous operation, and buffers are
    // reused through the port's io area, so `xrun` is the only one this node calls.
    private unsafe spa_node_callbacks* _callbacks;
    private unsafe void* _callbacksData;

    /// <summary>Gets or sets what fills (a source) or reads (a sink) one cycle's buffer.</summary>
    /// <remarks>Set it before publishing: a source without one is silent.</remarks>
    public PipeWireNodeProcessHandler? ProcessCallback { get; set; }

    /// <summary>Gets the format this node offers.</summary>
    public PipeWireExportedFormat OfferedFormat { get; } =
        format ?? throw new ArgumentNullException(nameof(format));

    /// <summary>Gets the format the peer settled on, or null before negotiation.</summary>
    public PipeWireExportedFormat? NegotiatedFormat { get; private set; }

    /// <summary>Gets how many buffers the peer allocated, or 0 before it did.</summary>
    public int BufferCount => _cycle.BufferCount;

    /// <summary>Gets a value indicating whether the graph has driven at least one cycle through this node.</summary>
    /// <remarks>
    /// True from the first cycle, whether or not anything was produced. Together with <see cref="HasProcessed"/> it tells
    /// the two reasons a node is quiet apart: never scheduled, or scheduled and producing nothing.
    /// </remarks>
    public bool HasBeenScheduled => _cycle.HasRun;

    /// <summary>Gets a value indicating whether a source has produced data, or a sink has been handed some.</summary>
    public bool HasProcessed => _cycle.HasProcessed;

    /// <summary>Gets the last exception a process cycle threw, or null if none has.</summary>
    /// <remarks>
    /// A process callback cannot let an exception reach its native caller, so one is recorded here
    /// rather than thrown. Tests and callers read it to turn a dropped cycle into a diagnosable
    /// failure instead of a stream that merely goes quiet.
    /// </remarks>
    public Exception? LastProcessError => _faults.Last;

    /// <summary>Gets how many cycles threw.</summary>
    public long ProcessErrorCount => _faults.Count;

    /// <summary>Gets the last exception one of this node's own graph callbacks threw, or null if none has.</summary>
    /// <remarks>
    /// Kept apart from <see cref="LastProcessError"/> because the two mean different things: that
    /// one is the caller's handler failing, this one is this library failing to answer the graph.
    /// A node that negotiates oddly or never starts is usually explained here.
    /// </remarks>
    public Exception? LastCallbackError { get; private set; }

    /// <summary>Gets the format buffers are sized for: the one agreed on, or before that the one offered.</summary>
    internal PipeWireExportedFormat CurrentFormat => NegotiatedFormat ?? OfferedFormat;

    /// <summary>Tells the graph this node missed a cycle.</summary>
    /// <param name="trigger">When the xrun happened, on the graph's clock.</param>
    /// <param name="delay">How long the node was late by.</param>
    /// <exception cref="ArgumentOutOfRangeException">A time is negative.</exception>
    /// <returns>
    /// <see langword="true"/> if the graph took the report. <see langword="false"/> when it
    /// installed no xrun callback, which is legal and means it does not want them.
    /// </returns>
    /// <remarks>
    /// <para>
    /// A node that overruns or underruns and says nothing leaves the graph's own accounting wrong:
    /// the cycle is simply missing, and tools that read the daemon's xrun counters - `pw-top` among
    /// them - attribute nothing to this node. This is the only way a node reports one; nothing can
    /// do it on the node's behalf.
    /// </para>
    /// <para>
    /// Call it from inside the process callback, on the realtime thread, which is where the graph
    /// expects its callbacks to come from. The library does not report automatically when a process
    /// handler throws: a dropped cycle is not always an xrun, and only the caller knows the trigger
    /// and delay to report.
    /// </para>
    /// </remarks>
    public bool ReportXrun(TimeSpan trigger, TimeSpan delay)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(trigger, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        unsafe
        {
            spa_node_callbacks* callbacks = _callbacks;
            if (IsDisposed || callbacks is null || callbacks->xrun is null)
            {
                return false;
            }

            return callbacks->xrun(
                    _callbacksData,
                    (ulong)trigger.TotalMicroseconds,
                    (ulong)delay.TotalMicroseconds,
                    null
                ) >= 0;
        }
    }

    /// <summary>Somebody starts listening: the adapter, or one synchronous query.</summary>
    /// <remarks>
    /// A node that did not describe itself here would have no ports for the graph, which then never asks for a format,
    /// allocates no buffers and never schedules it.
    /// </remarks>
    /// <safety>The hook and the events stay valid until the listener is removed.</safety>
    internal unsafe int OnAddListener(spa_hook* hook, spa_node_events* events, void* data)
    {
        unsafe
        {
            if (_served is not { } served || hook is null)
            {
                LogListenerRefused(Name);
                return -NativeLibc.EINVAL;
            }

            served.AddListener(hook, events, data, () =>
            {
                NodeEvents.EmitNodeInfo(served, direction, _properties);
                EmitPortInfo();
            });
        }

        return 0;
    }

    /// <summary>The graph says what it wants to be called on.</summary>
    /// <safety>The callbacks and their data stay valid until others are set.</safety>
    internal unsafe int OnSetCallbacks(spa_node_callbacks* callbacks, void* data)
    {
        unsafe
        {
            _callbacks = callbacks;
            _callbacksData = data;
        }

        return 0;
    }

    /// <summary>The graph hands over an area of the node that it updates in place.</summary>
    /// <remarks>
    /// The results are those of <c>spa/node/node.h</c> and of audioconvert: <c>-ENOSPC</c> for an area that is too small,
    /// <c>-ENOENT</c> for one this node does not use.
    /// </remarks>
    /// <safety>The area stays valid until the graph sets another.</safety>
    internal unsafe int OnSetIo(SpaIoType id, void* area, nuint size)
    {
        unsafe
        {
            switch (id)
            {
                case SpaIoType.Position
                    when area is not null && size < (nuint)sizeof(spa_io_position):
                    LogIoAreaTooSmall(Name, id, size);
                    return -NativeLibc.ENOSPC;

                case SpaIoType.Position:
                    _cycle.SetPosition((spa_io_position*)area);
                    return 0;

                case SpaIoType.Clock:
                    // Offered to every node; only a driver writes it, and this node never drives.
                    return 0;

                default:
                    LogIoRefused(Name, id);
                    return -NativeLibc.ENOENT;
            }
        }
    }

    /// <summary>The graph hands over the area that says which buffer is current.</summary>
    /// <safety>The area stays valid until the graph sets another.</safety>
    internal unsafe int OnPortSetIo(SpaIoType id, void* area, nuint size)
    {
        unsafe
        {
            if (id != SpaIoType.Buffers)
            {
                LogIoRefused(Name, id);
                return -NativeLibc.ENOENT;
            }

            if (area is not null && size < (nuint)sizeof(spa_io_buffers))
            {
                LogIoAreaTooSmall(Name, id, size);
                return -NativeLibc.ENOSPC;
            }

            _cycle.SetIo((spa_io_buffers*)area);
        }

        return 0;
    }

    /// <summary>The peer sets the format, or with null takes it back.</summary>
    /// <remarks>
    /// The format is read back from the peer: the offer has choices, so rate, channels and sample format can all differ from
    /// the preferred ones, and a cycle sized for those would write the wrong number of bytes.
    /// </remarks>
    /// <safety>
    /// What the pointers lead to is valid for the length of the call, as it is in the callback this answers.
    /// </safety>
    internal unsafe int OnPortSetParam(SpaParamType id, spa_pod* param)
    {
        // The only parameter a peer sets here, as in upstream's export-source. node.h: -ENOENT for the others.
        if (id != SpaParamType.Format)
        {
            LogParamRefused(Name, id);
            return -NativeLibc.ENOENT;
        }

        if (param is null)
        {
            NegotiatedFormat = null;
            LogFormatCleared(Name);
            EmitPortInfo();
            return 0;
        }

        PipeWireExportedFormat? agreed;
        unsafe
        {
            agreed = ForeignPod.Object(param) is { } wanted
                ? PipeWireExportedFormat.From(wanted)
                : null;
        }

        if (agreed is null)
        {
            LogFormatRefused(Name);
            return -NativeLibc.EINVAL;
        }

        NegotiatedFormat = agreed;
        LogFormatSettled(Name, agreed.SampleFormat, agreed.Rate, agreed.Channels);
        EmitPortInfo();
        return 0;
    }

    /// <summary>The peer hands over the buffers, or takes them back.</summary>
    /// <safety>The buffers stay valid until the graph sets others.</safety>
    internal unsafe int OnPortUseBuffers(spa_buffer** buffers, uint count)
    {
        unsafe
        {
            _cycle.UseBuffers(buffers, count);
        }

        if (count > 0)
        {
            LogBuffersArrived(Name, count);
        }

        return 0;
    }

    /// <summary>The peer is done with a buffer. On the data loop.</summary>
    internal int OnPortReuseBuffer(uint buffer)
    {
        if (_cycle.TryReuse(buffer))
        {
            return 0;
        }

        // A buffer this node never handed out: a defect of the peer or of this node, so worth the log here too.
        LogReuseRefused(Name, buffer, (uint)_cycle.BufferCount);
        return -NativeLibc.EINVAL;
    }

    /// <summary>One cycle, on the realtime thread.</summary>
    internal int OnProcess()
    {
        try
        {
            return _cycle.Run(this);
        }
#pragma warning disable CA1031 // An exception that leaves a native callback ends the process; the graph drops the cycle.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // Logged once for each kind of failure: this is the realtime thread, and a handler that throws on every cycle
            // would log at the graph's rate.
            if (LastProcessError?.GetType() != ex.GetType())
            {
                LogProcessFaulted(Name, ex);
            }

            _faults.Record(ex);
            return -NativeLibc.EIO;
        }
    }

    /// <summary>Records what a callback of this library threw, which must not reach the native caller.</summary>
    internal void OnCallbackFaulted(string callback, Exception exception)
    {
        LastCallbackError = exception;
        LogCallbackFaulted(Name, callback, exception);
    }

    /// <summary>Answers the graph's port parameter enumeration.</summary>
    /// <remarks>
    /// <para>
    /// Shaped on upstream's export-source <c>impl_port_enum_params</c>: one candidate per parameter
    /// id, so index 0 is the whole answer and any later start is an empty enumeration rather than an
    /// error; <c>Format</c> answers nothing until one is set; and an id the port does not have is
    /// <c>-ENOENT</c>.
    /// </para>
    /// <para>
    /// The peer's filter narrows every candidate, not only the formats, as upstream runs
    /// <c>spa_pod_filter</c> over whatever it built. A candidate the filter rules out is not offered,
    /// which is what upstream's skip to the next index amounts to when there is no next index.
    /// </para>
    /// </remarks>
    /// <safety>
    /// What the pointers lead to is valid for the length of the call, as it is in the callback this answers.
    /// </safety>
    internal unsafe int OnPortEnumParams(int seq, uint id, uint start, spa_pod* filter)
    {
        if (start > 0 || _served is not { } served)
        {
            return 0;
        }

        SpaObject? offered;
        switch ((SpaParamType)id)
        {
            case SpaParamType.EnumFormat:
                offered = OfferedFormat.ToOffer();
                break;
            case SpaParamType.Format:
                offered = NegotiatedFormat?.ToSettled();
                break;
            case SpaParamType.Buffers:
                offered = CurrentFormat.ToBuffers();
                break;
            case SpaParamType.Meta:
                offered = SpaBufferParameters.Header;
                break;
            case SpaParamType.Io:
                offered = PipeWireExportedFormat.BufferArea;
                break;
            default:
                return -NativeLibc.ENOENT;
        }

        unsafe
        {
            // A filter that cannot be read does not narrow anything, as upstream has it.
            if (offered is not null && ForeignPod.Object(filter) is { } wanted)
            {
                offered = SpaPodProjection.Project(offered, wanted);
            }
        }

        return offered is null
            ? 0
            : NodeEvents.EmitParam(served, seq, id, start, SpaPod.ToBytes(offered));
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        // Before the native node goes: destroying it frees the buffers and areas a cycle on the data loop could be using.
        if (disposing && !IsDisposed)
        {
            _cycle.Close();
        }

        base.Dispose(disposing);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The node is wrapped in the adapter, as <c>pw_stream</c> does with its own (<c>stream.c</c>). A bare node is one
    /// interleaved port without a node-level <c>EnumFormat</c> or a <c>PortConfig</c>, and WirePlumber refuses to route
    /// anything to it ("no usable format found for node"). The adapter puts audioconvert in front, answers those, offers the
    /// DSP ports every other audio node has, and drives this node as its follower.
    /// </remarks>
    private protected override PipeWireObjectHandle CreateNative()
    {
        unsafe
        {
            pw_data_loop* dataLoop = Native.pw_context_get_data_loop(Context.ContextHandle);
            _cycle.Attach(dataLoop is null ? null : Native.pw_data_loop_get_loop(dataLoop));

            pw_impl_factory* factory;
            fixed (byte* adapterName = "adapter"u8)
            {
                factory = Native.pw_context_find_factory(
                    Context.ContextHandle,
                    (sbyte*)adapterName
                );
            }

            if (factory is null)
            {
                throw new PipeWireInteropException(
                    "pw_context_find_factory",
                    -NativeLibc.ENOENT,
                    daemonMessage: "the client's configuration does not load libpipewire-module-adapter, which streams need too."
                );
            }

            var served = new NativeInterface(
                NativeConstants.SPA_TYPE_INTERFACE_Node,
                NativeConstants.SPA_VERSION_NODE,
                (nuint)sizeof(spa_node_methods),
                this
            );
            NodeMethods.Fill((spa_node_methods*)served.Methods);
            pw_impl_node* adapter = null;
            try
            {
                // The adapter listens while it is made.
                _served = served;
                adapter = CreateAdapter(factory, served);
                return PipeWireExportHandle.Export(
                    Context,
                    NativeConstants.PW_TYPE_INTERFACE_Node,
                    adapter,
                    [],
                    served,
                    adapter
                );
            }
            catch
            {
                if (adapter is not null)
                {
                    Native.pw_impl_node_destroy(adapter);
                }

                _served = null;
                served.Dispose();
                throw;
            }
        }
    }

    private unsafe pw_impl_node* CreateAdapter(pw_impl_factory* factory, NativeInterface served)
    {
        unsafe
        {
            pw_properties* settings = NativeDictionary.CopyToProperties(
                _properties
                    .SetItem("adapt.follower.spa-node", $"pointer:0x{(nuint)served.Pointer:x}")
                    .SetItem(PipeWireKeys.ObjectRegister, "false")
            );
            pw_impl_node* adapter;
            int error;
            fixed (byte* type = NativeConstants.PW_TYPE_INTERFACE_Node)
            {
                adapter = (pw_impl_node*)
                    Native.pw_impl_factory_create_object(
                        factory,
                        resource: null,
                        (sbyte*)type,
                        NativeConstants.PW_VERSION_NODE,
                        settings,
                        new_id: 0
                    );
                error = Marshal.GetLastSystemError();
            }

            if (adapter is null)
            {
                throw new PipeWireInteropException(
                    "pw_impl_factory_create_object",
                    -error,
                    daemonMessage: $"the adapter refused the node '{Name}'."
                );
            }

            _ = Native.pw_impl_node_set_active(adapter, active: true);
            return adapter;
        }
    }

    private void EmitPortInfo()
    {
        if (_served is { } served)
        {
            NodeEvents.EmitPortInfo(served, direction, hasFormat: NegotiatedFormat is not null);
        }
    }

    [LoggerMessage(
        EventId = 1400,
        Level = LogLevel.Error,
        Message = "exported node '{Name}': its {Callback} callback threw; the graph was answered -EIO"
    )]
    private partial void LogCallbackFaulted(string name, string callback, Exception exception);

    [LoggerMessage(
        EventId = 1401,
        Level = LogLevel.Error,
        Message = "exported node '{Name}': the process handler threw; the cycle was dropped (later failures of the same kind are only recorded in LastProcessError)"
    )]
    private partial void LogProcessFaulted(string name, Exception exception);

    [LoggerMessage(
        EventId = 1402,
        Level = LogLevel.Warning,
        Message = "exported node '{Name}': refused a listener (no hook list, or a null hook)"
    )]
    private partial void LogListenerRefused(string name);

    [LoggerMessage(
        EventId = 1403,
        Level = LogLevel.Debug,
        Message = "exported node '{Name}': io area {Io} is not one it uses"
    )]
    private partial void LogIoRefused(string name, SpaIoType io);

    [LoggerMessage(
        EventId = 1404,
        Level = LogLevel.Warning,
        Message = "exported node '{Name}': io area {Io} is {Size} bytes, too small for the struct"
    )]
    private partial void LogIoAreaTooSmall(string name, SpaIoType io, nuint size);

    [LoggerMessage(
        EventId = 1405,
        Level = LogLevel.Debug,
        Message = "exported node '{Name}': parameter {Param} cannot be set on its port"
    )]
    private partial void LogParamRefused(string name, SpaParamType param);

    [LoggerMessage(
        EventId = 1406,
        Level = LogLevel.Warning,
        Message = "exported node '{Name}': refused a format it cannot carry"
    )]
    private partial void LogFormatRefused(string name);

    [LoggerMessage(
        EventId = 1407,
        Level = LogLevel.Debug,
        Message = "exported node '{Name}': format settled on {SampleFormat} {Rate} Hz x{Channels}"
    )]
    private partial void LogFormatSettled(
        string name,
        SpaAudioFormat sampleFormat,
        int rate,
        int channels
    );

    [LoggerMessage(
        EventId = 1408,
        Level = LogLevel.Debug,
        Message = "exported node '{Name}': format cleared"
    )]
    private partial void LogFormatCleared(string name);

    [LoggerMessage(
        EventId = 1409,
        Level = LogLevel.Debug,
        Message = "exported node '{Name}': the peer allocated {Count} buffers"
    )]
    private partial void LogBuffersArrived(string name, uint count);

    [LoggerMessage(
        EventId = 1410,
        Level = LogLevel.Warning,
        Message = "exported node '{Name}': the peer returned buffer {BufferId}, outside its pool of {Count}"
    )]
    private partial void LogReuseRefused(string name, uint bufferId, uint count);
}
