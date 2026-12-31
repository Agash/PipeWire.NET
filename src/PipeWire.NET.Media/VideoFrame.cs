using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>A frame of video, lent by <see cref="PipeWireVideoCapture.FrameReady"/> or by an <see cref="OwnedVideoFrame"/>.</summary>
/// <remarks>
/// Its memory belongs to whoever lent it: the producer writes the next frame into it once the handler has returned.
/// <see cref="Hold"/> keeps it longer without copying, <see cref="Copy"/> copies it.
/// </remarks>
[SupportedOSPlatform("linux")]
public readonly ref struct VideoFrame
{
    internal VideoFrame(scoped in VideoFrameInfo info, HostPlanes pixels)
    {
        Info = info;
        Host = pixels;
    }

    /// <summary>Gets the width in pixels.</summary>
    public int Width => Info.Width;

    /// <summary>Gets the height in pixels.</summary>
    public int Height => Info.Height;

    /// <summary>Gets the pixel format.</summary>
    public PixelFormat Format => Info.Format;

    /// <summary>Gets the number of the frame in its stream. A gap shows frames that were missed.</summary>
    public ulong SequenceNumber => Info.SequenceNumber;

    /// <summary>Gets what kind of memory the frame is in.</summary>
    public PipeWireBufferType BufferType => Info.BufferType;

    /// <summary>Gets when the frame belongs.</summary>
    public FrameTiming Timing => Info.Timing;

    /// <summary>Gets what its colours mean.</summary>
    public VideoColorInfo Color => Info.Color;

    /// <summary>Gets the part of the picture to show, null for all of it.</summary>
    public VideoRegion? Crop => Info.Crop;

    /// <summary>Gets how the picture has to be turned to be upright.</summary>
    public VideoTransform Transform => Info.Transform;

    /// <summary>
    /// Gets the parts that changed since the last frame. Empty when the producer did not say, so that everything can have changed.
    /// </summary>
    public ReadOnlySpan<VideoRegion> Damage { get; internal init; }

    /// <summary>
    /// Gets how many planes the processor can read: all those of the format, or 0 for a DMA-BUF that is not mapped, which only a
    /// GPU reads.
    /// </summary>
    public int PixelPlaneCount => Host.Count;

    /// <summary>Gets the bytes of the first plane, which is the only one of a packed format. Empty when there are none to read.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Naming",
        "CA1721",
        Justification = "A packed format has one plane, and most formats are packed."
    )]
    public ReadOnlySpan<byte> Pixels => Host.Count == 0 ? default : Host.Plane(0);

    /// <summary>Gets the bytes per row of the first plane.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Naming",
        "CA1721",
        Justification = "A packed format has one plane, and most formats are packed."
    )]
    public int Stride => Host.Stride;

    /// <summary>Gets the DRM code of <see cref="Format"/>, or <see cref="DrmFormat.Invalid"/> when it has none.</summary>
    public uint DrmFourcc => DrmFormat.FromPixelFormat(Format);

    /// <summary>
    /// Gets how a DMA-BUF is laid out, or <see cref="DrmFormatModifier.Invalid"/> when nothing was negotiated and the driver knows.
    /// </summary>
    public ulong Modifier => Info.Modifier;

    /// <summary>
    /// Gets the planes in shared memory, for a GPU or another process: one for each plane of the format and any the modifier adds.
    /// Empty when the frame has no file descriptors.
    /// </summary>
    public ReadOnlySpan<VideoPlane> Planes { get; internal init; }

    /// <summary>
    /// Gets when the frame is written and when it has been read, under explicit sync
    /// (<see cref="VideoCaptureOptions.RequestExplicitSync"/>); null otherwise.
    /// </summary>
    public VideoSyncTimeline? SyncTimeline => Info.SyncTimeline;

    internal VideoFrameInfo Info { get; }

    internal HostPlanes Host { get; }

    /// <summary>Gets or initializes the stream whose handler has the frame, null for a kept one.</summary>
    internal StreamBuffers? Buffers { get; init; }

    /// <summary>Gets or initializes who keeps the frame, null for one in its handler.</summary>
    internal OwnedVideoFrame? Owner { get; init; }

    /// <summary>Gets or initializes the pointer; the default one, whose id is 0, for none.</summary>
    internal VideoCursor Cursor { get; init; }

    /// <summary>The bytes of a plane.</summary>
    /// <param name="plane">The plane, below <see cref="PixelPlaneCount"/>.</param>
    /// <returns>The bytes, from the first row on.</returns>
    /// <exception cref="ArgumentOutOfRangeException">There is no such plane.</exception>
    public ReadOnlySpan<byte> GetPixels(int plane) => Host.Plane(plane);

    /// <summary>The bytes per row of a plane.</summary>
    /// <param name="plane">The plane, below <see cref="PixelPlaneCount"/>.</param>
    /// <returns>The bytes per row.</returns>
    /// <exception cref="ArgumentOutOfRangeException">There is no such plane.</exception>
    public int GetStride(int plane) => Host.StrideOf(plane);

    /// <summary>Reads the pointer, which a screencast sends beside the picture instead of painting it in.</summary>
    /// <param name="cursor">The pointer.</param>
    /// <returns>Whether the frame came with one.</returns>
    public bool TryGetCursor(out VideoCursor cursor)
    {
        cursor = Cursor;
        return cursor.Id != 0;
    }

    /// <summary>Keeps the frame without copying it.</summary>
    /// <remarks>
    /// The producer cannot use the memory until the frame is disposed. It has few buffers, usually eight or less, so keep only
    /// the frames that are being read. Memory without a file descriptor cannot be kept and is copied.
    /// </remarks>
    /// <returns>The frame; dispose it, on any thread, when it has been read.</returns>
    /// <exception cref="InvalidOperationException">The handler has returned.</exception>
    /// <exception cref="IOException">The process has no file descriptors left.</exception>
    public OwnedVideoFrame Hold()
    {
        if (Owner is { } owner)
        {
            return owner.Share();
        }

        BufferHold? hold = (
            Buffers ?? throw new InvalidOperationException("The frame did not come from a stream.")
        ).HoldCurrent();
        return hold is null ? Copy() : new OwnedVideoFrame(this, hold);
    }

    /// <summary>Copies the pixels, for a consumer that keeps many frames or keeps them for long.</summary>
    /// <returns>The copy; dispose it when it has been read.</returns>
    /// <exception cref="InvalidOperationException">The processor cannot read the frame (<see cref="PixelPlaneCount"/> is 0).</exception>
    public OwnedVideoFrame Copy() =>
        PixelPlaneCount > 0
            ? new OwnedVideoFrame(this)
            : throw new InvalidOperationException(
                "Only a GPU can read the frame. Hold it, or duplicate the file descriptors of its planes."
            );

    /// <summary>
    /// Gives the frame back unread, for a consumer that is behind. It does not count as consumed then, which rate controllers
    /// rely on.
    /// </summary>
    /// <exception cref="InvalidOperationException">The handler has returned.</exception>
    public void Skip() => Buffers?.SkipCurrent();
}
