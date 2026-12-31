namespace PipeWire.NET.Media;

/// <summary>An audio format as the parameter a stream offers and is answered with.</summary>
internal static class AudioFormatPod
{
    /// <summary>The parameter that offers one format.</summary>
    /// <param name="format">The format.</param>
    internal static SpaObject Offer(in AudioFormatInfo format) =>
        new(
            SpaType.ObjectFormat,
            SpaParamType.EnumFormat,
            [
                new(SpaFormat.MediaType, new SpaId(SpaMediaType.Audio)),
                new(SpaFormat.MediaSubtype, new SpaId(SpaMediaSubtype.Raw)),
                new(SpaFormat.AudioFormat, new SpaId(SpaMappings.ToSpaAudioFormat(format.Format))),
                new(SpaFormat.AudioRate, new SpaInt(format.SampleRate)),
                new(SpaFormat.AudioChannels, new SpaInt(format.Channels)),
            ]
        );

    /// <summary>Reads the format that was agreed on.</summary>
    /// <param name="parameter">The parameter.</param>
    /// <param name="current">The format before, whose values stay where the parameter has none.</param>
    internal static AudioFormatInfo Read(SpaObject parameter, in AudioFormatInfo current) =>
        new(
            parameter.Id<SpaAudioFormat>(SpaFormat.AudioFormat) is { } format
                ? SpaMappings.FromSpaAudioFormat(format)
                : current.Format,
            parameter.Int(SpaFormat.AudioRate) ?? current.SampleRate,
            parameter.Int(SpaFormat.AudioChannels) ?? current.Channels
        );
}
