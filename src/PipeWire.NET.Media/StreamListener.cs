#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>
/// The callbacks <c>pw_stream</c> calls. Each finds its stream and passes the call on; they run on the loop thread with the
/// loop's lock held.
/// </summary>
/// <remarks>These are native frames: an exception that escaped one would end the process.</remarks>
[SupportedOSPlatform("linux")]
internal static class StreamListener
{
    // SAFETY: the callbacks are static functions with the signatures of pw_stream_events, and the user data is a
    // handle that is freed after the stream.

    /// <summary>Writes the callbacks into a zeroed table of events.</summary>
    /// <safety>The table can be written, and starts out zeroed.</safety>
    internal static unsafe void FillEvents(pw_stream_events* events)
    {
        unsafe
        {
            events->version = NativeConstants.PW_VERSION_STREAM_EVENTS;
            events->process = &OnProcess;
            events->state_changed = &OnStateChanged;
            events->param_changed = &OnParamChanged;
            events->control_info = &OnControlInfo;
            events->io_changed = &OnIoChanged;
            events->drained = &OnDrained;
            events->command = &OnCommand;
            events->trigger_done = &OnTriggerDone;
            events->add_buffer = &OnAddBuffer;
            events->remove_buffer = &OnRemoveBuffer;
        }
    }

    /// <summary>The stream a callback belongs to, null when it is gone.</summary>
    /// <param name="data">What the callback was registered with: a weak handle of the stream.</param>
    /// <param name="evenDisposed">Whether a stream that is being disposed still counts.</param>
    /// <safety>
    /// The data is what <see cref="PipeWireStreamCore.CallbackData"/> gave out, and has not been freed.
    /// </safety>
    internal static unsafe PipeWireStreamCore? Resolve(void* data, bool evenDisposed = false)
    {
        try
        {
            unsafe
            {
                return
                    GCHandle.FromIntPtr((nint)data).Target is PipeWireStreamCore core
                    && (evenDisposed || !core.IsDisposed)
                    ? core
                    : null;
            }
        }
        catch (InvalidOperationException)
        {
            // Deliberately not logged: a freed handle, and the stream that has the logger is the one that is gone.
            return null;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnProcess(void* data)
    {
        unsafe
        {
            Resolve(data)?.Events.OnProcess();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnStateChanged(
        void* data,
        PipeWireStreamState previous,
        PipeWireStreamState current,
        sbyte* error
    )
    {
        unsafe
        {
            // Also while the stream is going: its last state is what a waiting application wants to hear.
            Resolve(data, evenDisposed: true)?.Events.OnStateChanged(previous, current, error);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnParamChanged(void* data, uint id, spa_pod* param)
    {
        unsafe
        {
            Resolve(data)?.Events.OnParamChanged((SpaParamType)id, param);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnControlInfo(void* data, uint id, pw_stream_control* control)
    {
        unsafe
        {
            Resolve(data)?.Events.OnControlInfo(id, control);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnIoChanged(void* data, uint id, void* area, uint size)
    {
        unsafe
        {
            Resolve(data)?.Cycles.OnIoChanged((SpaIoType)id, area, size);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnDrained(void* data)
    {
        unsafe
        {
            Resolve(data)?.Events.OnDrained();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnCommand(void* data, spa_command* command)
    {
        unsafe
        {
            Resolve(data)?.Events.OnCommand(command);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnTriggerDone(void* data)
    {
        unsafe
        {
            Resolve(data)?.Cycles.OnTriggerDone();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnAddBuffer(void* data, pw_buffer* buffer)
    {
        unsafe
        {
            Resolve(data)?.Events.OnAddBuffer(buffer);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnRemoveBuffer(void* data, pw_buffer* buffer)
    {
        unsafe
        {
            // Also while the stream is going: what the owner gave the buffer is freed here.
            Resolve(data, evenDisposed: true)?.Events.OnRemoveBuffer(buffer);
        }
    }
}
