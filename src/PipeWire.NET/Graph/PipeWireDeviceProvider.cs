#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Graph;

/// <summary>
/// A device this process serves, so other clients see a card they can select a profile on.
/// </summary>
/// <remarks>
/// The counterpart to <see cref="PipeWireDeviceProxy"/>, which is a client of somebody else's
/// device. This hosts one: the process implements <c>spa_device</c>, exports it, and the daemon
/// publishes it as a global that appears in a mixer alongside real hardware.
/// <para>
/// <b>What this does not do</b> is publish the device's child nodes. A real card announces the PCM
/// nodes it provides through <c>object_info</c>, and each of those is a node implementation and a
/// node export of its own. A device announcing no objects is legal and selectable, and reports its
/// profiles and routes, but it carries no audio. For audio use
/// <see cref="PipeWireRegistry.CreateVirtualSinkAsync"/>.
/// </para>
/// <para>
/// Needs <c>libpipewire-module-client-device</c>, which <c>client.conf</c> loads unless
/// <c>module.client-device</c> is turned off. Without it the export has no type to go through and
/// this reports that rather than appearing to work.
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
public sealed partial class PipeWireDeviceProvider : PipeWireProvider
{
    // SAFETY: the methods are static functions with the signatures of spa_device_methods, the object is a handle
    // that is freed after the device is withdrawn, and pods are pinned for the listeners.
    private readonly ILogger _logger;
    private readonly KeyValuePair<string, string>[] _properties;

    // What the device answers with. Changed under the loop's lock: another client's write replaces it on the loop thread,
    // and one of two replacements at once would be lost.
    private ImmutableDictionary<SpaParamType, ImmutableArray<SpaObject>> _parameters;

    // Which parameters the device has, in memory the collector leaves in place. The daemon asks for nothing else.
    private spa_param_info[] _parameterInfo = [];

    [SuppressMessage(
        "Usage",
        "CA2213",
        Justification = "The handle of the exported object owns it and disposes it."
    )]
    private NativeInterface? _served;

    /// <summary>Initializes a new instance of the <see cref="PipeWireDeviceProvider"/> class.</summary>
    /// <param name="context">The context to publish on.</param>
    /// <param name="name">The device's <c>device.name</c>.</param>
    /// <param name="description">What a mixer shows for it.</param>
    /// <param name="parameters">
    /// The parameters it answers with. <c>EnumProfile</c> and <c>Profile</c> make it selectable; <c>EnumRoute</c> and
    /// <c>Route</c> give it ports.
    /// </param>
    /// <param name="properties">Extra device properties.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> or <paramref name="description"/> is empty.</exception>
    /// <remarks>
    /// Give every route an <c>available</c>, <c>unknown</c> if need be. A route without one is valid, but WirePlumber formats
    /// the value without checking for it, and the error takes down its route handling for the whole session.
    /// </remarks>
    public PipeWireDeviceProvider(
        PipeWireContext context,
        string name,
        string description,
        IReadOnlyDictionary<SpaParamType, ImmutableArray<SpaObject>>? parameters = null,
        IReadOnlyDictionary<string, string>? properties = null
    )
        : base(context, name)
    {
        ArgumentException.ThrowIfNullOrEmpty(description);
        _logger = context.LoggerFactory.CreateLogger<PipeWireDeviceProvider>();
        _parameters = parameters?.ToImmutableDictionary() ?? [];
        var all = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [PipeWireKeys.DeviceApi] = "pwnet",
            [PipeWireKeys.MediaClass] = "Audio/Device",
        };
        foreach (
            (string key, string value) in properties ?? ImmutableDictionary<string, string>.Empty
        )
        {
            all[key] = value;
        }

