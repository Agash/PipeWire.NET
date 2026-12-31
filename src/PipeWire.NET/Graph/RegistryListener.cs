#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>The daemon's registry: listens to what appears and disappears, and gives access to its methods.</summary>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1031",
    Justification = "An exception that leaves a native callback ends the process, so what the callback raised is recorded instead."
)]
internal sealed class RegistryListener : IDisposable
{
    // SAFETY: the callbacks are static functions, what PipeWire hands them is valid for the call, and the user
    // data is a handle that is freed after the listener is removed.
    private readonly GraphUpdates _updates;
    private readonly PipeWireProxyHandle _proxy;

    /// <summary>Starts to listen. The updates can begin before this returns.</summary>
    internal RegistryListener(PipeWireContext context, GraphUpdates updates)
    {
        _updates = updates;

        using (context.Lock())
        {
            unsafe
            {
                pw_registry* registry = Native.pw_core_get_registry(
                    context.CoreHandle,
                    NativeConstants.PW_VERSION_REGISTRY,
                    0
                );
                if (registry is null)
                    throw new PipeWireInteropException("pw_core_get_registry", -NativeLibc.ENOMEM);

                _proxy = new PipeWireProxyHandle(
                    (pw_proxy*)registry,
                    context.LoopOwner,
                    context.CoreOwner
                );
                try
                {
                    var events = (pw_registry_events*)
                        _proxy.AllocateListener(
                            (nuint)sizeof(pw_registry_events),
                            out spa_hook* hook
                        );
                    events->version = NativeConstants.PW_VERSION_REGISTRY_EVENTS;
                    events->global = &OnGlobal;
                    events->global_remove = &OnGlobalRemove;

                    int result = Native.pw_registry_add_listener(
                        registry,
                        hook,
                        events,
                        _proxy.CreateCallbackData(this)
                    );
                    if (result < 0)
                        throw new PipeWireInteropException("pw_registry_add_listener", result);
                }
                catch
                {
                    _proxy.Dispose();
                    throw;
                }
            }
        }
    }

    /// <summary>The native registry, for a call under the loop lock.</summary>
    /// <exception cref="ObjectDisposedException">The registry was disposed.</exception>
    /// <safety>
    /// The pointer is valid while the handle is: the caller holds the loop's lock, or is on the loop.
    /// </safety>
    internal unsafe pw_registry* Registry
    {
        get
        {
            ObjectDisposedException.ThrowIf(
                _proxy.IsClosed || _proxy.IsInvalid,
                typeof(PipeWireRegistry)
            );
            unsafe
            {
                return (pw_registry*)_proxy.Proxy;
            }
        }
    }

    public void Dispose() => _proxy.Dispose();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnGlobal(
        void* data,
        uint id,
        uint permissions,
        sbyte* type,
        uint version,
        spa_dict* props
    )
    {
        unsafe
        {
            if (FromData(data) is not { } self)
                return;

            // An exception that leaves a native callback ends the process.
            try
            {
                self._updates.OnAdded(
                    type is null ? default : DaemonText.Bytes(type),
                    id,
                    (PipeWirePermissions)permissions,
                    version,
                    PipeWireProperties.From(props)
                );
            }
            catch (Exception exception)
            {
                self._updates.OnFault(id, exception);
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnGlobalRemove(void* data, uint id)
    {
        unsafe
        {
            if (FromData(data) is not { } self)
                return;

            try
            {
                self._updates.OnRemoved(id);
            }
            catch (Exception exception)
            {
                self._updates.OnFault(id, exception);
            }
        }
    }

    private static unsafe RegistryListener? FromData(void* data)
    {
        try
        {
            unsafe
            {
                return data is null
                    ? null
                    : GCHandle.FromIntPtr((nint)data).Target as RegistryListener;
            }
        }
        catch (InvalidOperationException)
        {
            // Not logged: the handle was freed, and the listener and its observer are gone with it.
            return null;
        }
    }
}
