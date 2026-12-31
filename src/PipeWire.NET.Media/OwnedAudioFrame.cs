using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>A copy of a chunk of audio, which stays readable after its handler has returned.</summary>
[SupportedOSPlatform("linux")]
public sealed class OwnedAudioFrame
{
    private readonly byte[] _samples;

    internal OwnedAudioFrame(in AudioFrame frame)
    {
        _samples = [.. frame.Samples];
        SampleRate = frame.SampleRate;
        Channels = frame.Channels;
        Format = frame.Format;
        SequenceNumber = frame.SequenceNumber;
        Timing = frame.Timing;
    }

    /// <inheritdoc cref="AudioFrame.Samples"/>
    public ReadOnlyMemory<byte> Samples => _samples;

    /// <inheritdoc cref="AudioFrame.SampleRate"/>
    public int SampleRate { get; }

    /// <inheritdoc cref="AudioFrame.Channels"/>
    public int Channels { get; }

    /// <inheritdoc cref="AudioFrame.Format"/>
    public AudioSampleFormat Format { get; }

    /// <inheritdoc cref="AudioFrame.SequenceNumber"/>
    public ulong SequenceNumber { get; }

    /// <inheritdoc cref="AudioFrame.Timing"/>
    public FrameTiming Timing { get; }

    /// <summary>Gets the chunk as its handler got it.</summary>
    public AudioFrame Frame =>
        new(_samples)
        {
            SampleRate = SampleRate,
            Channels = Channels,
            Format = Format,
            SequenceNumber = SequenceNumber,
            Timing = Timing,
        };
}
