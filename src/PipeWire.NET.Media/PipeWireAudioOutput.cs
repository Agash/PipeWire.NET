#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>
/// Gives audio to the graph, to be played or to be captured like a microphone. The graph asks for samples each cycle through
/// <see cref="FillSamples"/>.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class PipeWireAudioOutput : PipeWireOutputStream
{
    // SAFETY: the buffer is the stream's for the length of the cycle, and no more is written than the block has
    // room for.
    private readonly AudioFormatInfo _offered;
    private readonly Published<AudioFormatInfo> _negotiated;

    /// <summary>Initializes a new instance of the <see cref="PipeWireAudioOutput"/> class. An output that offers one format.</summary>
    /// <param name="context">A started context.</param>
    /// <param name="name">The name consumers see.</param>
    /// <param name="sampleRate">The sample rate in hertz.</param>
    /// <param name="channels">The number of channels.</param>
    /// <param name="format">The format of a sample.</param>
    public PipeWireAudioOutput(
        PipeWireContext context,
        string name,
        int sampleRate = 48000,
        int channels = 2,
        AudioSampleFormat format = AudioSampleFormat.F32Le
    )
        : base(context, name)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        _offered = new AudioFormatInfo(format, sampleRate, channels);
        _negotiated = new Published<AudioFormatInfo>(_offered);
    }

    /// <summary>
    /// Gets or sets what writes the samples of each cycle, on the loop thread. While it is null the stream publishes empty buffers.
    /// </summary>
    public FillAudioCallback? FillSamples { get; set; }

    /// <summary>
    /// Gets how long a sample written now takes to be heard: what is queued and buffered, and the latency to the hardware. Null
    /// when it cannot be read.
    /// </summary>
    public TimeSpan? PlaybackLatency
    {
        get
        {
            int rate = _negotiated.Value.SampleRate;
            if (Time is not { } time || rate <= 0)
            {
                return null;
            }

            ulong frames = time.Queue.Queued + time.Queue.Buffered;
            return time.Delay
                + TimeSpan.FromTicks((long)(frames * TimeSpan.TicksPerSecond / (ulong)rate));
        }
    }

    /// <summary>Connects the output.</summary>
    /// <param name="target">What to play to; what the session manager picks by default.</param>
    /// <param name="options">How to connect, <see cref="StreamOutputOptions.Default"/> when null.</param>
    /// <param name="cancellationToken">Gives up before the request is sent.</param>
    /// <exception cref="InvalidOperationException">The stream is connected already.</exception>
    /// <exception cref="PipeWireException">The request was refused.</exception>
    public void Connect(
        PipeWireTarget target = default,
        StreamOutputOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        options ??= StreamOutputOptions.Default;
        PipeWireStreamFlags flags = PipeWireStreamFlags.MapBuffers | options.Flags;
        Connect(
            SpaDirection.Output,
            StreamMediaType.Audio,
            target,
            flags,
            [AudioFormatPod.Offer(_offered)],
            cancellationToken
        );
    }

    internal override void OnFormat(SpaObject? param) =>
        _negotiated.Value = param is null ? default : AudioFormatPod.Read(param, _negotiated.Value);

    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal override unsafe void OnBuffer(spa_data* data, pw_buffer* buffer, in StreamClock clock)
    {
        unsafe
        {
            AudioFormatInfo format = _negotiated.Value;
            int frameBytes = format.Format.BytesPerSample() * format.Channels;

            // Without a format there is nothing to fill in; the size of the buffer is the daemon's word and unsigned.
            if (
                data->data is null
                || data->chunk is null
                || data->maxsize > int.MaxValue
                || format.SampleRate <= 0
                || frameBytes <= 0
            )
            {
                return;
            }

            // How many frames the resampler wants this cycle, 0 when it does not say. Filling more would only queue up, as
            // latency nobody asked for (audio-src.c clamps the same way).
            int length = (int)data->maxsize;
            if (buffer->requested != 0)
            {
                length = (int)
                    UInt128.Min((UInt128)length, (UInt128)buffer->requested * (uint)frameBytes);
            }

            // Before the callback: the buffer is queued even when that throws, and would otherwise publish as many bytes
            // of old samples as the last cycle had.
            data->chunk->offset = 0;
            data->chunk->stride = frameBytes;
            data->chunk->size = 0;
            buffer->size = 0;

            int written = FillSamples?.Invoke(
                new AudioBuffer(
                    new Span<byte>(data->data, length),
                    format.SampleRate,
                    format.Channels,
                    format.Format
                )
            ) ?? 0;

            // Whole frames only: a consumer takes the rest of a cut one for the start of the next, and every channel after
            // it is shifted.
            int frames = Math.Clamp(written, 0, length) / frameBytes;
            data->chunk->size = (uint)(frames * frameBytes);

            // In frames. PipeWire adds this up to pw_time.queued, which rate controllers steer by.
            buffer->size = (ulong)frames;
            if (frames > 0)
            {
                StampPresentationTime(buffer);
            }
        }
    }
}
