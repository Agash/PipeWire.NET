using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>
/// The format an exported node offers, and the buffer shape it wants for it.
/// </summary>
/// <remarks>
/// A node that implements itself has to answer the graph's questions about what it carries, which a
/// stream does not: <c>pw_stream</c> builds these pods from its constructor arguments. This is the
/// same information, in the form <see cref="PipeWireNodeProvider"/> hands back when the graph
/// enumerates its port parameters.
/// </remarks>
[SupportedOSPlatform("linux")]
public sealed record PipeWireExportedFormat
{
    // SAFETY: only the size of a struct is taken.
    private PipeWireExportedFormat(
        int rate,
        int channels,
        SpaAudioFormat sampleFormat,
        int bytesPerSample
    )
    {
        Rate = rate;
        Channels = channels;
        SampleFormat = sampleFormat;
        BytesPerSample = bytesPerSample;
    }

    // The ranges EnumFormat advertises. A settled format outside them is one this node never offered,
    // so From refuses it rather than trusting the peer's arithmetic.
    private const int MaxRate = 384_000;
    private const int MaxChannels = 64;

    /// <summary>Gets the sample rate in frames per second.</summary>
    public int Rate { get; }

    /// <summary>Gets the channel count.</summary>
    public int Channels { get; }

    /// <summary>Gets the sample encoding.</summary>
    public SpaAudioFormat SampleFormat { get; }

    /// <summary>Gets how many bytes one sample of one channel occupies.</summary>
    public int BytesPerSample { get; }

    /// <summary>Gets how many bytes one frame occupies across all channels.</summary>
    public int BytesPerFrame => BytesPerSample * Channels;

