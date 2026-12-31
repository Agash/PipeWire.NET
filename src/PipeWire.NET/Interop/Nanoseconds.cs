namespace PipeWire.NET.Interop;

/// <summary>PipeWire counts time in nanoseconds, .NET in ticks of a hundred.</summary>
internal static class Nanoseconds
{
    /// <summary>A time PipeWire gave.</summary>
    /// <param name="nanoseconds">The nanoseconds.</param>
    /// <returns>The same, to a hundred nanoseconds.</returns>
    internal static TimeSpan ToTimeSpan(long nanoseconds) =>
        new(nanoseconds / TimeSpan.NanosecondsPerTick);

    /// <summary>A time PipeWire gave, where a negative one means that there is none.</summary>
    /// <param name="nanoseconds">The nanoseconds.</param>
    /// <returns>The time, or null.</returns>
    internal static TimeSpan? ToTimeSpanOrNull(long nanoseconds) =>
        nanoseconds < 0 ? null : ToTimeSpan(nanoseconds);

    /// <summary>A time for PipeWire.</summary>
    /// <param name="time">The time.</param>
    /// <returns>The nanoseconds.</returns>
    /// <exception cref="OverflowException">The time is longer than 292 years.</exception>
    internal static long From(TimeSpan time) => checked(time.Ticks * TimeSpan.NanosecondsPerTick);
}