        all[PipeWireKeys.DeviceName] = name;
        all[PipeWireKeys.DeviceDescription] = description;
        _properties = [.. all];
    }

    /// <summary>Raised on the loop thread when a client has written a parameter.</summary>
    /// <remarks>
    /// The device already answers with the new value, so a client reads back what it wrote. To refuse it or change it, set
    /// the parameter again with <see cref="SetParameter"/>.
    /// </remarks>
    public event EventHandler<PipeWireParameterWrite>? ParameterWritten;

    /// <summary>Replaces a parameter's values, and tells the daemon it changed.</summary>
    /// <param name="parameter">Which parameter.</param>
    /// <param name="values">Its new values.</param>
    /// <remarks>
    /// Which parameters a device has is fixed when it is published. One added later is answered when a client asks for it,
    /// but no client is told that it exists.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The provider has been disposed.</exception>
    public void SetParameter(SpaParamType parameter, ImmutableArray<SpaObject> values)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        using (Context.Lock())
        {
            Store(parameter, values);
        }
    }

    /// <summary>Gets what the device answers with for a parameter.</summary>
    /// <param name="parameter">Which parameter.</param>
    /// <returns>Its values, empty when it has none.</returns>
    public ImmutableArray<SpaObject> GetParameter(SpaParamType parameter) =>
        _parameters.TryGetValue(parameter, out ImmutableArray<SpaObject> values) ? values : [];

    /// <inheritdoc/>
    private protected override PipeWireObjectHandle CreateNative()
    {
        _parameterInfo = GC.AllocateArray<spa_param_info>(_parameters.Count, pinned: true);
        int index = 0;
        foreach (SpaParamType id in _parameters.Keys)
        {
            // Clients choose a profile and a route; everything else is only read.
            SpaParamInfoFlags access = id is SpaParamType.Profile or SpaParamType.Route
                ? SpaParamInfoFlags.ReadWrite
                : SpaParamInfoFlags.Read;
            _parameterInfo[index++] = new spa_param_info
            {
                id = (uint)id,
                flags = (uint)(SpaParamInfoFlags.Serial | access),
            };
        }

        unsafe
        {
            var served = new NativeInterface(
                NativeConstants.SPA_TYPE_INTERFACE_Device,
                NativeConstants.SPA_VERSION_DEVICE,
                (nuint)sizeof(spa_device_methods),
                this
            );
            var methods = (spa_device_methods*)served.Methods;
            methods->version = NativeConstants.SPA_VERSION_DEVICE_METHODS;
            methods->add_listener = &OnAddListener;
            methods->sync = &OnSync;
            methods->enum_params = &OnEnumParams;
            methods->set_param = &OnSetParam;
            try
            {
                // The daemon library listens while it exports.
                _served = served;
                return PipeWireExportHandle.Export(
                    Context,
                    NativeConstants.SPA_TYPE_INTERFACE_Device,
                    served.Pointer,
                    _properties,
                    served
                );
            }
            catch
            {
                _served = null;
                served.Dispose();
                throw;
            }
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The info of the export makes the daemon create its side of the device, which is not listening yet at that moment. It
    /// reads the messages of a connection in order, so this second one reaches it.
    /// </remarks>
    private protected override void OnPublished() => EmitInfo();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnAddListener(
        void* obj,
        spa_hook* listener,
        spa_device_events* events,
        void* data
    )
    {
        unsafe
        {
            PipeWireDeviceProvider? self = NativeInterface.Owner<PipeWireDeviceProvider>(obj);
            if (self is null || listener is null)
            {
                return -NativeLibc.EINVAL;
            }

            try
            {
                if (self._served is not { } served)
                {
                    return -NativeLibc.EINVAL;
                }

                // device.h: a new listener is told about the device, and about each object it manages, of which there are none.
                served.AddListener(listener, events, data, self.EmitInfo);
                self.LogListenerAttached();
                return 0;
            }
            catch (Exception ex)
            {
                self.LogCallbackThrew(nameof(OnAddListener), ex);
                return -NativeLibc.EIO;
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnSync(void* obj, int seq)
    {
        unsafe
        {
            PipeWireDeviceProvider? self = NativeInterface.Owner<PipeWireDeviceProvider>(obj);
            if (self is null)
            {
                return -NativeLibc.EINVAL;
            }

            try
            {
                // The daemon parks the client that triggered an async exchange until this result
                // arrives, and stops reading that connection meanwhile, so answering it is what
                // unblocks the requester rather than a formality. Every real device emits it
                // synchronously with no payload and returns zero.
                self.EmitResult(seq, type: 0, result: null);
                return 0;
            }
            catch (Exception ex)
            {
                self.LogCallbackThrew(nameof(OnSync), ex);
                return -NativeLibc.EIO;
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnEnumParams(
        void* obj,
        int seq,
        uint id,
        uint start,
        uint num,
        spa_pod* filter
    )
    {
        unsafe
        {
            PipeWireDeviceProvider? self = NativeInterface.Owner<PipeWireDeviceProvider>(obj);
            if (self is null)
            {
                return -NativeLibc.EINVAL;
            }

            try
            {
                self.LogEnumParams(id, start, num);
                if (
                    !self._parameters.TryGetValue(
                        (SpaParamType)id,
                        out ImmutableArray<SpaObject> values
                    )
                )
                {
                    return 0;
                }

                // One that cannot be read does not narrow anything, as upstream has it.
                SpaObject? wanted = ForeignPod.Object(filter);

                uint sent = 0;
                for (uint index = start; index < values.Length && sent < num; index++)
                {
                    // One that is ruled out still has its index: next is a position among all of them, so a client can go
                    // on where it stopped. Only those it gets are counted.
                    SpaObject? value = values[(int)index];
                    if (wanted is not null)
                    {
                        value = SpaPodProjection.Project(value, wanted);
                    }

                    if (value is null)
                    {
                        continue;
                    }

                    byte[] pod = SpaPod.ToBytes(value);
                    fixed (byte* p = pod)
                    {
                        spa_result_device_params result = default;
                        result.id = id;
                        result.index = index;
                        result.next = index + 1;
                        result.param = (spa_pod*)p;

                        self.EmitResult(
                            seq,
                            NativeConstants.SPA_RESULT_TYPE_DEVICE_PARAMS,
                            &result
                        );
                    }

                    sent++;
                }

                self.LogEnumSent(id, sent);
                return 0;
            }
            catch (Exception ex)
            {
                self.LogCallbackThrew(nameof(OnEnumParams), ex);
                return -NativeLibc.EIO;
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnSetParam(void* obj, uint id, uint flags, spa_pod* param)
    {
        unsafe
        {
            PipeWireDeviceProvider? self = NativeInterface.Owner<PipeWireDeviceProvider>(obj);
            if (self is null)
            {
                return -NativeLibc.EINVAL;
            }

            try
            {
                var parameter = (SpaParamType)id;
                SpaObject? value = ForeignPod.Object(param);

                // Stored first, so that a handler which sets another value has the last word.
                if (value is not null)
                {
                    self.Store(parameter, [value]);
                }

                SafeCallback.Raise(
                    self.ParameterWritten,
                    self,
                    new PipeWireParameterWrite(parameter, value),
                    ex => self.LogCallbackThrew(nameof(ParameterWritten), ex)
                );
                return 0;
            }
            catch (Exception ex)
            {
                self.LogCallbackThrew(nameof(OnSetParam), ex);
                return -NativeLibc.EIO;
            }
        }
    }

    // Under the loop's lock.
    private void Store(SpaParamType parameter, ImmutableArray<SpaObject> values)
    {
        _parameters = _parameters.SetItem(parameter, values);

        // The daemon keeps what it was answered and asks again only when the flags change. SERIAL is the bit for that.
        foreach (ref spa_param_info info in _parameterInfo.AsSpan())
        {
            if (info.id == (uint)parameter)
            {
                info.flags ^= (uint)SpaParamInfoFlags.Serial;
            }
        }

        if (!IsDisposed)
        {
            EmitInfo();
        }
    }

    private void EmitInfo()
    {
        if (_served is not { } served)
        {
            return;
        }

        var native = new NativeDictionary(_properties);
        unsafe
        {
            var info = new spa_device_info
            {
                version = NativeConstants.SPA_VERSION_DEVICE_INFO,
                change_mask = (ulong)(SpaDeviceChanges.Props | SpaDeviceChanges.Params),
                props = native.Pointer,
                @params = (spa_param_info*)
                    Marshal.UnsafeAddrOfPinnedArrayElement(_parameterInfo, 0),
                n_params = (uint)_parameterInfo.Length,
            };
            foreach (spa_hook* hook in SpaHookList.Walk(served.Listeners))
            {
                var events = (spa_device_events*)hook->cb.funcs;
                if (events is not null && events->info is not null)
                {
                    events->info(hook->cb.data, &info);
                }
            }

            GC.KeepAlive(native);
        }
    }

    private unsafe void EmitResult(int seq, uint type, void* result)
    {
        if (_served is not { } served)
        {
            return;
        }

        unsafe
        {
            foreach (spa_hook* hook in SpaHookList.Walk(served.Listeners))
            {
                var events = (spa_device_events*)hook->cb.funcs;
                if (events is not null && events->result is not null)
                {
                    events->result(hook->cb.data, seq, 0, type, result);
                }
            }
        }
    }

    [LoggerMessage(
        EventId = 1421,
        Level = LogLevel.Debug,
        Message = "enum_params id={Id} start={Start} num={Num}"
    )]
    private partial void LogEnumParams(uint id, uint start, uint num);

    [LoggerMessage(
        EventId = 1422,
        Level = LogLevel.Debug,
        Message = "enum_params id={Id} sent {Sent} results"
    )]
    private partial void LogEnumSent(uint id, uint sent);

    [LoggerMessage(EventId = 1423, Level = LogLevel.Debug, Message = "a listener attached")]
    private partial void LogListenerAttached();

    [LoggerMessage(
        EventId = 1424,
        Level = LogLevel.Error,
        Message = "a device provider callback ({Callback}) threw"
    )]
    private partial void LogCallbackThrew(string callback, Exception exception);
}
