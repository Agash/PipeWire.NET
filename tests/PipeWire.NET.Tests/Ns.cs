namespace PipeWire.NET.Tests;

/// <summary>Times as the nanoseconds the tests count in.</summary>
internal static class Ns
{
    internal static TimeSpan Time(long nanoseconds) =>
        new(nanoseconds / TimeSpan.NanosecondsPerTick);

    internal static long InNs(this TimeSpan time) => time.Ticks * TimeSpan.NanosecondsPerTick;

    internal static long? InNs(this TimeSpan? time) => time?.InNs();
}
