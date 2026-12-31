#pragma warning disable MSTEST0051 // A ref struct cannot be captured, so it is made where it is used.
using System.Runtime.Versioning;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>Copies of frames that no stream delivered. What holding does needs a stream: <see cref="HeldFrameTests"/>.</summary>
[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class OwnedVideoFrameTests
{
    private static readonly FrameTiming _timing = new()
    {
        PresentationTime = Ns.Time(100),
        QueuedTime = Ns.Time(200),
        GraphTime = Ns.Time(300),
        StreamPosition = Ns.Time(400),
        Delay = Ns.Time(500),
    };

    [TestMethod]
    public void Copy_OfAPackedFrame_KeepsItsPixelsAndWhatIsSaidAboutThem()
    {
        byte[] pixels = [1, 2, 3, 4, 5, 6, 7, 8];
        var frame = new VideoFrame(
            Info(PixelFormat.Bgra, 1, 2),
            new HostPlanes { Pixels = pixels, Stride = 4 }
        )
        {
            Damage = new VideoRegion[] { new(0, 1, 1, 1) },
        };

        using OwnedVideoFrame owned = frame.Copy();
        pixels[0] = 99;

        VideoFrame copy = owned.Frame;
        Assert.AreSequenceEqual(
            new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 },
            copy.Pixels.ToArray(),
            "the copy still reads the producer's memory"
        );
        Assert.AreEqual(4, copy.Stride);
        Assert.AreEqual(1, copy.Width);
        Assert.AreEqual(2, copy.Height);
        Assert.AreEqual(PixelFormat.Bgra, copy.Format);
        Assert.AreEqual(DrmFormat.FromPixelFormat(PixelFormat.Bgra), copy.DrmFourcc);
        Assert.AreEqual(9ul, copy.SequenceNumber);
        Assert.AreEqual(_timing, copy.Timing);
        Assert.AreEqual(new VideoRegion(1, 2, 3, 4), copy.Crop);
        Assert.AreEqual(VideoTransform.Rotate90, copy.Transform);
        Assert.HasCount(1, copy.Damage);
        Assert.AreEqual(PipeWireBufferType.HostMemory, copy.BufferType);
        Assert.IsTrue(copy.Planes.IsEmpty, "a copy has no memory to import");
    }

    [TestMethod]
    public void Copy_OfAPlanarFrameWithLongRows_KeepsEachPlaneWithoutTheirPadding()
    {
        // 4x2 NV12: two rows of luma and one of chroma, whose rows have two bytes more than the luma's.
        var frame = new VideoFrame(
            Info(PixelFormat.Nv12, 4, 2),
            new HostPlanes
            {
                Pixels = (byte[])[1, 2, 3, 4, 5, 6, 7, 8],
                Stride = 4,
                Second = (byte[])[9, 10, 11, 12, 0, 0],
                SecondStride = 6,
            }
        );

        using OwnedVideoFrame owned = frame.Copy();

        VideoFrame copy = owned.Frame;
        Assert.AreEqual(2, copy.PixelPlaneCount);
        Assert.AreSequenceEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, copy.GetPixels(0).ToArray());
        Assert.AreSequenceEqual(new byte[] { 9, 10, 11, 12 }, copy.GetPixels(1).ToArray());
        Assert.AreEqual(4, copy.GetStride(1));
    }

    [TestMethod]
    public void Copy_OfAFrameWithAPointer_KeepsItsPicture()
    {
        byte[] picture = [1, 2, 3, 4];
        var frame = new VideoFrame(
            Info(PixelFormat.Bgra, 1, 1),
            new HostPlanes { Pixels = (byte[])[0, 0, 0, 0], Stride = 4 }
        )
        {
            Cursor = new VideoCursor(
                new VideoCursorInfo(5, 10, 20, 1, 2, PixelFormat.Rgba, 1, 1, 4),
                picture
            ),
        };

        using OwnedVideoFrame owned = frame.Copy();
        picture[0] = 99;

        Assert.IsTrue(owned.Frame.TryGetCursor(out VideoCursor cursor));
        Assert.AreEqual(5u, cursor.Id);
        Assert.AreEqual(10, cursor.X);
        Assert.AreEqual(20, cursor.Y);
        Assert.AreEqual(1, cursor.Pixels[0]);
    }

    [TestMethod]
    public void TryGetCursor_WithoutAPointer_ReturnsFalse()
    {
        var frame = new VideoFrame(Info(PixelFormat.Bgra, 1, 1), default);

        Assert.IsFalse(frame.TryGetCursor(out _));
    }

    [TestMethod]
    public void Copy_OfAFrameOnlyAGpuReads_Refuses()
    {
        Assert.ThrowsExactly<InvalidOperationException>(() =>
        {
            var frame = new VideoFrame(Info(PixelFormat.Bgra, 1, 1), default);
            _ = frame.Copy();
        });
    }

    [TestMethod]
    public void Hold_OfAFrameNoStreamDelivered_Refuses()
    {
        Assert.ThrowsExactly<InvalidOperationException>(() =>
        {
            var frame = new VideoFrame(
                Info(PixelFormat.Bgra, 1, 1),
                new HostPlanes { Pixels = (byte[])[1, 2, 3, 4], Stride = 4 }
            );
            _ = frame.Hold();
        });
    }

    [TestMethod]
    public void Hold_OfAKeptFrame_OutlivesTheFirst()
    {
        OwnedVideoFrame first = new VideoFrame(
            Info(PixelFormat.Bgra, 1, 1),
            new HostPlanes { Pixels = (byte[])[1, 2, 3, 4], Stride = 4 }
        ).Copy();
        using OwnedVideoFrame second = first.Frame.Hold();

        first.Dispose();

        Assert.AreEqual(1, second.Frame.Pixels[0]);
    }

    [TestMethod]
    public void Frame_AfterDispose_IsRefusedAndASecondDisposeIsNot()
    {
        OwnedVideoFrame owned = new VideoFrame(
            Info(PixelFormat.Bgra, 1, 1),
            new HostPlanes { Pixels = (byte[])[1, 2, 3, 4], Stride = 4 }
        ).Copy();

        owned.Dispose();
        owned.Dispose();

        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = owned.Frame.Width);
    }

    [TestMethod]
    public void GetPixels_PastTheLastPlane_Refuses()
    {
        using OwnedVideoFrame owned = new VideoFrame(
            Info(PixelFormat.Bgra, 1, 1),
            new HostPlanes { Pixels = (byte[])[1, 2, 3, 4], Stride = 4 }
        ).Copy();

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _ = owned.Frame.GetPixels(1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => _ = owned.Frame.GetStride(-1));
    }

    private static VideoFrameInfo Info(PixelFormat format, int width, int height) =>
        new()
        {
            Width = width,
            Height = height,
            Format = format,
            SequenceNumber = 9,
            BufferType = PipeWireBufferType.SharedMemory,
            Modifier = DrmFormatModifier.Invalid,
            Timing = _timing,
            Crop = new VideoRegion(1, 2, 3, 4),
            Transform = VideoTransform.Rotate90,
        };
}
