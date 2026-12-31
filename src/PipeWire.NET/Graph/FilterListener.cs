#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>
/// The callbacks <c>pw_filter</c> calls. Each finds its filter and passes the call on; <see cref="OnProcess"/> runs on the
/// realtime thread, the others on the loop thread.
/// </summary>
/// <remarks>These are native frames: an exception that escaped one would end the process.</remarks>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1031",
    Justification = "An exception that leaves a native callback ends the process, so what the callback raised is recorded instead."
)]
internal static class FilterListener
{
    // SAFETY: the callbacks are static functions with the signatures of pw_filter_events, and the user data is a
    // handle that is freed after the filter.

    /// <summary>Writes the callbacks into a zeroed table of events.</summary>
    /// <safety>The table can be written, and starts out zeroed.</safety>
    internal static unsafe void FillEvents(pw_filter_events* events)
    {
        unsafe
        {
            events->version = NativeConstants.PW_VERSION_FILTER_EVENTS;
            events->process = &OnProcess;
            events->state_changed = &OnStateChanged;
            events->io_changed = &OnIoChanged;
            events->param_changed = &OnParamChanged;
            events->command = &OnCommand;
        }
    }

    // The filter a callback belongs to, null when it is disposed or collected.
    private static unsafe PipeWireFilter? Resolve(void* data)
    {
        unsafe
        {
            return
                GCHandle.FromIntPtr((nint)data).Target
                    is PipeWireFilter { IsDisposed: false } filter
                ? filter
                : null;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnProcess(void* data, spa_io_position* position)
    {
        unsafe
        {
            if (Resolve(data) is not { } filter)
            {
                return;
            }

            try
            {
                filter.OnProcess(position);
            }
            catch (Exception ex)
            {
                filter.RecordFault(ex);
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnStateChanged(
        void* data,
        PipeWireFilterState old,
        PipeWireFilterState state,
        sbyte* error
    )
    {
        unsafe
        {
            if (Resolve(data) is not { } filter)
            {
                return;
            }

            try
            {
                filter.OnStateChanged(old, state, error);
            }
            catch (Exception ex)
            {
                filter.OnCallbackFaulted(nameof(OnStateChanged), ex);
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnIoChanged(
        void* data,
        void* portData,
        uint id,
        void* area,
        uint size
    )
    {
        unsafe
        {
            if (Resolve(data) is not { } filter)
            {
                return;
            }

            try
            {
                filter.OnIoChanged(portData, (SpaIoType)id, area, size);
            }
            catch (Exception ex)
            {
                filter.OnCallbackFaulted(nameof(OnIoChanged), ex);
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnParamChanged(void* data, void* portData, uint id, spa_pod* param)
    {
        unsafe
        {
            if (Resolve(data) is not { } filter)
            {
                return;
            }

            try
            {
                filter.OnParamChanged(portData, (SpaParamType)id, param);
            }
            catch (Exception ex)
            {
                filter.OnCallbackFaulted(nameof(OnParamChanged), ex);
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnCommand(void* data, spa_command* command)
    {
        unsafe
        {
            if (Resolve(data) is not { } filter)
            {
                return;
            }

            try
            {
                filter.OnCommand(command);
            }
            catch (Exception ex)
            {
                filter.OnCallbackFaulted(nameof(OnCommand), ex);
            }
        }
    }
}
