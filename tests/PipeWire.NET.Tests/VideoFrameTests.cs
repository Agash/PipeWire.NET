using System.Runtime.Versioning;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class VideoFrameTests : PipeWireTestBase
{
    [TestMethod]
    public void Ctor_PreservesAllFields()
    {
        ReadOnlySpan<byte> pixels = stackalloc byte[16];
        var frame = new VideoFrame(
            new VideoFrameInfo
            {
                Width = 4,
                Height = 4,
                Format = PixelFormat.Bgra,
                SequenceNumber = 42,
            },
            new HostPlanes { Pixels = pixels, Stride = 64 }
        );
        Assert.AreEqual(64, frame.Stride);
        Assert.AreEqual(4, frame.Width);
        Assert.AreEqual(4, frame.Height);
        Assert.AreEqual(PixelFormat.Bgra, frame.Format);
        Assert.AreEqual(42UL, frame.SequenceNumber);
        Assert.HasCount(16, frame.Pixels);
    }
}
