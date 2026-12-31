#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Media;

/// <summary>Takes audio from the graph: a microphone, an application, or what an output plays.</summary>
/// <remarks>
/// When its source disappears, the daemon links the stream to another one and the frames go on from there. Set
/// <see cref="AudioCaptureOptions.EndsWithTarget"/> to end the stream instead.
/// </remarks>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1003",
    Justification = "The event hands over one value, and EventHandler<T> takes any type: a class around it would only be unwrapped again."
)]
public sealed partial class PipeWireAudioCapture : PipeWireStream
{
    // SAFETY: the buffer is the stream's for the length of the cycle, and the content is checked against the
    // block's size before it becomes a span.
    private readonly ILogger _logger;
    private readonly Published<AudioFormatInfo> _negotiated = new(default);
    private ulong _sequence;

    /// <summary>Initializes a new instance of the <see cref="PipeWireAudioCapture"/> class. A capture, not connected yet.</summary>
    /// <param name="context">A started context.</param>
    /// <param name="name">The name of its node.</param>
    public PipeWireAudioCapture(PipeWireContext context, string name = "PipeWire.NET.AudioCapture")
        : base(context, name) => _logger = Logger;

    /// <summary>Raised on the loop thread with each chunk of samples, which is valid until the handler returns.</summary>
    public event EventHandler<AudioFrame>? FrameReady;

    /// <summary>Connects to a source.</summary>
    /// <param name="target">The source; what the session manager picks by default.</param>
    /// <param name="options">How to connect, <see cref="AudioCaptureOptions.Default"/> when null.</param>
    /// <param name="cancellationToken">Gives up before the request is sent.</param>
    /// <exception cref="ArgumentOutOfRangeException">The rate or the number of channels is not positive.</exception>
    /// <exception cref="InvalidOperationException">The stream is connected already.</exception>
    /// <exception cref="PipeWireException">The request was refused.</exception>
    public void Connect(
        PipeWireTarget target = default,
        AudioCaptureOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        RequireUnconnected();
        options ??= AudioCaptureOptions.Default;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.SampleRate, nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.Channels, nameof(options));
        _negotiated.Value = new AudioFormatInfo(
            options.Format,
            options.SampleRate,
            options.Channels
        );

        Connect(
            SpaDirection.Input,
            StreamMediaType.Audio,
            target,
            PipeWireStreamFlags.MapBuffers | options.Flags,
            [AudioFormatPod.Offer(_negotiated.Value)],
            cancellationToken
        );
    }

    internal override void OnFormat(SpaObject? param)
    {
        if (param is null)
        {
            _negotiated.Value = default;
            return;
        }

        AudioFormatInfo format = AudioFormatPod.Read(param, _negotiated.Value);
        _negotiated.Value = format;
        LogNegotiatedFormat(format.Format, format.SampleRate, format.Channels);
    }

    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal override unsafe void OnBuffer(spa_data* data, pw_buffer* buffer, in StreamClock clock)
    {
        unsafe
        {
            AudioFormatInfo format = _negotiated.Value;
            if (
                data->data is null
                || data->chunk is null
                || format.SampleRate <= 0
                || format.Channels <= 0
            )
            {
                return;
            }

            // Read once and checked: the chunk is memory the producer can write to at any time.
            uint offset = data->chunk->offset,
                size = data->chunk->size;
            if (size is 0 or > int.MaxValue || (ulong)offset + size > data->maxsize)
            {
                return;
            }

            FrameReady?.Invoke(
                this,
                new AudioFrame(new ReadOnlySpan<byte>((byte*)data->data + offset, (int)size))
                {
                    SampleRate = format.SampleRate,
                    Channels = format.Channels,
                    Format = format.Format,
                    SequenceNumber = ++_sequence,
                    Timing = BufferMetadata.TimingOf(buffer, clock),
                    Buffers = CoreOrNull?.Buffers,
                }
            );
        }
    }

    [LoggerMessage(
        EventId = 2300,
        Level = LogLevel.Debug,
        Message = "negotiated audio format {Format} {SampleRate}Hz {Channels}ch"
    )]
    private partial void LogNegotiatedFormat(
        AudioSampleFormat format,
        int sampleRate,
        int channels
    );
}
