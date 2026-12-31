#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Graph;

/// <summary>
/// A device bound for reading and writing its parameters: profiles, routes and port configuration.
/// </summary>
/// <remarks>
/// <para>
/// A device is the thing nodes are made from, so this is where card-level decisions live. Choosing a
/// profile is what makes a card's sinks and sources appear in the graph - switching from "Analog
/// Stereo" to "Pro Audio" replaces every node the card had.
/// </para>
/// <para>
/// Routes are the jacks and speakers within the chosen profile, and carry their own volume and mute.
/// A route's volume is the hardware one; a node's is applied in software on top.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1031",
    Justification = "An exception that leaves a native callback ends the process, so what the callback raised is recorded instead."
)]
public sealed class PipeWireDeviceProxy : PipeWireParameterProxy
{
    // SAFETY: the callbacks are static functions, what PipeWire hands them is valid for the call, and the user
    // data is a handle that is freed after the listener is removed. A call reaches the proxy under the loop's
    // lock, while its handle is held, and strings and pods are pinned for it.
    internal PipeWireDeviceProxy(PipeWireContext context, uint id, ILogger logger)
        : base(context, id, logger) { }

    private protected override string InterfaceType => PipeWireInterfaces.Device;

    private protected override uint InterfaceVersion => NativeConstants.PW_VERSION_DEVICE;

    private protected override int EventsSize
    {
        get
        {
            unsafe
            {
                return sizeof(pw_device_events);
            }
        }
    }

    private protected override unsafe void FillEvents(void* events)
    {
        unsafe
        {
            var table = (pw_device_events*)events;
            table->version = NativeConstants.PW_VERSION_DEVICE_EVENTS;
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
            return Native.pw_device_add_listener(
                (pw_device*)proxy,
                hook,
                (pw_device_events*)events,
                data
            );
        }
    }

    /// <summary>Every profile the device offers.</summary>
    /// <param name="cancellationToken">Abandons the wait.</param>
    public async Task<ImmutableArray<PipeWireProfile>> EnumerateProfilesAsync(
        CancellationToken cancellationToken = default
    )
    {
        ImmutableArray<SpaObject> offered = await EnumerateParametersAsync(
                SpaParamType.EnumProfile,
                cancellationToken: cancellationToken
            )
            .ConfigureAwait(false);
        return [.. offered.Select(PipeWireProfile.From).OfType<PipeWireProfile>()];
    }

    /// <summary>The profile the device uses, or <see langword="null"/> if it has none.</summary>
    /// <param name="cancellationToken">Abandons the wait.</param>
    public async Task<PipeWireProfile?> GetProfileAsync(
        CancellationToken cancellationToken = default
    ) =>
        PipeWireProfile.From(
            await GetParameterAsync(SpaParamType.Profile, cancellationToken).ConfigureAwait(false)
        );

    /// <summary>Switches the device to another profile.</summary>
    /// <param name="profile">The profile, one of those from <see cref="EnumerateProfilesAsync"/>.</param>
    /// <param name="save">
    /// Whether the session manager remembers it for the device, over a restart too. Right for a choice a person made, wrong
    /// for one a program made by itself.
    /// </param>
    /// <param name="cancellationToken">Abandons the wait. The daemon can still make the change.</param>
    /// <remarks>
    /// <para>
    /// The nodes of the old profile leave the graph and those of the new one appear, so a node held across this call is
    /// gone.
    /// </para>
    /// <para>
    /// Wait for the new nodes before switching again. The daemon leaves the nodes of a profile that was replaced too early
    /// in the graph for the rest of the session.
    /// </para>
    /// </remarks>
    public Task SetProfileAsync(
        PipeWireProfile profile,
        bool save = false,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(profile);
        return SetParameterAsync(
            SpaParamType.Profile,
            new SpaObject(
                SpaType.ObjectParamProfile,
                SpaParamType.Profile,
                [
                    new SpaPodProperty(SpaParamProfile.Index, 0, new SpaInt(profile.Index)),
                    new SpaPodProperty(SpaParamProfile.Save, 0, new SpaBool(save)),
                ]
            ),
            cancellationToken
        );
    }

    /// <summary>Every route the device offers: its jacks, speakers and microphones.</summary>
    /// <param name="cancellationToken">Abandons the wait.</param>
    public Task<ImmutableArray<PipeWireRoute>> EnumerateRoutesAsync(
        CancellationToken cancellationToken = default
    ) => ReadRoutesAsync(SpaParamType.EnumRoute, cancellationToken);

    /// <summary>The routes in use, with their volumes.</summary>
    /// <param name="cancellationToken">Abandons the wait.</param>
    public Task<ImmutableArray<PipeWireRoute>> GetActiveRoutesAsync(
        CancellationToken cancellationToken = default
    ) => ReadRoutesAsync(SpaParamType.Route, cancellationToken);

