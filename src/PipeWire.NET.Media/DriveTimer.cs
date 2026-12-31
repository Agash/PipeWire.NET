#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>Runs a cycle of a driving stream at an interval, from a timer on the loop the stream processes on.</summary>
/// <remarks>
/// The timer runs only while the stream is streaming, as upstream's driver examples do from their state handler: cycles
/// asked for while it is paused would be for a node that is not scheduled.
/// </remarks>
/// <param name="core">The stream.</param>
[SupportedOSPlatform("linux")]
internal sealed class DriveTimer(PipeWireStreamCore core)
{
    // SAFETY: the timer belongs to the stream's data loop, is made and destroyed while the stream exists, and
    // calls a static function.
    // Under the loop lock.
    private unsafe spa_source* _timer;

    /// <summary>Gets or sets how long from one cycle to the next, null for none.</summary>
    internal TimeSpan? Interval { get; set; }

    /// <summary>Gets or sets the stream's state.</summary>
    internal PipeWireStreamState State { get; set; }

    /// <summary>Starts or stops the timer to match the interval and the stream's state.</summary>
    /// <returns>False when the loop has no timers, or refused this one.</returns>
    internal bool Apply()
    {
        using StreamAccess access = core.Enter();
        if (!access.IsOpen)
        {
            return true;
        }

        // Read under the lock: the interval is set on any thread and the state on the loop, and whichever applies last
        // has to see both.
        TimeSpan? interval = State == PipeWireStreamState.Streaming ? Interval : null;
        unsafe
        {
            if (_timer is null && interval is null)
            {
                return true;
            }

            pw_loop* loop = Native.pw_stream_get_data_loop(access.Stream);
            if (loop is null || loop->utils is null)
            {
                return false;
            }

            if (_timer is null)
            {
                _timer = Native.spa_loop_utils_add_timer(loop->utils, &OnTimer, core.CallbackData);
                if (_timer is null)
                {
                    return false;
                }
            }

            // Zero stops it.
            PosixTimespec period = default;
            if (interval is { } time)
            {
                period.tv_sec = (nint)(time.Ticks / TimeSpan.TicksPerSecond);
                period.tv_nsec = (nint)(
                    time.Ticks % TimeSpan.TicksPerSecond * TimeSpan.NanosecondsPerTick
                );
            }

            PosixTimespec first = period;
            return Native.spa_loop_utils_update_timer(
                    loop->utils,
                    _timer,
                    &first,
                    &period,
                    absolute: false
                ) == 0;
        }
    }

    /// <summary>Removes the timer, while the loop it belongs to still exists.</summary>
    /// <param name="stream">The stream, under the loop lock.</param>
    /// <safety>The stream is the one the timer was made for, and still exists.</safety>
    internal unsafe void Destroy(pw_stream* stream)
    {
        unsafe
        {
            if (_timer is null)
            {
                return;
            }

            pw_loop* loop = Native.pw_stream_get_data_loop(stream);
            if (loop is not null && loop->utils is not null)
            {
                Native.spa_loop_utils_destroy_source(loop->utils, _timer);
            }

            _timer = null;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnTimer(void* data, ulong expirations)
    {
        unsafe
        {
            StreamListener.Resolve(data)?.Cycles.TriggerFromDataLoop();
        }
    }
}
