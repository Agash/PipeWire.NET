namespace PipeWire.NET.Media;

/// <summary>How an audio capture stream connects and what it asks for.</summary>
public sealed record AudioCaptureOptions
{
    /// <summary>Gets the defaults: 48 kHz stereo 32-bit float, linked by the session manager.</summary>
    public static AudioCaptureOptions Default { get; } = new();

    /// <summary>Gets or initializes the sample rate asked for, in hertz.</summary>
    public int SampleRate { get; init; } = 48000;

    /// <summary>Gets or initializes the channel count asked for.</summary>
    public int Channels { get; init; } = 2;

    /// <summary>Gets or initializes the sample format asked for.</summary>
    public AudioSampleFormat Format { get; init; } = AudioSampleFormat.F32Le;

    /// <summary>Gets or initializes a value indicating whether the stream ends when its source disappears, instead of going on with another one.</summary>
    public bool EndsWithTarget { get; init; }

    /// <summary>
    /// Gets or initializes a value indicating whether the stream drives the graph's cycles instead of following them, when the daemon picks it for that. Media then
    /// comes when it is asked for (<see cref="PipeWireStream.TriggerCycle"/>, <see cref="PipeWireStream.DriveInterval"/>).
    /// </summary>
    public bool Driver { get; init; }

    /// <summary>Gets or initializes a value indicating whether the session manager links the stream; false leaves the links to the caller.</summary>
    public bool AutoConnect { get; init; } = true;

    internal PipeWireStreamFlags Flags =>
        (AutoConnect ? PipeWireStreamFlags.Autoconnect : PipeWireStreamFlags.None)
        | (EndsWithTarget ? PipeWireStreamFlags.DontReconnect : PipeWireStreamFlags.None)
        | (Driver ? PipeWireStreamFlags.Driver : PipeWireStreamFlags.None);
}
