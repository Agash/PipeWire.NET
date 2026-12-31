#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Graph;

/// <summary>
/// A link bound for watching what it is doing.
/// </summary>
/// <remarks>
/// <para>
/// The registry says a link exists and which ports it joins. It does not say whether anything is
/// flowing through it. A link spends its life moving between negotiating, allocating, paused and
/// active, and it can end up unlinked or in error with a reason attached, and none of that reaches
/// a client that only reads globals. A patchbay showing every link the same colour whether it is
/// carrying audio or failed to negotiate is the visible consequence.
/// </para>
/// <para>
/// The state arrives on the link's own <c>info</c> event, which needs the proxy bound, so this is
/// opt-in per link rather than something the graph carries for every link at once: a session with
/// hundreds of links would otherwise pay a proxy for each one to answer a question about a few.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1003",
    Justification = "The event hands over one value, and EventHandler<T> takes any type: a class around it would only be unwrapped again."
)]
[SuppressMessage(
    "Design",
    "CA1031",
    Justification = "An exception that leaves a native callback ends the process, so what the callback raised is recorded instead."
)]
public sealed partial class PipeWireLinkProxy : PipeWireProxy
{
    // SAFETY: the callbacks are static functions, what PipeWire hands them is valid for the call, and the user
    // data is a handle that is freed after the listener is removed. A call reaches the proxy under the loop's
    // lock, while its handle is held, and strings and pods are pinned for it.
    private readonly ILogger _logger;

    // Written on the loop thread inside the info callback, read from anywhere.
    private volatile LinkSnapshot _snapshot = new(PipeWireLinkState.Init, Error: null, 0, 0, 0, 0);

    internal PipeWireLinkProxy(PipeWireContext context, uint id, ILogger logger)
        : base(context, id, logger) => _logger = logger;

    /// <summary>Raised whenever the daemon reports a change, on the loop thread.</summary>
    /// <remarks>
    /// <para>
    /// It carries changes. <see cref="State"/> has where the link stood when it was bound.
    /// </para>
    /// <para>
    /// Do not wait for anything inside the handler: it runs on the thread that would deliver what
    /// is being waited for.
    /// </para>
    /// </remarks>
    public event EventHandler<PipeWireLinkState>? StateChanged;

    /// <summary>Gets what the link is currently doing.</summary>
    public PipeWireLinkState State => _snapshot.State;

    /// <summary>
    /// Gets why the link failed, or <see langword="null"/> when <see cref="State"/> is not
    /// <see cref="PipeWireLinkState.Error"/>.
    /// </summary>
    public string? Error => _snapshot.Error;

    /// <summary>Gets the node the data leaves.</summary>
    public uint OutputNodeId => _snapshot.OutputNodeId;

    /// <summary>Gets the port the data leaves.</summary>
    public uint OutputPortId => _snapshot.OutputPortId;

    /// <summary>Gets the node the data arrives at.</summary>
    public uint InputNodeId => _snapshot.InputNodeId;

    /// <summary>Gets the port the data arrives at.</summary>
    public uint InputPortId => _snapshot.InputPortId;

    /// <summary>Gets a value indicating whether the link is carrying data.</summary>
    public bool IsActive => State == PipeWireLinkState.Active;

    private protected override string InterfaceType => PipeWireInterfaces.Link;

    private protected override uint InterfaceVersion => NativeConstants.PW_VERSION_LINK;

    private protected override int EventsSize
    {
        get
        {
            unsafe
            {
                return sizeof(pw_link_events);
            }
        }
    }

    private protected override unsafe void FillEvents(void* events)
    {
        unsafe
        {
            var table = (pw_link_events*)events;
            table->version = NativeConstants.PW_VERSION_LINK_EVENTS;
            table->info = &OnInfoCallback;
        }
    }

    private protected override unsafe int AddListener(
        void* proxy,
        spa_hook* hook,
        void* events,
        void* data
    )
    {
        unsafe
        {
            return Native.pw_link_add_listener(
                (pw_link*)proxy,
                hook,
                (pw_link_events*)events,
                data
            );
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnInfoCallback(void* data, pw_link_info* info)
    {
        unsafe
        {
            if (info is null || FromUserData<PipeWireLinkProxy>(data) is not { } self)
            {
                return;
            }

            try
            {
                // The daemon keeps the text of an error the link has recovered from.
                PipeWireLinkState state = info->state;
                self._snapshot = new LinkSnapshot(
                    state,
                    state == PipeWireLinkState.Error && info->error is not null
                        ? DaemonText.String(info->error)
                        : null,
                    info->output_node_id,
                    info->output_port_id,
                    info->input_node_id,
                    info->input_port_id
                );
                self.ObserveProperties(info->props);
                self.LogState(self.Id, state, self.Error);
                self.Raise(self.StateChanged, state);
            }
            catch (Exception exception)
            {
                self.OnCallbackFaulted(exception);
            }
        }
    }

    [LoggerMessage(
        EventId = 1240,
        Level = LogLevel.Debug,
        Message = "link {LinkId} is {State}{Error}"
    )]
    private partial void LogState(uint linkId, PipeWireLinkState state, string? error);

    /// <summary>Everything the last info event said, as one value.</summary>
    /// <remarks>
    /// One record rather than separate fields, so a reader cannot see a new state beside the
    /// previous error: the two are only meaningful together.
    /// </remarks>
    private sealed record LinkSnapshot(
        PipeWireLinkState State,
        string? Error,
        uint OutputNodeId,
        uint OutputPortId,
        uint InputNodeId,
        uint InputPortId
    );
}