    /// <summary>Uses a route.</summary>
    /// <param name="route">The route, from <see cref="EnumerateRoutesAsync"/> or <see cref="GetActiveRoutesAsync"/>.</param>
    /// <param name="device">
    /// The card's device it is to serve, one of its <see cref="PipeWireRoute.Devices"/>. Only needed for an offered route
    /// that can serve several.
    /// </param>
    /// <param name="save">Whether the session manager remembers it for the device, over a restart too.</param>
    /// <param name="cancellationToken">Abandons the wait. The daemon can still make the change.</param>
    /// <exception cref="ArgumentException">The route can serve several devices, and none was named.</exception>
    public Task SetRouteAsync(
        PipeWireRoute route,
        int? device = null,
        bool save = false,
        CancellationToken cancellationToken = default
    ) => WriteRouteAsync(route, device, mixer: null, save, cancellationToken);

    /// <summary>Sets the volume and mute of a route, on the mixer of the card itself.</summary>
    /// <param name="route">The route, from <see cref="GetActiveRoutesAsync"/>.</param>
    /// <param name="channelVolumes">One linear amplitude per channel.</param>
    /// <param name="muted">Whether to mute it.</param>
    /// <param name="save">Whether the session manager remembers it for the device, over a restart too.</param>
    /// <param name="cancellationToken">Abandons the wait. The daemon can still make the change.</param>
    /// <remarks>The card keeps the setting after this program ends.</remarks>
    /// <exception cref="ArgumentException">
    /// <paramref name="channelVolumes"/> is empty or holds a value that is no volume, or the route can serve several
    /// devices and is not in use on one.
    /// </exception>
    public Task SetRouteVolumeAsync(
        PipeWireRoute route,
        ReadOnlySpan<float> channelVolumes,
        bool muted = false,
        bool save = false,
        CancellationToken cancellationToken = default
    )
    {
        if (channelVolumes.IsEmpty)
        {
            throw new ArgumentException(
                "At least one channel volume is required.",
                nameof(channelVolumes)
            );
        }

        foreach (float volume in channelVolumes)
        {
            if (float.IsNegative(volume) || float.IsNaN(volume))
            {
                throw new ArgumentException(
                    "A channel volume must be a non-negative number.",
                    nameof(channelVolumes)
                );
            }
        }

        // A route describes which jack is used and what its mixer is set to, so the volume is an object inside it.
        var mixer = new SpaObject(
            SpaType.ObjectProps,
            SpaParamType.Props,
            [
                new SpaPodProperty(SpaProp.Mute, 0, new SpaBool(muted)),
                new SpaPodProperty(
                    SpaProp.ChannelVolumes,
                    0,
                    SpaObjectValues.Array(channelVolumes)
                ),
            ]
        );
        return WriteRouteAsync(route, device: null, mixer, save, cancellationToken);
    }

    private async Task<ImmutableArray<PipeWireRoute>> ReadRoutesAsync(
        SpaParamType parameter,
        CancellationToken cancellationToken
    )
    {
        ImmutableArray<SpaObject> routes = await EnumerateParametersAsync(
                parameter,
                cancellationToken: cancellationToken
            )
            .ConfigureAwait(false);
        return [.. routes.Select(PipeWireRoute.From).OfType<PipeWireRoute>()];
    }

    private Task WriteRouteAsync(
        PipeWireRoute route,
        int? device,
        SpaObject? mixer,
        bool save,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(route);
        int served = device
            ?? route.Device
            ?? (
                route.Devices is [int only]
                    ? only
                    : throw new ArgumentException(
                        $"Route {route.Index} ('{route.Name}') can serve {route.Devices.Length} devices, so name one.",
                        nameof(device)
                    )
            );

        var members = ImmutableArray.CreateBuilder<SpaPodProperty>(4);
        members.Add(new SpaPodProperty(SpaParamRoute.Index, 0, new SpaInt(route.Index)));
        members.Add(new SpaPodProperty(SpaParamRoute.Device, 0, new SpaInt(served)));
        if (mixer is not null)
            members.Add(new SpaPodProperty(SpaParamRoute.Props, 0, mixer));
        members.Add(new SpaPodProperty(SpaParamRoute.Save, 0, new SpaBool(save)));
        return SetParameterAsync(
            SpaParamType.Route,
            new SpaObject(SpaType.ObjectParamRoute, SpaParamType.Route, members.ToImmutable()),
            cancellationToken
        );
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
            return Native.pw_device_enum_params((pw_device*)proxy, seq, id, start, num, filter);
        }
    }

    private protected override unsafe int SetParamNative(
        void* proxy,
        uint id,
        uint flags,
        spa_pod* param
    )
    {
        unsafe
        {
            return Native.pw_device_set_param((pw_device*)proxy, id, flags, param);
        }
    }

    private protected override unsafe int SubscribeParamsNative(void* proxy, uint* ids, uint count)
    {
        unsafe
        {
            return Native.pw_device_subscribe_params((pw_device*)proxy, ids, count);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnInfoCallback(void* data, pw_device_info* info)
    {
        unsafe
        {
            if (info is null || FromUserData<PipeWireDeviceProxy>(data) is not { } self)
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
            if (FromUserData<PipeWireDeviceProxy>(data) is not { } self)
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
