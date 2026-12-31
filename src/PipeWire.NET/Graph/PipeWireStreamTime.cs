using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>Where a stream stands, as of the moment it was asked.</summary>
/// <param name="GraphTime">The time of the last cycle on CLOCK_MONOTONIC, null when unknown.</param>
/// <param name="StreamPosition">The position in the stream's media, null when unknown.</param>
/// <param name="Delay">
/// The latency between the stream and the hardware. What a playback stream writes now is heard after this and what is still
/// queued before it, which <c>PipeWireAudioOutput.PlaybackLatency</c> adds up; what a capture stream reads now left the
/// device this long ago.
/// </param>
/// <param name="Rate">The rate the queue is counted in, in ticks per second, null when unknown.</param>
/// <param name="Queue">What the stream holds.</param>
[SupportedOSPlatform("linux")]
public readonly record struct PipeWireStreamTime(
    TimeSpan? GraphTime,
    TimeSpan? StreamPosition,
    TimeSpan Delay,
    long? Rate,
    PipeWireStreamQueue Queue
);
