#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Media;

/// <summary>The cycles of a stream: the clock they run by, and asking for one when the stream drives its graph.</summary>
/// <param name="core">The stream.</param>
/// <param name="logger">Where the stream logs.</param>
[SupportedOSPlatform("linux")]
internal sealed partial class StreamCycles(PipeWireStreamCore core, ILogger logger)
{
    // SAFETY: the areas are the ones the stream announced last, taken only when they are large enough, and
    // withdrawn on the loop that reads them.
    private readonly ILogger _logger = logger;
    private readonly DriveTimer _timer = new(core);
    private readonly LoopSignal _ended = new();

    // The graph hands these areas out once and updates them in place every cycle. Under the loop lock.
    private unsafe spa_io_position* _position;
    private unsafe spa_io_rate_match* _rateMatch;

    private PipeWireStreamState _state;

    /// <summary>Gets a value indicating whether the daemon has made this stream the driver of its graph.</summary>
    internal bool IsDriving
    {
        get
        {
            using StreamAccess access = core.Enter();
            unsafe
            {
                return access.IsOpen && core.HasNode && Native.pw_stream_is_driving(access.Stream);
            }
        }
    }

    /// <summary>Gets the graph's clock in the last cycle, null when the graph has not offered one.</summary>
    internal PipeWireGraphClock? GraphClock
    {
        get
        {
            using StreamAccess access = core.Enter();
            unsafe
            {
                if (!access.IsOpen || _position is null)
                {
                    return null;
                }

                return PipeWireGraphClock.From(&_position->clock);
            }
        }
    }

    /// <summary>Gets what the resampler does, null when nothing resamples this stream.</summary>
    internal PipeWireRateMatch? RateMatch
    {
        get
        {
            using StreamAccess access = core.Enter();
            unsafe
            {
                return !access.IsOpen || _rateMatch is null
                    ? null
                    : new PipeWireRateMatch(
                        _rateMatch->delay,
                        _rateMatch->size,
                        _rateMatch->rate,
                        _rateMatch->flags
                    );
            }
        }
    }

    /// <summary>Gets or sets how often a driving stream runs a cycle by itself, null for never.</summary>
    internal TimeSpan? DriveInterval
    {
        get => _timer.Interval;
        set
        {
            _timer.Interval = value;
            ApplyTimer();
        }
    }

    /// <summary>Waits until every cycle asked for has run, so that the stream can go.</summary>
    /// <remarks>
    /// <c>pw_stream_trigger_process</c> only queues one, and a cycle that runs after the stream is gone would call into a node
    /// without callbacks (<c>do_trigger_driver</c> in stream.c).
    /// </remarks>
    /// <param name="stream">A connected stream, with nobody left who asks for more.</param>
    /// <safety>The stream exists, and the caller is on the loop or holds its lock.</safety>
    internal static unsafe void Flush(pw_stream* stream)
    {
        unsafe
        {
            _ = LoopCalls.Invoke(Native.pw_stream_get_data_loop(stream), &OnInvoked);
        }
    }

    /// <summary>Runs a cycle when this stream drives the graph.</summary>
    /// <remarks>
    /// Upstream passes the request of a stream that does not drive on to the node that does, and one that cannot run
    /// cycles on request, an audio adapter for one, answers every request with an error.
    /// </remarks>
    internal void Trigger()
    {
        using StreamAccess access = core.Enter();
        unsafe
        {
            if (!access.IsOpen || !core.HasNode || !Native.pw_stream_is_driving(access.Stream))
            {
                return;
            }

            // The processing thread reads the clock, so it is written under that loop's lock.
            _ = LoopCalls.Locked(
                Native.pw_stream_get_data_loop(access.Stream),
                &OnPublishClock,
                core.CallbackData
            );
            int result = Native.pw_stream_trigger_process(access.Stream);
            LogTriggered(result);
        }
    }

    /// <summary>The same from the timer, on the loop the stream processes on.</summary>
    internal void TriggerFromDataLoop()
    {
        using StreamAccess access = core.Enter();
        if (!access.IsOpen)
        {
            return;
        }

        unsafe
        {
            if (Native.pw_stream_is_driving(access.Stream))
            {
                PublishClock(access.Stream);
            }

            _ = Native.pw_stream_trigger_process(access.Stream);
        }
    }

    /// <summary>Runs a cycle and waits for its end.</summary>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <exception cref="InvalidOperationException">The stream does not drive its graph.</exception>
    internal async Task RunAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(core.IsDisposed, core);

        // Upstream reports the end of a cycle to a driver only (stream.c, driver_end && using_trigger).
        if (!IsDriving)
        {
            throw new InvalidOperationException(
                "The stream does not drive the graph, so nothing would report the end of the cycle. "
                    + "Connect it as a driver and check IsDriving."
            );
        }