    /// <summary>Interleaved 32-bit float audio, which is what the graph carries natively.</summary>
    /// <param name="rate">Sample rate in frames per second.</param>
    /// <param name="channels">Channel count.</param>
    /// <exception cref="ArgumentOutOfRangeException">The rate or channel count is not positive.</exception>
    public static PipeWireExportedFormat AudioF32(int rate = 48000, int channels = 2)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        return new PipeWireExportedFormat(rate, channels, SpaAudioFormat.F32Le, 4);
    }

    /// <summary>Interleaved 16-bit signed audio, which is what upstream's export-source produces.</summary>
    /// <param name="rate">Sample rate in frames per second.</param>
    /// <param name="channels">Channel count.</param>
    /// <exception cref="ArgumentOutOfRangeException">The rate or channel count is not positive.</exception>
    public static PipeWireExportedFormat AudioS16(int rate = 44100, int channels = 2)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        return new PipeWireExportedFormat(rate, channels, SpaAudioFormat.S16Le, 2);
    }

    /// <summary>What the node can do: this format first, and what the peer may settle on instead.</summary>
    /// <remarks>
    /// Choices, as upstream's export-source answers. A single fixed point fits only a peer that takes exactly that, and
    /// the graph reports "no more output formats" for a sink that wants stereo or another rate.
    /// </remarks>
    internal SpaObject ToOffer() =>
        ToParameter(
            SpaParamType.EnumFormat,
            SpaChoice.OneOf(
                new SpaId(SampleFormat),
                new SpaId(SpaAudioFormat.F32Le),
                new SpaId(SpaAudioFormat.S16Le)
            ),
            SpaChoice.Between(new SpaInt(Rate), new SpaInt(1), new SpaInt(MaxRate)),
            SpaChoice.Between(new SpaInt(Channels), new SpaInt(1), new SpaInt(MaxChannels))
        );

    /// <summary>What the node settled on.</summary>
    internal SpaObject ToSettled() =>
        ToParameter(
            SpaParamType.Format,
            new SpaId(SampleFormat),
            new SpaInt(Rate),
            new SpaInt(Channels)
        );

    /// <summary>
    /// Reads a settled <c>SPA_PARAM_Format</c> pod back into a format, or null if it is not one this
    /// node can carry.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The counterpart to offering choices. Once this node advertises a range, the value the peer
    /// picks is the one that governs <see cref="BytesPerFrame"/>, and reporting the offered format
    /// instead makes every cycle size its span from a frame width the graph is not using.
    /// </para>
    /// <para>
    /// Parsing is not accepting. Upstream's export-source parses the format and then refuses anything
    /// it does not produce - a sample format other than the ones it offered, or a zero rate or channel
    /// count - with <c>-EINVAL</c>. This does the same, and also refuses a pod that is not audio/raw
    /// at all, and a rate or channel count outside the ranges <c>EnumFormat</c> advertised.
    /// </para>
    /// <para>
    /// A settled format arrives with each value wrapped in a choice of kind None - the daemon's own
    /// negotiation log prints them that way. Upstream reads it through <c>spa_pod_parser</c>, which
    /// takes the single value out of such a choice; reading the choice as the value would refuse every
    /// real format the graph ever settles on.
    /// </para>
    /// </remarks>
    internal static PipeWireExportedFormat? From(SpaObject format)
    {
        if (
            Fixed(format, SpaFormat.MediaType) is not SpaId mediaType
            || mediaType.Value != SpaMediaType.Audio
        )
            return null;
        if (
            Fixed(format, SpaFormat.MediaSubtype) is not SpaId subtype
            || subtype.Value != SpaMediaSubtype.Raw
        )
            return null;

        if (Fixed(format, SpaFormat.AudioFormat) is not SpaId sampleFormat)
            return null;
        if (Fixed(format, SpaFormat.AudioRate) is not SpaInt rate)
            return null;
        if (Fixed(format, SpaFormat.AudioChannels) is not SpaInt channels)
            return null;

        // Only what ToOffer has. Anything else is a format this node never said it could make.
        var settled = sampleFormat.Value.As<SpaAudioFormat>();
        int bytesPerSample = settled switch
        {
            SpaAudioFormat.F32Le => 4,
            SpaAudioFormat.S16Le => 2,
            _ => 0,
        };

        if (bytesPerSample == 0)
            return null;
        if (rate.Value is < 1 or > MaxRate || channels.Value is < 1 or > MaxChannels)
            return null;

        return new PipeWireExportedFormat(rate.Value, channels.Value, settled, bytesPerSample);

        static SpaValue? Fixed(SpaObject o, SpaKey key) =>
            o.Find(key)?.Value switch
            {
                SpaChoice { Kind: SpaChoiceType.None } choice
                    when !choice.Alternatives.IsDefaultOrEmpty => choice.Alternatives[0],
                var v => v,
            };
    }

    /// <summary>The io area the port needs: that for buffers, where the graph and the node exchange buffer ids.</summary>
    /// <remarks>What upstream's export examples answer for <c>SPA_PARAM_IO</c> index 0.</remarks>
    internal static SpaObject BufferArea
    {
        get
        {
            unsafe
            {
                return new SpaObject(
                    SpaType.ObjectParamIo,
                    SpaParamType.Io,
                    [
                        new(SpaParamIo.Id, new SpaId(SpaIoType.Buffers)),
                        new(SpaParamIo.Size, new SpaInt(sizeof(spa_io_buffers))),
                    ]
                );
            }
        }
    }

    /// <summary>The buffers the peer should allocate: a stride is one frame, and a size a quantum of them.</summary>
    /// <remarks>The peer allocates what it is told, and a node that wrote more would run off the end.</remarks>
    internal SpaObject ToBuffers()
    {
        const int Quantum = 1024;
        return new SpaObject(
            SpaType.ObjectParamBuffers,
            SpaParamType.Buffers,
            [
                new(
                    SpaParamBuffers.Buffers,
                    SpaChoice.Between(new SpaInt(2), new SpaInt(1), new SpaInt(32))
                ),
                new(SpaParamBuffers.Blocks, new SpaInt(1)),
                new(
                    SpaParamBuffers.Size,
                    SpaChoice.Between(
                        new SpaInt(Quantum * BytesPerFrame),
                        new SpaInt(BytesPerFrame),
                        new SpaInt(int.MaxValue)
                    )
                ),
                new(SpaParamBuffers.Stride, new SpaInt(BytesPerFrame)),
            ]
        );
    }

    private static SpaObject ToParameter(
        SpaParamType parameter,
        SpaValue sampleFormat,
        SpaValue rate,
        SpaValue channels
    ) =>
        new(
            SpaType.ObjectFormat,
            parameter,
            [
                new(SpaFormat.MediaType, new SpaId(SpaMediaType.Audio)),
                new(SpaFormat.MediaSubtype, new SpaId(SpaMediaSubtype.Raw)),
                new(SpaFormat.AudioFormat, sampleFormat),
                new(SpaFormat.AudioRate, rate),
                new(SpaFormat.AudioChannels, channels),
            ]
        );
}
