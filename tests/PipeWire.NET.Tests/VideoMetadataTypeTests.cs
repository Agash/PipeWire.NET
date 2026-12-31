using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>
/// The frame-metadata value types. They carry no logic, but they are the shape a consumer reads a
/// screencast through, so a field wired to the wrong source is a defect that only shows up as a
/// cursor in the wrong place.
/// </summary>
[TestClass]
public sealed class VideoMetadataTypeTests
{
    [TestMethod]
    public void ACursorCarriesItsPositionAndHotspotSeparately()
    {
        ReadOnlySpan<byte> pixels = [1, 2, 3, 4];
        VideoCursor cursor = new(
            new VideoCursorInfo(7, 100, 200, 3, 4, PixelFormat.Bgra, 32, 32, 128),
            pixels
        );

        // Position and hotspot are different things: the hotspot is the offset within the bitmap
        // that actually points, so swapping them draws the cursor up and to the left of the mouse.
        Assert.AreEqual(7u, cursor.Id);
        Assert.AreEqual(100, cursor.X);
        Assert.AreEqual(200, cursor.Y);
        Assert.AreEqual(3, cursor.HotspotX);
        Assert.AreEqual(4, cursor.HotspotY);
        Assert.AreEqual(PixelFormat.Bgra, cursor.Format);
        Assert.AreEqual(32, cursor.Width);
        Assert.AreEqual(32, cursor.Height);
        Assert.AreEqual(128, cursor.Stride);
        Assert.HasCount(4, cursor.Pixels);
    }

    /// <summary>
    /// The common case: the pointer moved but its image did not, so no bitmap is sent and the
    /// consumer is expected to keep the last one. An empty span here must not read as "no cursor".
    /// </summary>
    [TestMethod]
    public void ACursorThatMovedWithoutChangingImageHasNoPixels()
    {
        VideoCursor cursor = new(new VideoCursorInfo(1, 5, 6, 0, 0), default);

        Assert.IsTrue(cursor.Pixels.IsEmpty);
        Assert.AreEqual(0, cursor.Width);
        Assert.AreEqual(5, cursor.X);
    }

    [TestMethod]
    public void ARegionComparesByValue()
    {
        VideoRegion a = new(1, 2, 3, 4);
        VideoRegion b = new(1, 2, 3, 4);
        VideoRegion different = new(1, 2, 3, 5);

        Assert.AreEqual(a, b);
        Assert.AreNotEqual(a, different);
        Assert.AreEqual(1, a.X);
        Assert.AreEqual(2, a.Y);
        Assert.AreEqual(3, a.Width);
        Assert.AreEqual(4, a.Height);
    }
}