        // A stream becomes the driver before it runs, and a cycle asked for in between never happens.
        await core.Start.WaitUntilRunningAsync(cancellationToken).ConfigureAwait(false);
        Task done = _ended.NextAsync();
        Trigger();
        await done.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The graph gives or takes a shared area.</summary>
    /// <param name="id">What it holds.</param>
    /// <param name="area">The area, null when it is taken away.</param>
    /// <param name="size">Its size.</param>
    /// <safety>The area stays valid until the stream announces another for the same id.</safety>
    internal unsafe void OnIoChanged(SpaIoType id, void* area, uint size)
    {
        unsafe
        {
            if (id == SpaIoType.Position)
            {
                _position = size >= (uint)sizeof(spa_io_position) ? (spa_io_position*)area : null;
            }
            else if (id == SpaIoType.RateMatch)
            {
                _rateMatch =
                    size >= (uint)sizeof(spa_io_rate_match) ? (spa_io_rate_match*)area : null;
            }
        }
    }

    /// <summary>The stream has another state.</summary>
    /// <param name="state">The state.</param>
    internal void OnStateChanged(PipeWireStreamState state)
    {
        _state = state;
        ApplyTimer();
    }

    /// <summary>The cycle asked for has ended.</summary>
    internal void OnTriggerDone()
    {
        LogTriggerDone(_ended.IsAwaited);
        _ended.Report();
    }

    /// <summary>Ends the waits for a cycle.</summary>
    /// <param name="exception">Why.</param>
    internal void Fail(Exception exception) => _ended.Fail(exception);

    /// <summary>Removes the timer.</summary>
    /// <param name="stream">The stream, under the loop lock.</param>
    /// <safety>The stream exists, and the caller is on the loop or holds its lock.</safety>
    internal unsafe void StopTimer(pw_stream* stream)
    {
        unsafe
        {
            _timer.Destroy(stream);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnPublishClock(
        spa_loop* loop,
        bool isAsync,
        uint seq,
        void* data,
        nuint size,
        void* userData
    )
    {
        unsafe
        {
            if (StreamListener.Resolve(userData) is { } core)
            {
                core.Cycles.PublishClock(core.Stream);
            }
        }

        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnInvoked(
        spa_loop* loop,
        bool isAsync,
        uint seq,
        void* data,
        nuint size,
        void* userData
    ) => 0;

    private void ApplyTimer()
    {
        if (!_timer.Apply(_state))
        {
            LogTimerRefused();
        }
    }

    /// <summary>Writes the graph's clock for a cycle this stream is about to run.</summary>
    /// <remarks>
    /// <para>
    /// The driver writes the clock every node of its graph is stamped with. Driver nodes do (<c>support/node-driver.c</c>,
    /// <c>null-audio-sink.c</c>), <c>pw_stream_trigger_process</c> does not, and without this every consumer would see a
    /// clock that stands still. GStreamer's pipewiresink does the same before each trigger (<c>update_time</c>), with a
    /// correction against its own clock; here quantum and rate are the ones the daemon asked for.
    /// </para>
    /// <para>Only on the data loop or under its lock, and only while driving: the area belongs to the driver.</para>
    /// </remarks>
    private unsafe void PublishClock(pw_stream* stream)
    {
        unsafe
        {
            if (_position is null)
            {
                return;
            }

            spa_io_clock* clock = &_position->clock;
            ulong duration = clock->target_duration;
            spa_fraction rate = clock->target_rate;
            if (duration == 0 || rate.denom == 0)
            {
                return;
            }

            ulong now = Native.pw_stream_get_nsec(stream);

            // The position moves on by the cycle that has just ended.
            clock->position += clock->duration;
            clock->nsec = now;
            clock->duration = duration;
            clock->rate = rate;
            clock->next_nsec =
                now + (ulong)((UInt128)duration * rate.num * 1_000_000_000UL / rate.denom);
            clock->rate_diff = 1.0;
        }
    }

    [LoggerMessage(EventId = 2009, Level = LogLevel.Trace, Message = "trigger_process -> {Result}")]
    private partial void LogTriggered(int result);

    [LoggerMessage(
        EventId = 2010,
        Level = LogLevel.Trace,
        Message = "trigger_done (a wait was pending: {Pending})"
    )]
    private partial void LogTriggerDone(bool pending);

    [LoggerMessage(
        EventId = 2012,
        Level = LogLevel.Warning,
        Message = "the loop refused the timer that paces this stream; it runs no cycles by itself"
    )]
    private partial void LogTimerRefused();
}
