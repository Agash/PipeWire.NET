using System.Runtime.Versioning;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class MetadataMappingTests : PipeWireTestBase
{
    [TestMethod]
    public void ColorMappers_MapSpaValuesCorrectly()
    {
        // SPA numbering is non-contiguous with our public enums; mapping is explicit.
        Assert.AreEqual(
            VideoColorRange.Limited,
            SpaMappings.MapColorRange(SpaVideoColorRange.Limited)
        );
        Assert.AreEqual(
            VideoColorMatrix.Bt709,
            SpaMappings.MapColorMatrix(SpaVideoColorMatrix.Bt709)
        );
        Assert.AreEqual(
            VideoColorMatrix.Bt2020,
            SpaMappings.MapColorMatrix(SpaVideoColorMatrix.Bt2020)
        );
        Assert.AreEqual(
            VideoTransferFunction.Srgb,
            SpaMappings.MapTransfer(SpaVideoTransferFunction.Srgb)
        );
        Assert.AreEqual(
            VideoColorPrimaries.Bt2020,
            SpaMappings.MapPrimaries(SpaVideoColorPrimaries.Bt2020)
        );
        Assert.AreEqual(
            VideoColorMatrix.Unknown,
            SpaMappings.MapColorMatrix((SpaVideoColorMatrix)9999)
        );
    }

    [TestMethod]
    public void ToBufferType_MapsDataTypes()
    {
        Assert.AreEqual(
            PipeWireBufferType.HostMemory,
            BufferRequirements.ToBufferType(SpaDataType.MemPtr)
        );
        Assert.AreEqual(
            PipeWireBufferType.SharedMemory,
            BufferRequirements.ToBufferType(SpaDataType.MemFd)
        );
        Assert.AreEqual(
            PipeWireBufferType.DmaBuf,
            BufferRequirements.ToBufferType(SpaDataType.DmaBuf)
        );
        Assert.AreEqual(
            PipeWireBufferType.Unknown,
            BufferRequirements.ToBufferType((SpaDataType)9999)
        );
    }

    [TestMethod]
    public void AFormat_IsReadWithItsColour()
    {
        SpaObject parameter = Wire.Cross(
            new SpaObject(
                SpaType.ObjectFormat,
                SpaParamType.Format,
                [
                    new(SpaFormat.MediaType, new SpaId(SpaMediaType.Video)),
                    new(SpaFormat.MediaSubtype, new SpaId(SpaMediaSubtype.Raw)),
                    new(SpaFormat.VideoFormat, new SpaId(SpaVideoFormat.Bgra)),
                    new(SpaFormat.VideoSize, new SpaRectangle(1920, 1080)),
                    new(SpaFormat.VideoColorRange, new SpaId(SpaVideoColorRange.Limited)),
                    new(SpaFormat.VideoColorMatrix, new SpaId(SpaVideoColorMatrix.Bt709)),
                    new(SpaFormat.VideoTransferFunction, new SpaId(SpaVideoTransferFunction.Srgb)),
                    new(SpaFormat.VideoColorPrimaries, new SpaId(SpaVideoColorPrimaries.Bt709)),
                ]
            )
        );

        VideoFormatInfo info = VideoFormatPod.Read(
            parameter,
            new VideoFormatInfo(PixelFormat.Bgra, 0, 0, VideoColorInfo.Unknown)
        );

        Assert.AreEqual(PixelFormat.Bgra, info.Format);
        Assert.AreEqual(1920, info.Width);
        Assert.AreEqual(1080, info.Height);
        Assert.AreEqual(VideoColorRange.Limited, info.Color.Range);
        Assert.AreEqual(VideoColorMatrix.Bt709, info.Color.Matrix);
        Assert.AreEqual(VideoTransferFunction.Srgb, info.Color.Transfer);
        Assert.AreEqual(VideoColorPrimaries.Bt709, info.Color.Primaries);
    }

    [TestMethod]
    public void VideoBuffersParam_AdvertisesDmaBuf()
    {
        // The capture must offer SPA_DATA_DmaBuf (plus host memory) so a GPU producer can hand
        // us zero-copy buffers. Verify the pod we send actually carries that flag - headless.
        SpaObject buffers = Wire.Cross(
            BufferRequirements.Video(
                size: 1920 * 1080 * 4,
                stride: 1920 * 4,
                dataTypes: BufferRequirements.VideoCaptureDataTypeMask
            )
        );

        int? dataTypeMask = buffers.Int(SpaParamBuffers.DataType);
        Assert.IsNotNull(dataTypeMask, "buffers param must contain a dataType property");
        const int DmaBufBit = 1 << (int)SpaDataType.DmaBuf;
        const int MemPtrBit = 1 << (int)SpaDataType.MemPtr;
        Assert.AreEqual(DmaBufBit, dataTypeMask.Value & DmaBufBit, "must advertise DMA-BUF");
        Assert.AreEqual(
            MemPtrBit,
            dataTypeMask.Value & MemPtrBit,
            "must also advertise host memory fallback"
        );
    }

    [TestMethod]
    public void VideoFrame_CarriesMetadata()
    {
        ReadOnlySpan<byte> px = stackalloc byte[16];
        var frame = new VideoFrame(
            new VideoFrameInfo
            {
                Width = 4,
                Height = 4,
                Format = PixelFormat.Bgra,
                BufferType = PipeWireBufferType.DmaBuf,
                Timing = new FrameTiming { PresentationTime = Ns.Time(123_400) },
                Color = new VideoColorInfo(
                    VideoColorRange.Full,
                    VideoColorMatrix.Rgb,
                    VideoTransferFunction.Srgb,
                    VideoColorPrimaries.Bt709
                ),
            },
            new HostPlanes { Pixels = px, Stride = 64 }
        );
        Assert.AreEqual(PipeWireBufferType.DmaBuf, frame.BufferType);
        Assert.AreEqual(123_400, frame.Timing.PresentationTime.InNs());
        Assert.AreEqual(VideoColorMatrix.Rgb, frame.Color.Matrix);
    }
}
