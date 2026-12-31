namespace PipeWire.NET.Media;

/// <summary>A buffer for a <see cref="PipeWireAudioOutput"/> to fill, valid until the callback returns.</summary>
public readonly ref struct AudioBuffer
{
    /// <param name="samples">Where the samples go.</param>
    /// <param name="sampleRate">The negotiated rate in hertz.</param>
    /// <param name="channels">The negotiated number of channels.</param>
    /// <param name="format">The negotiated format of a sample.</param>
    public AudioBuffer(Span<byte> samples, int sampleRate, int channels, AudioSampleFormat format)
    {
        Samples = samples;
        SampleRate = sampleRate;
        Channels = channels;
        Format = format;
    }

    /// <summary>
    /// Gets where the interleaved samples go, as many as the graph wants in this cycle. It still has what was in the buffer
    /// before.
    /// </summary>
    public Span<byte> Samples { get; }

    /// <summary>Gets the negotiated rate in hertz.</summary>
    public int SampleRate { get; }

    /// <summary>Gets the negotiated number of channels.</summary>
    public int Channels { get; }

    /// <summary>Gets the negotiated format of a sample.</summary>
    public AudioSampleFormat Format { get; }
}
