#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Graph;

/// <summary>
/// A port bound for reading its parameters.
/// </summary>
/// <remarks>
/// <para>
/// The registry reports that a port exists, its direction and which node it belongs to. What it
/// carries is a different question: the format actually negotiated on it, and the latency the graph
/// has settled on for it. Both live on the port's own params, which need the proxy bound.
/// </para>
/// <para>
/// Read-only, because the interface is. A port has <c>enum_params</c> and <c>subscribe_params</c>
/// and no <c>set_param</c>: a port's format is decided by the negotiation between the nodes at
/// either end, not by a third party reaching in to set it. The inherited
/// <see cref="PipeWireParameterProxy.SetParameterAsync"/> therefore fails with ENOTSUP rather
/// than reaching the daemon. Set the parameter on the node instead.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1031",
    Justification = "An exception that leaves a native callback ends the process, so what the callback raised is recorded instead."
)]
public sealed class PipeWirePortProxy : PipeWireParameterProxy
{
    // SAFETY: the callbacks are static functions, what PipeWire hands them is valid for the call, and the user
    // data is a handle that is freed after the listener is removed. A call reaches the proxy under the loop's
    // lock, while its handle is held, and strings and pods are pinned for it.
    internal PipeWirePortProxy(PipeWireContext context, uint id, ILogger logger)
        : base(context, id, logger) { }

    private protected override string InterfaceType => PipeWireInterfaces.Port;

    private protected override uint InterfaceVersion => NativeConstants.PW_VERSION_PORT;

    private protected override int EventsSize
    {
        get
        {
            unsafe
            {
                return sizeof(pw_port_events);
            }
        }
    }

    private protected override unsafe void FillEvents(void* events)
    {
        unsafe
        {
            var table = (pw_port_events*)events;
            table->version = NativeConstants.PW_VERSION_PORT_EVENTS;
            table->info = &OnInfoCallback;
            table->param = &OnParamCallback;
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
            return Native.pw_port_add_listener(
                (pw_port*)proxy,
                hook,
                (pw_port_events*)events,
                data
            );
        }
    }

    /// <summary>The format currently negotiated on this port, or none if nothing is negotiated.</summary>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <remarks>
    /// Empty is a real answer rather than a failure: a port that nothing is linked to has no
    /// negotiated format, and neither does one whose link is still negotiating.
    /// </remarks>
    public Task<ImmutableArray<SpaObject>> EnumerateFormatsAsync(
        CancellationToken cancellationToken = default
    ) => EnumerateParametersAsync(SpaParamType.Format, cancellationToken: cancellationToken);

    /// <summary>Every format this port is willing to accept.</summary>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <remarks>
    /// What the port offers, as opposed to what it settled on. A caller deciding whether two ports
    /// can be linked at all wants this; one asking what is flowing wants
    /// <see cref="EnumerateFormatsAsync"/>.
    /// </remarks>
    public Task<ImmutableArray<SpaObject>> EnumerateSupportedFormatsAsync(
        CancellationToken cancellationToken = default
    ) => EnumerateParametersAsync(SpaParamType.EnumFormat, cancellationToken: cancellationToken);

    /// <summary>The settled latency of this port, one per direction.</summary>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <remarks>
    /// The latency of a path is the sum along it.
    /// </remarks>
    public async Task<ImmutableArray<PipeWireLatency>> GetLatenciesAsync(
        CancellationToken cancellationToken = default
    )
    {
        ImmutableArray<SpaObject> raw = await EnumerateParametersAsync(
                SpaParamType.Latency,
                cancellationToken: cancellationToken
            )
            .ConfigureAwait(false);

        var latencies = ImmutableArray.CreateBuilder<PipeWireLatency>(raw.Length);
        foreach (SpaObject param in raw)
        {
            if (PipeWireLatency.From(param) is { } latency)
                latencies.Add(latency);
        }

        return latencies.ToImmutable();
    }

    /// <summary>The metadata travelling through this port, per direction.</summary>
    /// <param name="cancellationToken">Abandons the wait.</param>
    public async Task<ImmutableArray<PipeWireTag>> GetTagsAsync(
        CancellationToken cancellationToken = default
    )
    {
        ImmutableArray<SpaObject> raw = await EnumerateParametersAsync(
                SpaParamType.Tag,
                cancellationToken: cancellationToken
            )
            .ConfigureAwait(false);

        var tags = ImmutableArray.CreateBuilder<PipeWireTag>(raw.Length);
        foreach (SpaObject param in raw)
        {
            if (PipeWireTag.From(param) is { } tag)
                tags.Add(tag);
        }

        return tags.ToImmutable();
    }

    private protected override unsafe int EnumParamsNative(
        void* proxy,
        int seq,
        uint id,
        uint start,
        uint num,
        spa_pod* filter
    )
    {
        unsafe
        {
            return Native.pw_port_enum_params((pw_port*)proxy, seq, id, start, num, filter);
        }
    }

    /// <remarks>
    /// ENOTSUP, not a call. <c>pw_port_methods</c> has no <c>set_param</c>: a port's format is
    /// decided by the negotiation between the nodes at either end, so there is nothing to send and
    /// the base class reports the refusal through its ordinary failure path. Inheriting
    /// <c>SetParameterAsync</c> and hiding it would be worse, because a caller holding the base
    /// type would walk straight past the override.
    /// </remarks>
    private protected override unsafe int SetParamNative(
        void* proxy,
        uint id,
        uint flags,
        spa_pod* param
    ) => -95;

    private protected override unsafe int SubscribeParamsNative(void* proxy, uint* ids, uint count)
    {
        unsafe
        {
            return Native.pw_port_subscribe_params((pw_port*)proxy, ids, count);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnInfoCallback(void* data, pw_port_info* info)
    {
        unsafe
        {
            if (info is null || FromUserData<PipeWirePortProxy>(data) is not { } self)
                return;

            try
            {
                self.OnInfo(info->@params, info->n_params);
                self.ObserveProperties(info->props);
            }
            catch (Exception exception)
            {
                self.OnCallbackFaulted(exception);
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnParamCallback(
        void* data,
        int seq,
        uint id,
        uint index,
        uint next,
        spa_pod* param
    )
    {
        unsafe
        {
            if (FromUserData<PipeWirePortProxy>(data) is not { } self)
                return;

            try
            {
                self.OnParam(seq, param);
            }
            catch (Exception exception)
            {
                self.OnCallbackFaulted(exception);
            }
        }
    }
}
