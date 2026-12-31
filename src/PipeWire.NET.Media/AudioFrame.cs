using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>A chunk of audio, lent by <see cref="PipeWireAudioCapture.FrameReady"/> or by an <see cref="OwnedAudioFrame"/>.</summary>
/// <remarks>
/// Its samples are overwritten once the handler has returned. <see cref="Copy"/> keeps them.
/// </remarks>
[SupportedOSPlatform("linux")]
public readonly ref struct AudioFrame
{
    internal AudioFrame(ReadOnlySpan<byte> samples) => Samples = samples;

    /// <summary>Gets the samples, those of all channels one after another.</summary>
    public ReadOnlySpan<byte> Samples { get; }

    /// <summary>Gets the samples per second and channel.</summary>
    public int SampleRate { get; internal init; }

    /// <summary>Gets how many channels there are.</summary>
    public int Channels { get; internal init; }

    /// <summary>Gets the format of a sample.</summary>
    public AudioSampleFormat Format { get; internal init; }

    /// <summary>Gets the number of the chunk in its stream.</summary>
    public ulong SequenceNumber { get; internal init; }

    /// <summary>Gets when the first sample belongs.</summary>
    public FrameTiming Timing { get; internal init; }

    /// <summary>Gets how many samples each channel has; 0 in a format this library does not know.</summary>
    public int SamplesPerChannel
    {
        get
        {
            // The producer says how many channels there are, so there can be none.
            int size = Channels * Format.BytesPerSample();
            return size <= 0 ? 0 : Samples.Length / size;
        }
    }

    /// <summary>Gets or initializes the stream whose handler has the chunk, null for a copy.</summary>
    internal StreamBuffers? Buffers { get; init; }

    /// <summary>Copies the chunk to keep it.</summary>
    /// <returns>The copy.</returns>
    public OwnedAudioFrame Copy() => new(this);

    /// <summary>
    /// Gives the chunk back unread, for a consumer that is behind. It does not count as consumed then, which rate controllers
    /// rely on.
    /// </summary>
    /// <exception cref="InvalidOperationException">The handler has returned.</exception>
    public void Skip() => Buffers?.SkipCurrent();
}
