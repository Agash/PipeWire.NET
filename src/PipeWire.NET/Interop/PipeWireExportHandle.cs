#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PipeWire.NET.Interop;

/// <summary>
/// Owns what <c>pw_core_export</c> returns, with the object that was exported: one implemented here, a node with its adapter,
/// or one a SPA plugin provides.
/// </summary>
/// <remarks>The proxy refers to the object, so it is destroyed first.</remarks>
[SupportedOSPlatform("linux")]
internal sealed class PipeWireExportHandle : PipeWireObjectHandle
{
    // SAFETY: the handle keeps the native object, and its memory for listeners, until it is destroyed under the
    // loop's lock, and the plugin is unloaded last.
    private readonly NativeInterface? _served;
    private readonly unsafe pw_impl_node* _adapter;
    private readonly unsafe spa_handle* _plugin;

    private unsafe PipeWireExportHandle(
        pw_proxy* proxy,
        PipeWireContext context,
        NativeInterface? served,
        pw_impl_node* adapter,
        spa_handle* plugin
    )
        : base((nint)proxy, context.LoopOwner, context.CoreOwner)
    {
        _served = served;
        unsafe
        {
            _adapter = adapter;
            _plugin = plugin;
        }
    }

    /// <summary>Gets the id the daemon gave the object, null until it has.</summary>
    internal uint? GlobalId
    {
        get
        {
            if (IsInvalid)
            {
                return null;
            }

            unsafe
            {
                uint id = Native.pw_proxy_get_bound_id((pw_proxy*)handle);
                return id == NativeConstants.SPA_ID_INVALID ? null : id;
            }
        }
    }

    /// <summary>Publishes an object of this process, under the loop's lock.</summary>
    /// <param name="context">A started context.</param>
    /// <param name="type">The type to publish it as.</param>
    /// <param name="target">The object.</param>
    /// <param name="properties">Its properties.</param>
    /// <param name="served">The interface behind it when it is implemented here.</param>
    /// <param name="adapter">The adapter node in front of it.</param>
    /// <param name="plugin">The plugin it comes from.</param>
    /// <returns>The handle, which owns the last three. They stay the caller's when this throws.</returns>
    /// <exception cref="PipeWireInteropException">The library cannot publish such an object.</exception>
    /// <safety>The target is an interface of the given type, and outlives the handle.</safety>
    internal static unsafe PipeWireExportHandle Export(
        PipeWireContext context,
        ReadOnlySpan<byte> type,
        void* target,
        IReadOnlyCollection<KeyValuePair<string, string>> properties,
        NativeInterface? served = null,
        pw_impl_node* adapter = null,
        spa_handle* plugin = null
    )
    {
        var native = new NativeDictionary(properties);
        unsafe
        {
            pw_proxy* proxy;
            int error;
            fixed (byte* name = type)
            {
                proxy = Native.pw_core_export(
                    context.CoreHandle,
                    (sbyte*)name,
                    native.Pointer,
                    target,
                    user_data_size: 0
                );
                error = Marshal.GetLastSystemError();
            }

            GC.KeepAlive(native);
            if (proxy is null)
            {
                throw new PipeWireInteropException(
                    "pw_core_export",
                    -error,
                    daemonMessage: "the client's configuration does not load the module that exports this type of object."
                );
            }

            try
            {
                return new PipeWireExportHandle(proxy, context, served, adapter, plugin);
            }
            catch
            {
                // The context is being disposed.
                Native.pw_proxy_destroy(proxy);
                throw;
            }
        }
    }

    /// <summary>Unloads an object a plugin made.</summary>
    /// <safety>The plugin came from <c>pw_context_load_spa_handle</c>, and nothing uses it any more.</safety>
    internal static unsafe void Unload(spa_handle* plugin)
    {
        unsafe
        {
            if (plugin is not null)
            {
                _ = Native.pw_unload_spa_handle(plugin);
            }
        }
    }

    /// <inheritdoc/>
    private protected override void Destroy()
    {
        unsafe
        {
            Native.pw_proxy_destroy((pw_proxy*)handle);
            if (_adapter is not null)
            {
                Native.pw_impl_node_destroy(_adapter);
            }

            Unload(_plugin);
        }
    }

    /// <inheritdoc/>
    private protected override void Free() => _served?.Dispose();
}
