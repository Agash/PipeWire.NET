using System.Buffers;
using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>A frame that stays readable until it is disposed, after its handler has returned and on any thread.</summary>
/// <remarks>
/// Made by <see cref="VideoFrame.Hold"/>, <see cref="VideoFrame.Copy"/> or
/// <see cref="PipeWireVideoCapture.TryGetLatestFrame"/>. A held frame stays readable when the stream stops or negotiates
/// another format.
/// </remarks>
[SupportedOSPlatform("linux")]
public sealed class OwnedVideoFrame : IDisposable
{
    private readonly VideoFrameInfo _info;
    private readonly PixelSlice _first;
    private readonly PixelSlice _second;
    private readonly PixelSlice _third;
    private readonly VideoPlane[] _planes;
    private readonly VideoRegion[] _damage;
    private readonly VideoCursorInfo? _cursor;
    private readonly byte[] _cursorPixels = [];

    // One of the two has the pixels.
    private readonly BufferHold? _hold;
    private readonly byte[] _copy = [];
    private int _disposed;

    /// <summary>Initializes a new instance of the <see cref="OwnedVideoFrame"/> class. Keeps the buffer of a frame.</summary>
    /// <param name="frame">The frame.</param>
    /// <param name="hold">The buffer, with a holder counted for this frame.</param>
    internal OwnedVideoFrame(in VideoFrame frame, BufferHold hold)
    {
        _hold = hold;
        BufferMemory memory = hold.Memory;
        _first = memory.Locate(frame.Host.Pixels, frame.Host.Stride);
        _second = memory.Locate(frame.Host.Second, frame.Host.SecondStride);
        _third = memory.Locate(frame.Host.Third, frame.Host.ThirdStride);
        _planes = [.. frame.Planes];
        foreach (ref VideoPlane plane in _planes.AsSpan())
        {
            plane = plane with { Fd = memory.DescriptorFor(plane.Fd) };
        }

        _info = frame.Info with
        {
            SyncTimeline = frame.SyncTimeline is { AcquireFd: { } acquire } timeline
                ? timeline with
                {
                    AcquireFd = memory.DescriptorFor(acquire),
                }
                : frame.SyncTimeline,
        };
        (_damage, _cursor, _cursorPixels) = CopyExtras(frame);
    }

    /// <summary>Initializes a new instance of the <see cref="OwnedVideoFrame"/> class. Copies the pixels of a frame, its planes one after another.</summary>
    /// <param name="frame">The frame, which the processor can read.</param>
    internal OwnedVideoFrame(in VideoFrame frame)
    {
        int size = 0;
        _first = Reserve(frame, 0, ref size);
        _second = Reserve(frame, 1, ref size);
        _third = Reserve(frame, 2, ref size);
        _copy = ArrayPool<byte>.Shared.Rent(size);
        CopyRows(frame, 0, _first);
        CopyRows(frame, 1, _second);
        CopyRows(frame, 2, _third);
        _planes = [];
        _info = frame.Info with
        {
            BufferType = PipeWireBufferType.HostMemory,
            Modifier = DrmFormatModifier.Invalid,
            SyncTimeline = null,
        };
        (_damage, _cursor, _cursorPixels) = CopyExtras(frame);
    }

    // As it is already: everything it reads belongs to the hold.
    private OwnedVideoFrame(OwnedVideoFrame other, BufferHold hold)
    {
        _hold = hold;
        _info = other._info;
        _first = other._first;
        _second = other._second;
        _third = other._third;
        _planes = other._planes;
        _damage = other._damage;
        _cursor = other._cursor;
        _cursorPixels = other._cursorPixels;
    }

    /// <summary>Gets the frame, valid until this is disposed.</summary>
    /// <exception cref="ObjectDisposedException">This has been disposed.</exception>
    public VideoFrame Frame
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var pixels = new HostPlanes
            {
                Pixels = Bytes(_first),
                Stride = _first.Stride,
                Second = Bytes(_second),
                SecondStride = _second.Stride,
                Third = Bytes(_third),
                ThirdStride = _third.Stride,
            };
            return new VideoFrame(_info, pixels)
            {
                Owner = this,
                Planes = _planes,
                Damage = _damage,
                Cursor = _cursor is { } cursor ? new VideoCursor(cursor, _cursorPixels) : default,
            };
        }
    }

    /// <summary>Lets go of the frame: its producer can use the buffer again.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _hold?.Release();
        if (_copy.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_copy);
        }
    }

    /// <summary>The same frame for another holder.</summary>
    internal OwnedVideoFrame Share()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_hold is null)
        {
            return new OwnedVideoFrame(Frame);
        }

        // It can be disposed on another thread at this very moment.
        ObjectDisposedException.ThrowIf(!_hold.TryAdd(), this);
        return new OwnedVideoFrame(this, _hold);
    }

    private static (VideoRegion[] Damage, VideoCursorInfo? Cursor, byte[] Pixels) CopyExtras(
        in VideoFrame frame
    ) =>
        frame.TryGetCursor(out VideoCursor cursor)
            ? ([.. frame.Damage], cursor.Info, [.. cursor.Pixels])
            : ([.. frame.Damage], null, []);

    // A plane of the copy, with the stride that belongs to the first plane's. A producer's own can be longer.
    private static PixelSlice Reserve(in VideoFrame frame, int plane, ref int size)
    {
        if (plane >= frame.PixelPlaneCount)
        {
            return default;
        }

        if (frame.PixelPlaneCount == 1)
        {
            size = frame.Pixels.Length;
            return new PixelSlice(0, 0, size, frame.Stride);
        }

        (int stride, int rows) = ImageLayout.HostPlaneLayout(
            frame.Format,
            plane,
            frame.Stride,
            frame.Height
        );
        var reserved = new PixelSlice(0, size, stride * rows, stride);
        size += reserved.Length;
        return reserved;
    }

    private ReadOnlySpan<byte> Bytes(PixelSlice plane)
    {
        if (plane.Length == 0)
        {
            return default;
        }

        return _hold is null ? _copy.AsSpan(plane.Offset, plane.Length) : _hold.Memory.Bytes(plane);
    }

    private void CopyRows(in VideoFrame frame, int plane, PixelSlice to)
    {
        if (to.Length == 0)
        {
            return;
        }

        ReadOnlySpan<byte> source = frame.GetPixels(plane);
        Span<byte> destination = _copy.AsSpan(to.Offset, to.Length);
        int stride = frame.GetStride(plane);
        if (stride == to.Stride)
        {
            source[..Math.Min(source.Length, destination.Length)].CopyTo(destination);
            return;
        }

        int row = Math.Min(stride, to.Stride);
        while (source.Length >= row && destination.Length >= row && row > 0)
        {
            source[..row].CopyTo(destination);
            source = source[Math.Min(stride, source.Length)..];
            destination = destination[to.Stride..];
        }
    }
}
