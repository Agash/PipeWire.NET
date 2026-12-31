#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>
/// The methods of a <c>spa_node</c> that a <see cref="PipeWireNodeProvider"/> implements, those of upstream's
/// <c>export-source</c> and <c>export-sink</c>. Each finds its provider and passes the call on.
/// </summary>
/// <remarks>These are native frames: an exception that escaped one would end the process.</remarks>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1031",
    Justification = "An exception that leaves a native callback ends the process, so what the callback raised is recorded instead."
)]
internal static class NodeMethods
{
    // SAFETY: the methods are static functions with the signatures of spa_node_methods, and the object is a handle
    // that is freed after the node is withdrawn.

    /// <summary>Writes the methods into a zeroed table.</summary>
    /// <safety>The table can be written, and starts out zeroed.</safety>
    internal static unsafe void Fill(spa_node_methods* methods)
    {
        unsafe
        {
            methods->version = NativeConstants.SPA_VERSION_NODE_METHODS;
            methods->add_listener = &OnAddListener;
            methods->set_callbacks = &OnSetCallbacks;
            methods->enum_params = &OnEnumParams;
            methods->set_param = &OnSetParam;
            methods->set_io = &OnSetIo;
            methods->send_command = &OnSendCommand;
            methods->port_enum_params = &OnPortEnumParams;
            methods->port_set_param = &OnPortSetParam;
            methods->port_use_buffers = &OnPortUseBuffers;
            methods->port_reuse_buffer = &OnPortReuseBuffer;
            methods->port_set_io = &OnPortSetIo;
            methods->process = &OnProcess;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnAddListener(
        void* node,
        spa_hook* hook,
        spa_node_events* events,
        void* data
    )
    {
        unsafe
        {
            if (NativeInterface.Owner<PipeWireNodeProvider>(node) is not { } provider)
            {
                return -NativeLibc.EINVAL;
            }

            try
            {
                return provider.OnAddListener(hook, events, data);
            }
            catch (Exception ex)
            {
                provider.OnCallbackFaulted(nameof(OnAddListener), ex);
                return -NativeLibc.EIO;
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnSetCallbacks(void* node, spa_node_callbacks* callbacks, void* data)
    {
        unsafe
        {
            if (NativeInterface.Owner<PipeWireNodeProvider>(node) is not { } provider)
            {
                return -NativeLibc.EINVAL;
            }

            try
            {
                return provider.OnSetCallbacks(callbacks, data);
            }
            catch (Exception ex)
            {
                provider.OnCallbackFaulted(nameof(OnSetCallbacks), ex);
                return -NativeLibc.EIO;
            }
        }
    }

    // The adapter answers for the node's own parameters and commands.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnEnumParams(
        void* node,
        int seq,
        uint id,
        uint start,
        uint count,
        spa_pod* filter
    ) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnSetParam(void* node, uint id, uint flags, spa_pod* param) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnSendCommand(void* node, spa_command* command) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnSetIo(void* node, uint id, void* area, nuint size)
    {
        unsafe
        {
            if (NativeInterface.Owner<PipeWireNodeProvider>(node) is not { } provider)
            {
                return -NativeLibc.EINVAL;
            }

            try
            {
                return provider.OnSetIo((SpaIoType)id, area, size);
            }
            catch (Exception ex)
            {
                provider.OnCallbackFaulted(nameof(OnSetIo), ex);
                return -NativeLibc.EIO;
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnPortSetIo(
        void* node,
        SpaDirection direction,
        uint port,
        uint id,
        void* area,
        nuint size
    )
    {
        unsafe
        {
            if (NativeInterface.Owner<PipeWireNodeProvider>(node) is not { } provider)
            {
                return -NativeLibc.EINVAL;
            }

            try
            {
                return provider.OnPortSetIo((SpaIoType)id, area, size);
            }
            catch (Exception ex)
            {
                provider.OnCallbackFaulted(nameof(OnPortSetIo), ex);
                return -NativeLibc.EIO;
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnPortEnumParams(
        void* node,
        int seq,
        SpaDirection direction,
        uint port,
        uint id,
        uint start,
        uint count,
        spa_pod* filter
    )
    {
        unsafe
        {
            if (NativeInterface.Owner<PipeWireNodeProvider>(node) is not { } provider)
            {
                return -NativeLibc.EINVAL;
            }

            try
            {
                return provider.OnPortEnumParams(seq, id, start, filter);
            }
            catch (Exception ex)
            {
                provider.OnCallbackFaulted(nameof(OnPortEnumParams), ex);
                return -NativeLibc.EIO;
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnPortSetParam(
        void* node,
        SpaDirection direction,
        uint port,
        uint id,
        uint flags,
        spa_pod* param
    )
    {
        unsafe
        {
            if (NativeInterface.Owner<PipeWireNodeProvider>(node) is not { } provider)
            {
                return -NativeLibc.EINVAL;
            }

            try
            {
                return provider.OnPortSetParam((SpaParamType)id, param);
            }
            catch (Exception ex)
            {
                provider.OnCallbackFaulted(nameof(OnPortSetParam), ex);
                return -NativeLibc.EIO;
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnPortUseBuffers(
        void* node,
        SpaDirection direction,
        uint port,
        uint flags,
        spa_buffer** buffers,
        uint count
    )
    {
        unsafe
        {
            if (NativeInterface.Owner<PipeWireNodeProvider>(node) is not { } provider)
            {
                return -NativeLibc.EINVAL;
            }

            try
            {
                return provider.OnPortUseBuffers(buffers, count);
            }
            catch (Exception ex)
            {
                provider.OnCallbackFaulted(nameof(OnPortUseBuffers), ex);
                return -NativeLibc.EIO;
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnPortReuseBuffer(void* node, uint port, uint buffer)
    {
        unsafe
        {
            if (NativeInterface.Owner<PipeWireNodeProvider>(node) is not { } provider)
            {
                return -NativeLibc.EINVAL;
            }

            try
            {
                return provider.OnPortReuseBuffer(buffer);
            }
            catch (Exception ex)
            {
                provider.OnCallbackFaulted(nameof(OnPortReuseBuffer), ex);
                return -NativeLibc.EIO;
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnProcess(void* node)
    {
        unsafe
        {
            if (NativeInterface.Owner<PipeWireNodeProvider>(node) is not { } provider)
            {
                return -NativeLibc.EINVAL;
            }

            try
            {
                return provider.OnProcess();
            }
            catch (Exception ex)
            {
                provider.OnCallbackFaulted(nameof(OnProcess), ex);
                return -NativeLibc.EIO;
            }
        }
    }
}
