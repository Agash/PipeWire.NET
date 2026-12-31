using System.Runtime.InteropServices;

namespace PipeWire.NET.Media;

/// <summary>When a frame of video or a chunk of audio belongs.</summary>
/// <remarks>
/// <para>
/// Every time is on CLOCK_MONOTONIC unless it says otherwise: the time since the computer started, without suspends. On
/// Linux <c>Stopwatch.GetElapsedTime(0)</c> reads the same clock.
/// </para>
/// <para>
/// Video is lined up by <see cref="PresentationTime"/>. Audio passes through converters and mixers, which drop it, so audio is
/// lined up by <see cref="QueuedTime"/>.
/// </para>
/// </remarks>
[StructLayout(LayoutKind.Auto)]
public readonly record struct FrameTiming
{
    /// <summary>Gets or initializes the producer's timestamp, from the header of the buffer; null when it has none.</summary>
    /// <remarks>
    /// On the producer's clock. This library's outputs and upstream's examples use CLOCK_MONOTONIC, GStreamer's pipewiresink
    /// the running time of its pipeline.
    /// </remarks>
    public TimeSpan? PresentationTime { get; init; }

    /// <summary>Gets or initializes the time of the cycle the buffer was queued in, null when the daemon did not say.</summary>
    public TimeSpan? QueuedTime { get; init; }

    /// <summary>Gets or initializes the time of the cycle that delivered the buffer, which all buffers of a cycle share; null when unknown.</summary>
    /// <remarks>
    /// It stands still in a graph whose driver does not write its clock, as with GStreamer's pipewiresink for video.
    /// </remarks>
    public TimeSpan? GraphTime { get; init; }

    /// <summary>Gets or initializes the position in the stream's media, null when unknown.</summary>
    public TimeSpan? StreamPosition { get; init; }

    /// <summary>
    /// Gets or initializes how long ago the media left its source: it is from about <see cref="GraphTime"/> minus this. Negative when a latency
    /// offset makes up for more than there is.
    /// </summary>
    public TimeSpan Delay { get; init; }
}
