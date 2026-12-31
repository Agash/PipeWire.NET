using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Interop;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// Format mapping and buffer arithmetic. A wrong answer here does not throw, it under-allocates a
/// buffer or negotiates the wrong pixel layout, so the damage shows up as corrupted video far from
/// the cause. These tests go after the silent-default and integer-arithmetic paths specifically.
/// </summary>
[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class SpaFormatTests : PipeWireTestBase
{
    // ---------------------------------------------------------------- buffer arithmetic

    /// <summary>Gets every format with a layout this library knows.</summary>
    /// <remarks>
    /// Unknown is deliberately not one of them. It is what a negotiation reports when the producer
    /// named a format this version does not model, so there is no layout to compute and every size
    /// function refuses it - which is the point of
    /// <see cref="TheArithmeticRefusesAFormatItDoesNotKnow"/>. Sweeping it through the loops below
    /// would be asserting that a guess is available.
    /// </remarks>
    private static IEnumerable<PixelFormat> KnownFormats =>
        Enum.GetValues<PixelFormat>().Where(static f => f != PixelFormat.Unknown);

    // ---------------------------------------------------------------- format round trips
    [TestMethod]
    public void EveryPixelFormat_SurvivesARoundTripThroughSpa()
    {
        // Unknown is the sentinel for "not one of ours" and has no spa counterpart, so it is the one
        // member that cannot round-trip. Every real format must.
        var broken = new List<string>();
        foreach (PixelFormat fmt in Enum.GetValues<PixelFormat>())
        {
            if (fmt == PixelFormat.Unknown)
            {
                continue;
            }

            PixelFormat back = SpaMappings.FromSpaVideoFormat(SpaMappings.ToSpaVideoFormat(fmt));
            if (back != fmt)
            {
                broken.Add($"{fmt} -> {back}");
            }
        }

        Assert.AreSequenceEqual(
            [],
            broken,
            "these formats do not survive the round trip and would silently be treated as another format"
        );
    }

    [TestMethod]
    public void EveryPixelFormat_MapsToADistinctSpaFormat()
    {
        // Two formats sharing a spa id means one of them is unreachable coming back.
        var seen = new Dictionary<SpaVideoFormat, PixelFormat>();
        foreach (PixelFormat fmt in Enum.GetValues<PixelFormat>())
        {
            if (fmt == PixelFormat.Unknown)
            {
                continue;
            }

            var spa = SpaMappings.ToSpaVideoFormat(fmt);
            Assert.IsFalse(
                seen.TryGetValue(spa, out PixelFormat other),
                $"{fmt} and {other} both map to spa format {spa}"
            );
            seen[spa] = fmt;
        }
    }

    [TestMethod]
    public void AnUnknownSpaVideoFormat_IsReportedAsUnknownRatherThanGuessed()
    {
        // Reinterpreting an unrecognised layout as a known one produces a plausible-looking but
        // wrong image, which is far harder to notice than an unsupported format, so the sentinel
        // is the answer, and it still does not throw.
        Assert.AreEqual(
            PixelFormat.Unknown,
            SpaMappings.FromSpaVideoFormat((SpaVideoFormat)0xDEADBEEF)
        );
    }

    [TestMethod]
    public void AnUnknownSpaAudioFormat_IsReportedAsUnknownRatherThanGuessed()
    {
        // An unrecognised format must not read as a real one, or a consumer reads four-byte
        // floats out of whatever was actually negotiated.
        Assert.AreEqual(
            AudioSampleFormat.Unknown,
            SpaMappings.FromSpaAudioFormat((SpaAudioFormat)0xDEADBEEF)
        );

        // Two the daemon really does negotiate.
        Assert.AreEqual(
            AudioSampleFormat.S24_32Le,
            SpaMappings.FromSpaAudioFormat(SpaAudioFormat.S24_32Le)
        );
        Assert.AreEqual(
            AudioSampleFormat.F64Le,
            SpaMappings.FromSpaAudioFormat(SpaAudioFormat.F64Le)
        );
    }

    [TestMethod]
    public void EveryAudioSampleFormat_SurvivesARoundTrip()
    {
        foreach (AudioSampleFormat fmt in Enum.GetValues<AudioSampleFormat>())
        {
            // Unknown is an answer, never a request: there is nothing to ask the daemon for, so
            // offering it is a caller mistake rather than a round trip.
            if (fmt is AudioSampleFormat.Unknown)
            {
                continue;
            }

            Assert.AreEqual(
                fmt,
                SpaMappings.FromSpaAudioFormat(SpaMappings.ToSpaAudioFormat(fmt)),
                $"{fmt} does not round-trip"
            );
        }

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            SpaMappings.ToSpaAudioFormat(AudioSampleFormat.Unknown)
        );
    }

    [TestMethod]
    public void TheArithmeticRefusesAFormatItDoesNotKnow()
    {
        // Guessing four bytes per pixel for an unmodelled format sizes every buffer and stride
        // derived from it wrongly, and the frame that comes back renders as a tinted, sheared image
        // rather than failing anywhere a caller can see.
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            ImageLayout.BytesPerPixel(PixelFormat.Unknown)
        );
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            ImageLayout.VideoStride(PixelFormat.Unknown, 640)
        );
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            ImageLayout.VideoImageSize(PixelFormat.Unknown, 640, 480)
        );
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            SpaMappings.ToSpaVideoFormat(PixelFormat.Unknown)
        );
    }

    [TestMethod]
    public void StrideAlwaysEqualsWidthTimesBytesPerPixel()
    {
        // Two functions computing the same thing independently; if they drift, a consumer walks
        // rows at the wrong pitch and every frame shears.
        foreach (PixelFormat fmt in KnownFormats)
        {
            foreach (int w in (int[])[1, 2, 3, 640, 1920, 4096])
            {
                Assert.AreEqual(
                    w * ImageLayout.BytesPerPixel(fmt),
                    ImageLayout.VideoStride(fmt, w),
                    $"{fmt} at width {w}: stride and bytes-per-pixel disagree"
                );
            }
        }
    }

    [TestMethod]
    [DataRow(PixelFormat.Bgra, 640, 480, 640 * 480 * 4)]
    [DataRow(PixelFormat.Rgba, 1920, 1080, 1920 * 1080 * 4)]
    [DataRow(PixelFormat.Yuyv, 640, 480, 640 * 480 * 2)]
    [DataRow(PixelFormat.Yuv420, 640, 480, 640 * 480 * 3 / 2)]
    [DataRow(PixelFormat.Nv12, 640, 480, 640 * 480 * 3 / 2)]
    public void ImageSize_MatchesTheFormatLayout(PixelFormat fmt, int w, int h, int expected) =>
        Assert.AreEqual(expected, ImageLayout.VideoImageSize(fmt, w, h));

    [TestMethod]
    public void ImageSize_IsNeverSmallerThanOneFullPlaneOfRows()
    {
        // The absolute floor for any layout: the primary plane must fit. An allocation below this
        // is an overflow waiting to happen in whoever writes the frame.
        foreach (PixelFormat fmt in KnownFormats)
        {
            foreach (
                (int w, int h) in ((int, int)[])
                    [(1, 1), (2, 2), (3, 3), (17, 13), (640, 480), (1920, 1080)]
            )
            {
                int size = ImageLayout.VideoImageSize(fmt, w, h);
                int primaryPlane = ImageLayout.VideoStride(fmt, w) * h;
                Assert.IsGreaterThanOrEqualTo(
                    primaryPlane,
                    size,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{fmt} {w}x{h}: size {size} is smaller than the primary plane {primaryPlane}"
                    )
                );
            }
        }
    }

    [TestMethod]
    [DataRow(1, 1)]
    [DataRow(3, 3)]
    [DataRow(5, 7)]
    [DataRow(641, 481)]
    public void PlanarImageSize_DoesNotTruncateBelowWhatI420Needs(int w, int h)
    {
        // I420 chroma planes are ceil(w/2) x ceil(h/2) each. width*height*3/2 in integer maths
        // truncates for odd dimensions, which under-allocates.
        int required = (w * h) + (2 * (w + 1) / 2 * ((h + 1) / 2));

        foreach (PixelFormat fmt in (PixelFormat[])[PixelFormat.Yuv420, PixelFormat.Nv12])
        {
            int size = ImageLayout.VideoImageSize(fmt, w, h);
            Assert.IsGreaterThanOrEqualTo(
                required,
                size,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{fmt} {w}x{h}: allocates {size} but the layout needs {required}"
                )
            );
        }
    }

    [TestMethod]
    public void ImageSize_RefusesAFrameItCannotAddressRatherThanWrapping()
    {
        // Realistic sizes must still compute.
        foreach (PixelFormat fmt in KnownFormats)
        {
            foreach ((int w, int h) in ((int, int)[])[(7680, 4320), (16384, 16384)])
            {
                Assert.IsGreaterThan(
                    0,
                    ImageLayout.VideoImageSize(fmt, w, h),
                    string.Create(CultureInfo.InvariantCulture, $"{fmt} {w}x{h} should compute")
                );
            }
        }

        // 32768 square at 32bpp is exactly 2^32 bytes, which must be refused rather than
        // truncating to a zero-sized buffer.
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            ImageLayout.VideoImageSize(PixelFormat.Rgba, 32768, 32768)
        );
    }

    [TestMethod]
    public void ImageSize_RejectsNegativeDimensions()
    {
        // Dimensions come off a negotiated param, so a nonsense value must not reach the arithmetic.
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            ImageLayout.VideoImageSize(PixelFormat.Bgra, -1, 480)
        );
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            ImageLayout.VideoImageSize(PixelFormat.Bgra, 640, -1)
        );
    }

    [TestMethod]
    public void Stride_ComputesForLargeWidthsAndRefusesImpossibleOnes()
    {
        foreach (PixelFormat fmt in KnownFormats)
        {
            foreach (int w in (int[])[16384, 65536, 268_435_456])
            {
                Assert.IsGreaterThan(
                    0,
                    ImageLayout.VideoStride(fmt, w),
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{fmt} at width {w}: stride computed as {ImageLayout.VideoStride(fmt, w)}"
                    )
                );
            }
        }

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            ImageLayout.VideoStride(PixelFormat.Bgra, int.MaxValue)
        );
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            ImageLayout.VideoStride(PixelFormat.Bgra, -1)
        );
    }

    // ---------------------------------------------------------------- buffer types
    [TestMethod]
    public void BufferTypeMapping_CoversTheThreeRealTypesAndRejectsTheRest()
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
            BufferRequirements.ToBufferType(SpaDataType.Invalid)
        );
        Assert.AreEqual(
            PipeWireBufferType.Unknown,
            BufferRequirements.ToBufferType((SpaDataType)uint.MaxValue)
        );
    }

    [TestMethod]
    public void TheCaptureDataTypeMask_AdvertisesExactlyTheTypesWeCanDecode()
    {
        int mask = BufferRequirements.VideoCaptureDataTypeMask;

        // Advertising a type we cannot handle makes the producer hand us buffers we then drop.
        foreach (
            SpaDataType t in (SpaDataType[])
                [SpaDataType.MemPtr, SpaDataType.MemFd, SpaDataType.DmaBuf]
        )
        {
            Assert.AreNotEqual(0, mask & (1 << (int)t), $"data type {t} must be advertised");
            Assert.AreNotEqual(
                PipeWireBufferType.Unknown,
                BufferRequirements.ToBufferType(t),
                $"data type {t} is advertised but does not map to a known buffer type"
            );
        }
    }

    // ---------------------------------------------------------------- colour metadata
    [TestMethod]
    public void UnknownColourMetadata_MapsToUnknownRatherThanAPlausibleDefault()
    {
        // Guessing BT.709 for an unknown matrix would silently mis-convert colour.
        Assert.AreEqual(
            VideoColorRange.Unknown,
            SpaMappings.MapColorRange((SpaVideoColorRange)0xDEADBEEF)
        );
        Assert.AreEqual(
            VideoColorMatrix.Unknown,
            SpaMappings.MapColorMatrix((SpaVideoColorMatrix)0xDEADBEEF)
        );
        Assert.AreEqual(
            VideoTransferFunction.Unknown,
            SpaMappings.MapTransfer((SpaVideoTransferFunction)0xDEADBEEF)
        );
        Assert.AreEqual(
            VideoColorPrimaries.Unknown,
            SpaMappings.MapPrimaries((SpaVideoColorPrimaries)0xDEADBEEF)
        );
    }

    [TestMethod]
    public void KnownColourMetadata_MapsToTheMatchingMember()
    {
        Assert.AreEqual(VideoColorRange.Full, SpaMappings.MapColorRange(SpaVideoColorRange.Full));
        Assert.AreEqual(
            VideoColorRange.Limited,
            SpaMappings.MapColorRange(SpaVideoColorRange.Limited)
        );

        // Every member is mapped or explicitly unknown: a quiet default here mistranslates
        // colour, so the map is total by test rather than by inspection.
        foreach (
            (SpaVideoColorMatrix spa, VideoColorMatrix expected) in new[]
            {
                (SpaVideoColorMatrix.Unknown, VideoColorMatrix.Unknown),
                (SpaVideoColorMatrix.Rgb, VideoColorMatrix.Rgb),
                (SpaVideoColorMatrix.Fcc, VideoColorMatrix.Unknown),
                (SpaVideoColorMatrix.Bt709, VideoColorMatrix.Bt709),
                (SpaVideoColorMatrix.Bt601, VideoColorMatrix.Bt601),
                (SpaVideoColorMatrix.Smpte240M, VideoColorMatrix.Unknown),
                (SpaVideoColorMatrix.Bt2020, VideoColorMatrix.Bt2020),
            }
        )
        {
            Assert.AreEqual(expected, SpaMappings.MapColorMatrix(spa), $"matrix {spa}");
        }

        foreach (
            (SpaVideoTransferFunction spa, VideoTransferFunction expected) in new[]
            {
                (SpaVideoTransferFunction.Unknown, VideoTransferFunction.Unknown),
                (SpaVideoTransferFunction.Gamma22, VideoTransferFunction.Gamma22),
                (SpaVideoTransferFunction.Bt709, VideoTransferFunction.Bt709),
                (SpaVideoTransferFunction.Srgb, VideoTransferFunction.Srgb),
                (SpaVideoTransferFunction.Bt2020_12, VideoTransferFunction.Bt2020_12),
                (SpaVideoTransferFunction.Gamma10, VideoTransferFunction.Linear),
                (SpaVideoTransferFunction.Bt601, VideoTransferFunction.Bt601),
                (SpaVideoTransferFunction.Smpte2084, VideoTransferFunction.Pq),
                (SpaVideoTransferFunction.AribStdB67, VideoTransferFunction.Hlg),
                (SpaVideoTransferFunction.Gamma28, VideoTransferFunction.Unknown),
            }
        )
        {
            Assert.AreEqual(expected, SpaMappings.MapTransfer(spa), $"transfer {spa}");
        }

        foreach (
            (SpaVideoColorPrimaries spa, VideoColorPrimaries expected) in new[]
            {
                (SpaVideoColorPrimaries.Unknown, VideoColorPrimaries.Unknown),
                (SpaVideoColorPrimaries.Bt709, VideoColorPrimaries.Bt709),
                (SpaVideoColorPrimaries.Bt2020, VideoColorPrimaries.Bt2020),
                (SpaVideoColorPrimaries.Smpte170M, VideoColorPrimaries.Bt601),
                (SpaVideoColorPrimaries.Bt470Bg, VideoColorPrimaries.Bt601),
                (SpaVideoColorPrimaries.Film, VideoColorPrimaries.Unknown),
            }
        )
        {
            Assert.AreEqual(expected, SpaMappings.MapPrimaries(spa), $"primaries {spa}");
        }
    }

    // ---------------------------------------------------------------- param writing
    [TestMethod]
    public void AVideoFormat_IsReadAsItWasOffered()
    {
        VideoFormatInfo read = VideoFormatPod.Read(
            Wire.Cross(VideoFormatPod.Offer(OfferOf(1280, 720, 60), [PixelFormat.Bgra])),
            default
        );

        Assert.AreEqual(
            (PixelFormat.Bgra, 1280, 720, new VideoFrameRate(60)),
            (read.Format, read.Width, read.Height, read.FrameRate)
        );
        Assert.AreEqual(DrmFormatModifier.Invalid, read.Modifier, "frames in memory have none");
    }

    [TestMethod]
    public void AnAudioFormat_IsReadAsItWasOffered()
    {
        var offered = new AudioFormatInfo(AudioSampleFormat.F32Le, 44100, 6);

        Assert.AreEqual(
            offered,
            AudioFormatPod.Read(Wire.Cross(AudioFormatPod.Offer(offered)), default)
        );
    }

    [TestMethod]
    public void PlanarFormats_SizeTheWholeFrameNotJustTheLumaPlane()
    {
        // NV12 and I420 carry half again the luma plane in chroma, so stride * height drops a third
        // of every frame.
        foreach (PixelFormat fmt in (PixelFormat[])[PixelFormat.Nv12, PixelFormat.Yuv420])
        {
            Assert.AreEqual(320 * 240 * 3 / 2, ImageLayout.VideoImageSize(fmt, 320, 240));
            Assert.IsGreaterThan(
                ImageLayout.VideoStride(fmt, 320) * 240,
                ImageLayout.VideoImageSize(fmt, 320, 240)
            );
        }
    }

    [TestMethod]
    public void TheDefaultVideoOffer_NamesEveryFormatThisLibrarySupports()
    {
        // A supported format missing from the default offer works only when the caller names it
        // explicitly, which looks like the producer not offering it.
        SpaObject format = Wire.Cross(
            VideoFormatPod.Offer(OfferOf(1920, 1080, 30) with { IsFixedSize = false }, [])
        );
        SpaChoice choice = Assert.IsInstanceOfType<SpaChoice>(format[SpaFormat.VideoFormat]);

        var offered = choice
            .Alternatives.OfType<SpaId>()
            .Select(id => SpaMappings.FromSpaVideoFormat(id.Value.As<SpaVideoFormat>()))
            .ToHashSet();

        var supported = Enum.GetValues<PixelFormat>().Where(f => f != PixelFormat.Unknown).ToList();

        var missing = supported.Where(f => !offered.Contains(f)).ToList();
        Assert.AreSequenceEqual(
            [],
            missing,
            $"these supported formats are not offered by default: {string.Join(", ", missing)}"
        );
    }

    // ---------------------------------------------------------------- explicit sync and hostile formats
    [TestMethod]
    public void EachMetadataRequest_NamesItsKindAndASize()
    {
        foreach (
            (SpaMetaType kind, SpaObject request) in new[]
            {
                (SpaMetaType.Header, SpaBufferParameters.Header),
                (SpaMetaType.Cursor, BufferMetadata.Cursor),
                (SpaMetaType.VideoCrop, BufferMetadata.Crop),
                (SpaMetaType.VideoDamage, BufferMetadata.Damage(8)),
                (SpaMetaType.VideoTransform, BufferMetadata.Transform),
                (SpaMetaType.SyncTimeline, BufferMetadata.SyncTimeline),
            }
        )
        {
            SpaObject read = Wire.Cross(request);
            Assert.AreEqual(SpaType.ObjectParamMeta, read.ObjectType);
            Assert.AreEqual(SpaParamType.Meta, read.ObjectId);
            Assert.AreEqual(kind, read.Id<SpaMetaType>(SpaParamMeta.Type));
            Assert.IsGreaterThan(0, read.Int(SpaParamMeta.Size) ?? 0, $"{kind}");
        }
    }

    [TestMethod]
    public void FindMeta_ReadsThePointsOffTheBuffer()
    {
        spa_meta_sync_timeline native = new()
        {
            flags = 1,
            acquire_point = 10,
            release_point = 20,
        };
        unsafe
        {
            spa_meta meta = new()
            {
                type = (uint)SpaMetaType.SyncTimeline,
                size = (uint)sizeof(spa_meta_sync_timeline),
                data = &native,
            };
            spa_buffer buf = new() { n_metas = 1, metas = &meta };

            var found = (spa_meta_sync_timeline*)
                BufferMetadata.FindMeta(
                    &buf,
                    SpaMetaType.SyncTimeline,
                    (uint)sizeof(spa_meta_sync_timeline)
                );
            Assert.IsTrue(found is not null);
            Assert.AreEqual((uint)SpaMetaSyncTimelineFlags.UnscheduledRelease, found->flags);
            Assert.AreEqual(10ul, found->acquire_point);
            Assert.AreEqual(20ul, found->release_point);
        }
    }

    [TestMethod]
    public void FindMeta_RefusesAnUndersizedTimeline()
    {
        // The right type with fewer bytes than the struct is a truncated meta, not a short one.
        ulong point = 10;
        unsafe
        {
            spa_meta meta = new()
            {
                type = (uint)SpaMetaType.SyncTimeline,
                size = 4,
                data = &point,
            };
            spa_buffer buf = new() { n_metas = 1, metas = &meta };

            Assert.IsTrue(
                BufferMetadata.FindMeta(
                    &buf,
                    SpaMetaType.SyncTimeline,
                    (uint)sizeof(spa_meta_sync_timeline)
                )
                    is null
            );
        }
    }

    [TestMethod]
    public void AVideoFormatPropertyOfTheWrongType_IsSkippedRatherThanAdopted()
    {
        // A producer may send a property whose type does not match its key. Reading it would
        // adopt nonsense geometry; the previous negotiation is kept instead.
        VideoFormatInfo parsed = VideoFormatPod.Read(
            Wire.Cross(
                new SpaObject(
                    SpaType.ObjectFormat,
                    SpaParamType.Format,
                    [
                        new(SpaFormat.VideoSize, new SpaInt(123)),
                        new(SpaFormat.VideoFormat, new SpaId(SpaVideoFormat.Bgra)),
                    ]
                )
            ),
            new VideoFormatInfo(PixelFormat.Rgba, 640, 480, default)
        );

        Assert.AreEqual(640, parsed.Width);
        Assert.AreEqual(480, parsed.Height);
        Assert.AreEqual(PixelFormat.Bgra, parsed.Format);
    }

    [TestMethod]
    [DataRow(
        VideoColorRange.Limited,
        VideoColorMatrix.Bt709,
        VideoTransferFunction.Bt709,
        VideoColorPrimaries.Bt709,
        VideoChromaSite.CositedHorizontally
    )]
    [DataRow(
        VideoColorRange.Full,
        VideoColorMatrix.Bt601,
        VideoTransferFunction.Bt601,
        VideoColorPrimaries.Bt601,
        VideoChromaSite.Centered
    )]
    [DataRow(
        VideoColorRange.Limited,
        VideoColorMatrix.Bt2020,
        VideoTransferFunction.Pq,
        VideoColorPrimaries.Bt2020,
        VideoChromaSite.Cosited
    )]
    [DataRow(
        VideoColorRange.Limited,
        VideoColorMatrix.Bt2020,
        VideoTransferFunction.Hlg,
        VideoColorPrimaries.Bt2020,
        VideoChromaSite.Cosited
    )]
    public void TheColourAProducerDeclares_ParsesBackAsDeclared(
        VideoColorRange range,
        VideoColorMatrix matrix,
        VideoTransferFunction transfer,
        VideoColorPrimaries primaries,
        VideoChromaSite chromaSite
    )
    {
        VideoColorInfo color = new(range, matrix, transfer, primaries, chromaSite);
        VideoFormatInfo parsed = VideoFormatPod.Read(
            Wire.Cross(
                VideoFormatPod.Offer(
                    OfferOf(1280, 720, 30) with
                    {
                        Color = color,
                    },
                    [PixelFormat.Nv12]
                )
            ),
            new VideoFormatInfo(PixelFormat.Bgra, 1, 1, default)
        );

        Assert.AreEqual(color, parsed.Color);
    }

    [TestMethod]
    public void AnUnknownColour_IsLeftOutOfTheFormat()
    {
        SpaObject format = Wire.Cross(
            VideoFormatPod.Offer(OfferOf(64, 64, 30), [PixelFormat.Nv12])
        );
        Assert.IsNull(format[SpaFormat.VideoColorMatrix]);
        Assert.IsNull(format[SpaFormat.VideoChromaSite]);
    }

    [TestMethod]
    public void AnAudioFormatPropertyOfTheWrongType_IsSkippedRatherThanAdopted()
    {
        AudioFormatInfo parsed = AudioFormatPod.Read(
            Wire.Cross(
                new SpaObject(
                    SpaType.ObjectFormat,
                    SpaParamType.Format,
                    [
                        new(SpaFormat.AudioFormat, new SpaInt(123)),
                        new(SpaFormat.AudioRate, new SpaInt(48000)),
                    ]
                )
            ),
            new AudioFormatInfo(AudioSampleFormat.F32Le, 44100, 1)
        );

        Assert.AreEqual(AudioSampleFormat.F32Le, parsed.Format);
        Assert.AreEqual(48000, parsed.SampleRate);
    }

    // ---------------------------------------------------------------- explicit-sync fd lookup
    [TestMethod]
    public void TryFindSyncDataFds_ReadsAcquireAndRelease()
    {
        // Located by type, not position: the MemPtr plane in the middle must not shift the
        // acquire/release pairing. Mirrors the producer layout: planes first, sync blocks last.
        spa_data acquire = new() { type = (uint)SpaDataType.SyncObj, fd = 11 };
        spa_data ignored = new() { type = (uint)SpaDataType.MemPtr, fd = 33 };
        spa_data release = new() { type = (uint)SpaDataType.SyncObj, fd = 22 };
        unsafe
        {
            spa_data* three = stackalloc spa_data[3] { acquire, ignored, release };
            unsafe
            {
                spa_buffer buf = new() { n_datas = 3, datas = three };

                Assert.IsTrue(
                    BufferRequirements.TryFindSyncDataFds(
                        &buf,
                        out int acquireFd,
                        out int releaseFd
                    )
                );
                Assert.AreEqual(11, acquireFd);
                Assert.AreEqual(22, releaseFd);
            }
        }
    }

    [TestMethod]
    public void TryFindSyncDataFds_ReturnsFalseWhenFewerThanTwoSyncObjs()
    {
        // One timeline is not a pair: the outs are reset so a caller cannot mistake a stale
        // acquire for a usable handshake.
        spa_data acquire = new() { type = (uint)SpaDataType.SyncObj, fd = 11 };
        spa_data plane = new() { type = (uint)SpaDataType.MemPtr, fd = 33 };
        unsafe
        {
            spa_data* two = stackalloc spa_data[2] { acquire, plane };
            unsafe
            {
                spa_buffer buf = new() { n_datas = 2, datas = two };

                Assert.IsFalse(
                    BufferRequirements.TryFindSyncDataFds(
                        &buf,
                        out int acquireFd,
                        out int releaseFd
                    )
                );
                Assert.AreEqual(-1, acquireFd);
                Assert.AreEqual(-1, releaseFd);
            }
        }
    }

    [TestMethod]
    public void TryFindSyncDataFds_ReturnsFalseOnNullBufferOrDatas()
    {
        // A buffer with nowhere to look is not explicit-sync, not a crash.
        unsafe
        {
            Assert.IsFalse(BufferRequirements.TryFindSyncDataFds(buf: null, out _, out _));

            spa_buffer buf = new() { n_datas = 2, datas = null };
            Assert.IsFalse(BufferRequirements.TryFindSyncDataFds(&buf, out _, out _));
        }
    }

    [TestMethod]
    public void TryFindSyncDataFds_RejectsAnUnusableFd()
    {
        // A negative fd is a closed timeline, not acquire fd -1 with a second block following.
        spa_data closed = new() { type = (uint)SpaDataType.SyncObj, fd = -1 };
        spa_data release = new() { type = (uint)SpaDataType.SyncObj, fd = 22 };
        unsafe
        {
            spa_data* two = stackalloc spa_data[2] { closed, release };
            unsafe
            {
                spa_buffer buf = new() { n_datas = 2, datas = two };

                Assert.IsFalse(BufferRequirements.TryFindSyncDataFds(&buf, out _, out _));
            }
        }
    }

    private static VideoOffer OfferOf(int width, int height, int framesPerSecond) =>
        new()
        {
            Width = width,
            Height = height,
            FrameRate = framesPerSecond,
            IsFixedSize = true,
        };
}
