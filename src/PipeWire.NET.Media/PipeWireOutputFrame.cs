using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>
/// The next frame of an output that pushes them (<see cref="PipeWireVideoOutput.TryBeginFrame"/>). Write it, publish it, and
/// dispose it.
/// </summary>
[SupportedOSPlatform("linux")]
public readonly ref struct PipeWireOutputFrame : IDisposable
{
    private readonly PushedFrames? _frames;
    private readonly OpenFrame? _frame;

    internal PipeWireOutputFrame(PushedFrames frames, OpenFrame frame)
    {
        _frames = frames;
        _frame = frame;
        OutputPicture picture = frame.Picture;
        Format = picture.Format.Format;
        Width = picture.Format.Width;
        Height = picture.Format.Height;
        BufferIndex = picture.Shared?.Index;
        Acquire = picture is { IsSynced: true, Shared.Acquire: { } timeline }
            ? new PipeWireSyncPoint(timeline.Descriptor, picture.Points.Acquire)
            : null;
        Pixels = picture.Shared is null ? picture.Memory(picture.PagedLength) : default;
        Stride = picture.Stride;
    }

    /// <summary>Gets the pixel format the frame has to have. The consumer can choose another one of those offered at any time.</summary>
    public PixelFormat Format { get; }

    /// <summary>Gets the width in pixels.</summary>
    public int Width { get; }

    /// <summary>Gets the height in pixels.</summary>
    public int Height { get; }

    /// <summary>
    /// Gets the application's DMA-BUF to render into, by the index <see cref="IDmaBufAllocator.Allocate"/> was given; null when
    /// the frame goes into <see cref="Pixels"/>.
    /// </summary>
    public int? BufferIndex { get; }

    /// <summary>
    /// Gets the memory to write into, empty when the frame goes into a DMA-BUF. The planes of a planar format follow one another.
    /// It starts and ends on page boundaries, so a GPU can import it; what comes after the picture is not published.
    /// </summary>
    public Span<byte> Pixels { get; }

    /// <summary>Gets the bytes per row of the first plane in <see cref="Pixels"/>.</summary>
    public int Stride { get; }

    /// <summary>
    /// Gets the point the consumer waits for before it reads the frame, under explicit sync. A GPU can signal it, so that no
    /// thread waits for the rendering: publish with <c>signalAcquire: false</c> then.
    /// </summary>
    public PipeWireSyncPoint? Acquire { get; }

    /// <summary>Gives the frame to the consumer.</summary>
    /// <param name="signalAcquire">
    /// Whether the frame is finished. False when the application's GPU signals <see cref="Acquire"/> once it is.
    /// </param>
    /// <exception cref="InvalidOperationException">This is not a frame from an output.</exception>
    public void Publish(bool signalAcquire = true)
    {
        if (_frames is null || _frame is null)
        {
            throw new InvalidOperationException(
                "There is no frame. TryBeginFrame did not return one."
            );
        }

        _frames.End(_frame, publish: true, signalAcquire);
    }

    /// <summary>Gives the buffer back unused, unless the frame was published.</summary>
    public void Dispose()
    {
        if (_frames is not null && _frame is not null)
        {
            _frames.End(_frame, publish: false, isWritten: false);
        }
    }
}
