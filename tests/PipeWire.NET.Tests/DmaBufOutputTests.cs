using System.Runtime.Versioning;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class DmaBufOutputTests : PipeWireTestBase
{
    [TestMethod]
    public void PlaneCount_MatchesFormatLayout()
    {
        Assert.AreEqual(1, ImageLayout.VideoPlaneCount(PixelFormat.Bgra));
        Assert.AreEqual(1, ImageLayout.VideoPlaneCount(PixelFormat.Yuyv));
        Assert.AreEqual(
            2,
            ImageLayout.VideoPlaneCount(PixelFormat.Nv12),
            "NV12 = Y + interleaved UV"
        );
        Assert.AreEqual(3, ImageLayout.VideoPlaneCount(PixelFormat.Yuv420), "I420 = Y + U + V");
    }

    [TestMethod]
    public void Nv12_RoundtripsThroughSpaFormat()
    {
        var spa = SpaMappings.ToSpaVideoFormat(PixelFormat.Nv12);
        Assert.AreEqual(SpaVideoFormat.Nv12, spa);
        Assert.AreEqual(PixelFormat.Nv12, SpaMappings.FromSpaVideoFormat(spa));
    }

    [TestMethod]
    public void TheBuffersOfNv12InDmaBufs_HaveTwoBlocks()
    {
        // A dmabuf producer for NV12 must request one block per plane (2) so each plane gets its own
        // spa_data (fd/offset/stride), and advertise the DMA-BUF data type only.
        int blocks = ImageLayout.VideoPlaneCount(PixelFormat.Nv12);
        SpaObject buffers = Wire.Cross(
            BufferRequirements.Video(
                size: ImageLayout.VideoImageSize(PixelFormat.Nv12, 1920, 1080),
                stride: ImageLayout.VideoStride(PixelFormat.Nv12, 1920),
                dataTypes: 1 << (int)SpaDataType.DmaBuf,
                blocks: blocks
            )
        );

        Assert.AreEqual(SpaType.ObjectParamBuffers, buffers.ObjectType);
        Assert.AreEqual(2, buffers.Int(SpaParamBuffers.Blocks), "a block for each plane");
        Assert.AreEqual(
            1 << (int)SpaDataType.DmaBuf,
            buffers.Int(SpaParamBuffers.DataType),
            "DMA-BUFs only"
        );
    }
}
