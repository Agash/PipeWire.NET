#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Diagnostics;
using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>
/// A stream that gives media to the graph: <see cref="PipeWireAudioOutput"/> or <see cref="PipeWireVideoOutput"/>.
/// </summary>
[SupportedOSPlatform("linux")]
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Naming",
    "CA1711",
    Justification = "A stream is what PipeWire calls a connection that carries media."
)]
public abstract class PipeWireOutputStream : PipeWireStream
{
    // SAFETY: the buffer is the stream's for the length of the cycle, and the header is only written where there
    // is one.
    private protected PipeWireOutputStream(PipeWireContext context, string name)
        : base(context, name) { }

    /// <summary>
    /// Gets or sets the presentation time of the next buffer, on CLOCK_MONOTONIC; null, the default, for the time it is published. Holds for
    /// one buffer: set it in the handler that fills it, or before publishing a pushed frame.
    /// </summary>
    /// <remarks>
    /// For media that has a time already, as from a network sender. Give audio and video their times on the same clock and a
    /// consumer can line them up. On Linux <c>Stopwatch.GetElapsedTime(0)</c> is the time now on that clock.
    /// <see cref="PipeWireStream.GraphClock"/> is not the same: it stands still in a graph whose driver does not write it, as
    /// with GStreamer's pipewiresink for video.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The time is negative.</exception>
    public TimeSpan? NextPresentationTime
    {
        get;
        set
        {
            if (value is { } time)
            {
                ArgumentOutOfRangeException.ThrowIfLessThan(time, TimeSpan.Zero, nameof(value));
            }

            field = value;
        }
    }

    /// <summary>Waits until everything queued has been played.</summary>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>A task that ends when the queue is empty.</returns>
    /// <exception cref="InvalidOperationException">The stream is not connected.</exception>
    public Task DrainAsync(CancellationToken cancellationToken = default) =>
        Core.DrainAsync(cancellationToken);

    /// <summary>Writes the presentation time into a buffer's header, when it has one.</summary>
    /// <param name="buffer">The buffer.</param>
    private protected unsafe void StampPresentationTime(pw_buffer* buffer)
    {
        // .NET reads CLOCK_MONOTONIC too, which is what the graph runs on.
        TimeSpan time = NextPresentationTime ?? Stopwatch.GetElapsedTime(0);
        NextPresentationTime = null;
        unsafe
        {
            var header = (spa_meta_header*)
                BufferMetadata.FindMeta(
                    buffer->buffer,
                    SpaMetaType.Header,
                    (uint)sizeof(spa_meta_header)
                );
            if (header is not null)
            {
                header->pts = Nanoseconds.From(time);
            }
        }
    }
}
