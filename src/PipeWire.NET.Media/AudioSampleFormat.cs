namespace PipeWire.NET.Media;

/// <summary>PCM sample formats supported by <see cref="PipeWireAudioCapture"/> / <see cref="PipeWireAudioOutput"/>.</summary>
public enum AudioSampleFormat
{
    /// <summary>None this library knows.</summary>
    /// <remarks>Told instead of guessing: samples read in the wrong format play, and sound like a broken device.</remarks>
    Unknown = 0,

    /// <summary>32-bit IEEE float, interleaved.</summary>
    F32Le = 1,

    /// <summary>16-bit signed integer, little-endian, interleaved.</summary>
    S16Le = 2,

    /// <summary>24-bit signed integer (3-byte packed), little-endian, interleaved.</summary>
    S24Le = 3,

    /// <summary>32-bit signed integer, little-endian, interleaved.</summary>
    S32Le = 4,

    /// <summary>8-bit unsigned integer, interleaved.</summary>
    U8 = 5,

    /// <summary>24-bit signed integer in a 32-bit container, little-endian, interleaved.</summary>
    /// <remarks>
    /// Distinct from <see cref="S24Le"/>, which packs the same 24 bits into three bytes. Devices
    /// commonly report this one, and reading it as three-byte packed shifts every sample after the
    /// first.
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Naming",
        "CA1707",
        Justification = "Without it the two numbers would read as one."
    )]
    S24_32Le = 6,

    /// <summary>64-bit IEEE float, interleaved.</summary>
    F64Le = 7,
}
