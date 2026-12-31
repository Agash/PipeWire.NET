#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Media;

/// <summary>
/// What the daemon's messages do to a stream. <see cref="StreamListener"/> passes them on, on the loop thread with the lock held.
/// </summary>
/// <param name="core">The stream.</param>
/// <param name="owner">The application's stream object, which has the handlers.</param>
/// <param name="name">The name of the stream's node.</param>
/// <param name="logger">Where the stream logs.</param>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1031",
    Justification = "An exception that leaves a native callback ends the process, so what the callback raised is recorded instead."
)]
internal sealed partial class StreamEvents(
    PipeWireStreamCore core,
    PipeWireStream owner,
    string name,
    ILogger logger
)
{
    // SAFETY: what the stream hands a callback is valid for the callback, and nothing of it is kept but buffers,
    // until they are removed.
    private readonly ILogger _logger = logger;

    /// <summary>A cycle.</summary>
    internal void OnProcess()
    {
        unsafe
        {
            core.Buffers.Process(core.Stream);
        }
    }

    /// <summary>A buffer joins the pool.</summary>
    /// <param name="buffer">The buffer.</param>
    /// <safety>The buffer stays valid until the stream removes it.</safety>
    internal unsafe void OnAddBuffer(pw_buffer* buffer)
    {
        try
        {
            unsafe
            {
                owner.OnAddBuffer(buffer);
            }
        }
        catch (Exception exception)
        {
            // Deliberately not logged: the application reads it from the stream, like those of its other handlers.
            core.Faults.Record(exception);
        }
    }

    /// <summary>A buffer leaves the pool.</summary>
    /// <param name="buffer">The buffer.</param>
    /// <safety>The buffer is still valid for the length of the call.</safety>
    internal unsafe void OnRemoveBuffer(pw_buffer* buffer)
    {
        try
        {
            unsafe
            {
                core.Buffers.Removed(buffer);
                owner.OnRemoveBuffer(buffer);
            }
        }
        catch (Exception exception)
        {
            // Deliberately not logged: the application reads it from the stream, like those of its other handlers.
            core.Faults.Record(exception);
        }
    }

    /// <summary>The state changed.</summary>
    /// <param name="previous">The state before.</param>
    /// <param name="current">The state now.</param>
    /// <param name="error">Why, when it is the error state.</param>
    /// <safety>
    /// What the pointers lead to is valid for the length of the call, as it is in the callback this answers.
    /// </safety>
    internal unsafe void OnStateChanged(
        PipeWireStreamState previous,
        PipeWireStreamState current,
        sbyte* error
    )
    {
        try
        {
            string? reason;
            unsafe
            {
                reason = error is null ? null : DaemonText.String(error);
            }

            if (reason is not null)
            {
                LogStreamError(reason);
            }

            LogStateChanged(previous, current);

            if (current == PipeWireStreamState.Error)
            {
                core.FailWaits(
                    new PipeWireRequestRefusedException(
                        "pw_stream_connect",
                        0,
                        core.TargetNodeId,
                        reason ?? $"stream '{name}' reported no reason"
                    )
                );
            }
            else if (current == PipeWireStreamState.Unconnected)
            {
                // The daemon is gone, or the stream is being disposed.
                core.FailWaits(
                    new PipeWireConnectionClosedException("pw_stream", -NativeLibc.EPIPE)
                );
            }
            else if (current is PipeWireStreamState.Paused or PipeWireStreamState.Streaming)
            {
                // Upstream sets the node's id and then moves the stream to Paused (proxy_bound_props in stream.c).
                if (core.NodeId is { } node)
                {
                    core.Start.Bound(node);
                }

                if (current == PipeWireStreamState.Streaming)
                {
                    core.Start.Running();
                }
            }

            core.Cycles.OnStateChanged(current);

            // A frame pushed before this state is queued, but the cycle it asked for could not run and nothing asks
            // again. pipewiresink triggers here for the same reason (on_state_changed).
            if (current == PipeWireStreamState.Streaming && core.Buffers.ProducerDequeues)
            {
                core.Cycles.Trigger();
            }

            owner.OnStateChanged(new PipeWireStreamStateChange(previous, current, reason));
        }
        catch (Exception exception)
        {
            LogStateHandlerThrew(exception);
        }
    }

    /// <summary>A param was set or withdrawn.</summary>
    /// <param name="id">Which.</param>
    /// <param name="param">Its value, null when withdrawn.</param>
    /// <safety>
    /// What the pointers lead to is valid for the length of the call, as it is in the callback this answers.
    /// </safety>
    internal unsafe void OnParamChanged(SpaParamType id, spa_pod* param)
    {
        unsafe
        {
            LogParamChanged((uint)id);
            if (id == SpaParamType.Format)
            {
                OnFormat(ForeignPod.Object(param), isWithdrawn: param is null);
            }
            else if (id == SpaParamType.PeerCapability && param is not null)
            {
                OnPeerCapability(ForeignPod.Object(param));
            }
        }
    }

    /// <summary>A control was reported.</summary>
    /// <param name="id">Its SPA property.</param>
    /// <param name="control">The control, null when it went away.</param>
    /// <safety>
    /// What the pointers lead to is valid for the length of the call, as it is in the callback this answers.
    /// </safety>
    internal unsafe void OnControlInfo(uint id, pw_stream_control* control)
    {
        try
        {
            unsafe
            {
                core.Controls.Update(SpaKey.FromRaw(id), control);
            }
        }
        catch (Exception exception)
        {
            LogControlInfoThrew(exception);
        }
    }

    /// <summary>The queue has played out.</summary>
    internal void OnDrained() => core.Drained.Report();

    /// <summary>The daemon sent the node a command.</summary>
    /// <param name="command">The command.</param>
    /// <safety>
    /// What the pointers lead to is valid for the length of the call, as it is in the callback this answers.
    /// </safety>
    internal unsafe void OnCommand(spa_command* command)
    {
        try
        {
            unsafe
            {
                // Commands for other objects use the same numbers for other things.
                if (command is not null && command->body.body.type == (uint)SpaType.CommandNode)
                {
                    owner.OnCommand((SpaNodeCommand)command->body.body.id);
                }
            }
        }
        catch (Exception exception)
        {
            LogCommandHandlerThrew(exception);
        }
    }

    private void OnFormat(SpaObject? param, bool isWithdrawn)
    {
        using Activity? span = PipeWireDiagnostics.Source.StartActivity(
            "pipewire.stream.negotiate"
        );
        span?.SetTag("pipewire.stream.name", name);
        try
        {
            if (param is null && !isWithdrawn)
            {
                throw new InvalidOperationException("The format cannot be read.");
            }

            owner.OnFormat(param);
            if (param is not null)
            {
                owner.OnFormatSet();
            }
        }
        catch (Exception exception)
        {
            LogFormatHandlerThrew(exception);

            // Told to the graph as well, as pipewiresrc does with a format it cannot take: a peer would wait forever for a
            // negotiation that nobody finishes.
            using StreamAccess access = core.Enter();
            if (access.IsOpen)
            {
                unsafe
                {
                    Native.pw_stream_set_error(
                        access.Stream,
                        -NativeLibc.EINVAL,
                        $"format handler failed: {exception.Message}"
                    );
                }
            }
        }
    }

    private void OnPeerCapability(SpaObject? param)
    {
        try
        {
            owner.OnPeerCapability(param);
        }
        catch (Exception exception)
        {
            LogPeerHandlerThrew(exception);
        }
    }

    [LoggerMessage(EventId = 2000, Level = LogLevel.Debug, Message = "state {Old} -> {New}")]
    private partial void LogStateChanged(PipeWireStreamState old, PipeWireStreamState @new);

    [LoggerMessage(EventId = 2001, Level = LogLevel.Error, Message = "stream error: {Error}")]
    private partial void LogStreamError(string error);

    [LoggerMessage(EventId = 2002, Level = LogLevel.Trace, Message = "param_changed id={Id}")]
    private partial void LogParamChanged(uint id);

    [LoggerMessage(
        EventId = 2005,
        Level = LogLevel.Error,
        Message = "a node command handler threw"
    )]
    private partial void LogCommandHandlerThrew(Exception exception);

    [LoggerMessage(
        EventId = 2006,
        Level = LogLevel.Error,
        Message = "a stream state handler threw"
    )]
    private partial void LogStateHandlerThrew(Exception exception);

    [LoggerMessage(
        EventId = 2007,
        Level = LogLevel.Error,
        Message = "a control report could not be read"
    )]
    private partial void LogControlInfoThrew(Exception exception);

    [LoggerMessage(
        EventId = 2008,
        Level = LogLevel.Error,
        Message = "a format could not be taken; the stream is in error"
    )]
    private partial void LogFormatHandlerThrew(Exception exception);

    [LoggerMessage(
        EventId = 2011,
        Level = LogLevel.Error,
        Message = "the peer's capabilities could not be answered; an inactive stream stays inactive"
    )]
    private partial void LogPeerHandlerThrew(Exception exception);
}
