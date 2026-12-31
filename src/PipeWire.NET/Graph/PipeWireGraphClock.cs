#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>The clock of the graph in one cycle.</summary>
/// <remarks>All streams of a graph run on it, so <see cref="Time"/> and <see cref="Position"/> line audio up with video.</remarks>
/// <param name="Time">The time of the cycle on CLOCK_MONOTONIC.</param>
/// <param name="NextTime">When the next cycle is expected, on the same clock.</param>
/// <param name="Position">How many samples the graph has advanced.</param>
/// <param name="Duration">How many samples this cycle has: the quantum.</param>
/// <param name="RateNumerator">The length of a sample in seconds, its numerator: 1 of 1/48000.</param>
/// <param name="RateDenominator">Its denominator: 48000 of 1/48000.</param>
/// <param name="Delay">The delay the driver reports, in samples.</param>
/// <param name="RateDifference">How fast the clock runs against CLOCK_MONOTONIC, 1 for exactly as fast.</param>
[SupportedOSPlatform("linux")]
public readonly record struct PipeWireGraphClock(
    TimeSpan Time,
    TimeSpan NextTime,
    ulong Position,
    ulong Duration,
    uint RateNumerator,
    uint RateDenominator,
    long Delay,
    double RateDifference
)
{
    // SAFETY: the clock is read in the cycle it is for.

    /// <summary>Reads the clock out of the memory the stream shares with the daemon.</summary>
    /// <param name="clock">The clock.</param>
    /// <returns>A copy.</returns>
    /// <safety>The clock can be read for the length of the call.</safety>
    internal static unsafe PipeWireGraphClock From(spa_io_clock* clock)
    {
        unsafe
        {
            return new PipeWireGraphClock(
                Nanoseconds.ToTimeSpan((long)clock->nsec),
                Nanoseconds.ToTimeSpan((long)clock->next_nsec),
                clock->position,
                clock->duration,
                clock->rate.num,
                clock->rate.denom,
                clock->delay,
                clock->rate_diff
            );
        }
    }
}
