#pragma warning disable CA2000 // The frame is kept, and disposed by whoever takes it or by the next one.
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Media;

/// <summary>The newest frame of a capture, kept for a consumer that asks for it on its own clock.</summary>
/// <param name="logger">Where a frame that could not be kept is reported.</param>
[SupportedOSPlatform("linux")]
internal sealed partial class LatestFrame(ILogger logger)
{
    private readonly ILogger _logger = logger;
    private OwnedVideoFrame? _frame;

    /// <summary>Keeps a frame instead of the one before.</summary>
    /// <param name="frame">The frame, in its handler.</param>
    internal void Keep(in VideoFrame frame)
    {
        OwnedVideoFrame kept;
        try
        {
            kept = frame.Hold();
        }
        catch (IOException exception)
        {
            // The process is out of descriptors. The handler still gets the frame, so the stream goes on.
            LogNotKept(exception);
            return;
        }

        Interlocked.Exchange(ref _frame, kept)?.Dispose();
    }

    /// <summary>Takes the frame, once.</summary>
    /// <returns>The frame, or null when no new one came.</returns>
    internal OwnedVideoFrame? Take() => Interlocked.Exchange(ref _frame, value: null);

    [LoggerMessage(EventId = 2110, Level = LogLevel.Warning, Message = "a frame could not be kept")]
    private partial void LogNotKept(Exception exception);
}
