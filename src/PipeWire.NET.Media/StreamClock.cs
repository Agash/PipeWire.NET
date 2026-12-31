#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>What <c>pw_stream_get_time_n</c> says: the graph's clock, which every stream shares, and what this one holds.</summary>
/// <param name="GraphTime">The time of the cycle on CLOCK_MONOTONIC, null when unknown.</param>
/// <param name="StreamPosition">The position in the media, null when unknown.</param>
/// <param name="Delay">The latency between the stream and the hardware.</param>
/// <param name="TicksPerSecond">The rate the position is counted in; 0 when unknown.</param>
/// <param name="Queue">What the stream holds.</param>
[StructLayout(LayoutKind.Auto)]
[SupportedOSPlatform("linux")]
internal readonly record struct StreamClock(
    TimeSpan? GraphTime,
    TimeSpan? StreamPosition,
    TimeSpan Delay,
    long TicksPerSecond,
    PipeWireStreamQueue Queue
)
{
    // SAFETY: the time is a local, and PipeWire is told its size.

    /// <summary>Gets a stream that could not be asked.</summary>
    internal static StreamClock Unknown => default;

    /// <summary>Asks a stream.</summary>
    /// <param name="stream">The stream, under the loop lock or on its processing thread.</param>
    /// <returns>Its clock, or null when it has none.</returns>
    /// <safety>The stream exists, and the caller is on the loop or holds its lock.</safety>
    internal static unsafe StreamClock? Read(pw_stream* stream)
    {
        unsafe
        {
            pw_time time;
            if (Native.pw_stream_get_time_n(stream, &time, (nuint)sizeof(pw_time)) != 0)
            {
                return null;
            }

            var queue = new PipeWireStreamQueue(
                time.queued,
                time.buffered,
                time.queued_buffers,
                time.avail_buffers
            );

            // The rate is seconds per tick. In 128-bit integers: a double loses whole samples once the count of ticks
            // passes 2^53, and 64 bits overflow. The delay is signed, latency can be compensated below zero.
            long numerator = time.rate.num,
                denominator = time.rate.denom;
            return denominator == 0
                ? new StreamClock(
                    Nanoseconds.ToTimeSpanOrNull(time.now),
                    StreamPosition: null,
                    default,
                    0,
                    queue
                )
                : new StreamClock(
                    Nanoseconds.ToTimeSpanOrNull(time.now),
                    Span((Int128)time.ticks, numerator, denominator),
                    Span(time.delay, numerator, denominator),
                    numerator == 0 ? 0 : denominator / numerator,
                    queue
                );
        }
    }

    /// <summary>The same for the application.</summary>
    internal PipeWireStreamTime ToStreamTime() =>
        new(GraphTime, StreamPosition, Delay, TicksPerSecond == 0 ? null : TicksPerSecond, Queue);

    private static TimeSpan Span(Int128 count, long numerator, long denominator) =>
        new((long)(count * numerator * TimeSpan.TicksPerSecond / denominator));
}
