#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
namespace PipeWire.NET.Graph;

/// <summary>What a node implemented here tells whoever listens to it: itself, its port, and the parameters they ask for.</summary>
internal static class NodeEvents
{
    // SAFETY: everything the events point to is a local or pinned until the listeners have returned.
    // One port, a source's output or a sink's input, as in upstream's export examples.
    private const uint PortId = 0;

    /// <summary>The node half: one port in one direction, processed in realtime, and its properties.</summary>
    /// <remarks>
    /// <para>
    /// Flags and properties, no node-level parameters: setting the params-changed bit with an empty
    /// list tells the graph its parameter list changed to nothing. The flags say the port count and
    /// that process() is realtime-safe, which is what <see cref="SpaNodeFlags.Rt"/> means.
    /// </para>
    /// <para>
    /// The properties are not optional for a follower. The adapter's first act is to read them -
    /// module-adapter's <c>info_event</c> calls <c>pw_properties_update(d->props, info->props)</c>
    /// without checking for null - and a node info without them crashes the process inside the
    /// adapter factory. <c>pw_stream</c> reports its stream properties here for the same reason.
    /// </para>
    /// </remarks>
    internal static void EmitNodeInfo(
        NativeInterface served,
        SpaDirection direction,
        IReadOnlyDictionary<string, string> properties
    )
    {
        unsafe
        {
            var native = new NativeDictionary(properties);

            bool output = direction == SpaDirection.Output;
            var info = new spa_node_info
            {
                max_input_ports = output ? 0u : 1u,
                max_output_ports = output ? 1u : 0u,
                change_mask = (ulong)(SpaNodeChanges.Flags | SpaNodeChanges.Props),
                flags = (ulong)SpaNodeFlags.Rt,
                props = native.Pointer,
            };

            // spa_node_emit_info: every hook, safe against one removing itself.
            foreach (spa_hook* h in SpaHookList.Walk(served.Listeners))
            {
                var ev = (spa_node_events*)h->cb.funcs;
                if (ev is not null && ev->info is not null)
                {
                    ev->info(h->cb.data, &info);
                }
            }

            GC.KeepAlive(native);
        }
    }

    /// <summary>The port half: which parameters exist and which may be read or written now.</summary>
    /// <remarks>
    /// The same five parameters, in the same order and with the same access, as upstream's
    /// export-source and export-sink. <c>Format</c> is write-only and <c>Buffers</c> unreadable until a
    /// format is set; setting one makes both readable, and clearing it takes that back. Upstream
    /// re-emits the port info on each change so the graph sees the new access, and so does this - it
    /// is called again whenever the format changes.
    /// </remarks>
    internal static void EmitPortInfo(
        NativeInterface served,
        SpaDirection direction,
        bool hasFormat
    )
    {
        unsafe
        {
            spa_param_info* paramInfo = stackalloc spa_param_info[5];
            paramInfo[0] = new spa_param_info
            {
                id = (uint)SpaParamType.EnumFormat,
                flags = (uint)SpaParamInfoFlags.Read,
            };
            paramInfo[1] = new spa_param_info
            {
                id = (uint)SpaParamType.Meta,
                flags = (uint)SpaParamInfoFlags.Read,
            };
            paramInfo[2] = new spa_param_info
            {
                id = (uint)SpaParamType.Io,
                flags = (uint)SpaParamInfoFlags.Read,
            };
            paramInfo[3] = new spa_param_info
            {
                id = (uint)SpaParamType.Format,
                flags = (uint)(hasFormat ? SpaParamInfoFlags.ReadWrite : SpaParamInfoFlags.Write),
            };
            paramInfo[4] = new spa_param_info
            {
                id = (uint)SpaParamType.Buffers,
                flags = (uint)(hasFormat ? SpaParamInfoFlags.Read : SpaParamInfoFlags.None),
            };

            var port = new spa_port_info
            {
                change_mask = (ulong)(SpaPortChanges.Flags | SpaPortChanges.Params),
                flags = (ulong)SpaPortFlags.None,
                @params = paramInfo,
                n_params = 5,
            };

            // spa_node_emit_port_info.
            foreach (spa_hook* h in SpaHookList.Walk(served.Listeners))
            {
                var ev = (spa_node_events*)h->cb.funcs;
                if (ev is not null && ev->port_info is not null)
                {
                    ev->port_info(h->cb.data, direction, PortId, &port);
                }
            }
        }
    }

    /// <summary>Delivers one enumerated parameter to every listener, as spa_node_emit_result does.</summary>
    internal static int EmitParam(
        NativeInterface served,
        int seq,
        uint id,
        uint start,
        ReadOnlySpan<byte> pod
    )
    {
        unsafe
        {
            fixed (byte* p = pod)
            {
                var result = new spa_result_node_params
                {
                    id = id,
                    index = start,
                    next = start + 1,
                    param = (spa_pod*)p,
                };

                foreach (spa_hook* h in SpaHookList.Walk(served.Listeners))
                {
                    var ev = (spa_node_events*)h->cb.funcs;
                    if (ev is not null && ev->result is not null)
                    {
                        ev->result(
                            h->cb.data,
                            seq,
                            0,
                            NativeConstants.SPA_RESULT_TYPE_NODE_PARAMS,
                            &result
                        );
                    }
                }
            }
        }

        return 0;
    }
}
