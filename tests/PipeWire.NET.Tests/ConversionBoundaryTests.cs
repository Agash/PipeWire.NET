using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// The conversion and boundary layer: media-class parsing, sample-format arithmetic and property-bag
/// building. All pure, so all of it is
/// testable without a daemon, and all of it sits between a caller's input and a native call.
/// </summary>
[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class ConversionBoundaryTests : PipeWireTestBase
{
    // ---------------------------------------------------------------- media class
    [TestMethod]
    [DataRow("Audio/Source", PipeWireMediaKind.Audio, PipeWireMediaFlow.Source)]
    [DataRow("Audio/Source/Virtual", PipeWireMediaKind.Audio, PipeWireMediaFlow.Source)]
    [DataRow("Audio/Sink", PipeWireMediaKind.Audio, PipeWireMediaFlow.Sink)]
    [DataRow("Audio/Duplex", PipeWireMediaKind.Audio, PipeWireMediaFlow.Duplex)]
    [DataRow("Video/Source", PipeWireMediaKind.Video, PipeWireMediaFlow.Source)]
    [DataRow("Video/Source/Virtual", PipeWireMediaKind.Video, PipeWireMediaFlow.Source)]
    [DataRow("Video/Sink", PipeWireMediaKind.Video, PipeWireMediaFlow.Sink)]
    [DataRow("Midi/Bridge", PipeWireMediaKind.Midi, PipeWireMediaFlow.Duplex)]
    public void MediaClass_ParsesKindAndFlowStructurally(
        string raw,
        PipeWireMediaKind kind,
        PipeWireMediaFlow flow
    )
    {
        Assert.AreEqual(kind, PipeWireMediaClass.ParseKind(raw));
        Assert.AreEqual(flow, PipeWireMediaClass.ParseFlow(raw));
    }

    [TestMethod]
    [DataRow("Stream/Output/Audio", PipeWireMediaKind.Audio, PipeWireMediaFlow.Source)]
    [DataRow("Stream/Output/Video", PipeWireMediaKind.Video, PipeWireMediaFlow.Source)]
    [DataRow("Stream/Input/Audio", PipeWireMediaKind.Audio, PipeWireMediaFlow.Sink)]
    [DataRow("Stream/Input/Video", PipeWireMediaKind.Video, PipeWireMediaFlow.Sink)]
    public void StreamClasses_NameTheirMediumLastAndInvertDirection(
        string raw,
        PipeWireMediaKind kind,
        PipeWireMediaFlow flow
    )
    {
        // "Output" is the application's direction; from the graph it is a source to read from.
        Assert.AreEqual(kind, PipeWireMediaClass.ParseKind(raw));
        Assert.AreEqual(flow, PipeWireMediaClass.ParseFlow(raw));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("/")]
    [DataRow("///")]
    [DataRow("audio/source")] // media.class is case-sensitive
    [DataRow("Telephony/Gateway")]
    public void UnrecognisedOrMalformedClasses_ReportUnknownRatherThanGuessing(string? raw)
    {
        Assert.AreEqual(PipeWireMediaKind.Unknown, PipeWireMediaClass.ParseKind(raw));
        Assert.AreEqual(PipeWireMediaFlow.Unknown, PipeWireMediaClass.ParseFlow(raw));
    }

    [TestMethod]
    public void EachSegmentIsReadIndependently()
    {
        // A medium we cannot read does not make the direction unreadable, and the reverse holds
        // too. Reporting what each segment actually says beats discarding the whole string.
        Assert.AreEqual(PipeWireMediaKind.Unknown, PipeWireMediaClass.ParseKind(" Audio/Source"));
        Assert.AreEqual(PipeWireMediaFlow.Source, PipeWireMediaClass.ParseFlow(" Audio/Source"));

        Assert.AreEqual(PipeWireMediaKind.Audio, PipeWireMediaClass.ParseKind("Audio/Wat"));
        Assert.AreEqual(PipeWireMediaFlow.Unknown, PipeWireMediaClass.ParseFlow("Audio/Wat"));
    }

    [TestMethod]
    public void StructuralParsing_HandlesClassesNothingEnumerates()
    {
        // The point of parsing rather than matching a list: a value we have never seen still yields
        // whatever it actually states.
        Assert.AreEqual(PipeWireMediaKind.Video, PipeWireMediaClass.ParseKind("Video/Duplex"));
        Assert.AreEqual(PipeWireMediaFlow.Duplex, PipeWireMediaClass.ParseFlow("Video/Duplex"));
        Assert.AreEqual(
            PipeWireMediaKind.Audio,
            PipeWireMediaClass.ParseKind("Audio/Source/Virtual/Something")
        );
    }

    [TestMethod]
    public void AMediumWithNoDirection_ReportsTheMediumAndAnUnknownFlow()
    {
        Assert.AreEqual(PipeWireMediaKind.Audio, PipeWireMediaClass.ParseKind("Audio"));
        Assert.AreEqual(PipeWireMediaFlow.Unknown, PipeWireMediaClass.ParseFlow("Audio"));
    }

    [TestMethod]
    public void AStreamWithNoMedium_ReportsUnknownKind()
    {
        Assert.AreEqual(PipeWireMediaKind.Unknown, PipeWireMediaClass.ParseKind("Stream/Output"));
        Assert.AreEqual(PipeWireMediaFlow.Source, PipeWireMediaClass.ParseFlow("Stream/Output"));
    }

    // ---------------------------------------------------------------- sample formats
    [TestMethod]
    [DataRow(AudioSampleFormat.U8, 1)]
    [DataRow(AudioSampleFormat.S16Le, 2)]
    [DataRow(AudioSampleFormat.S24Le, 3)]
    [DataRow(AudioSampleFormat.S32Le, 4)]
    [DataRow(AudioSampleFormat.F32Le, 4)]
    public void BytesPerSample_MatchesTheFormatWidth(AudioSampleFormat fmt, int expected) =>
        Assert.AreEqual(expected, fmt.BytesPerSample());

    [TestMethod]
    public void EveryUsableSampleFormat_HasANonZeroWidth()
    {
        // FrameCount divides by this, so a zero would be a divide-by-zero on a real capture.
        foreach (AudioSampleFormat fmt in Enum.GetValues<AudioSampleFormat>())
        {
            if (fmt is AudioSampleFormat.Unknown)
            {
                continue;
            }

            Assert.IsGreaterThan(
                0,
                fmt.BytesPerSample(),
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{fmt} reports a width of {fmt.BytesPerSample()}"
                )
            );
        }
    }

    [TestMethod]
    public void AnUnknownFormat_HasNoWidthAndStillDoesNotDivideByZero()
    {
        // Zero is the honest width for a format whose layout is unknown, and it is only safe
        // because SamplesPerChannel treats a non-positive stride as no frames rather than dividing. The
        // two belong together: widening the enum requires keeping that guard.
        Assert.AreEqual(0, AudioSampleFormat.Unknown.BytesPerSample());

        var frame = new AudioFrame(new byte[64])
        {
            SampleRate = 48000,
            Channels = 2,
            Format = AudioSampleFormat.Unknown,
        };
        Assert.AreEqual(
            0,
            frame.SamplesPerChannel,
            "an unknown format must report no frames, not throw"
        );
    }

    [TestMethod]
    [DataRow(AudioSampleFormat.S16Le, 2, 480)] // 1920 bytes / (2ch * 2B)
    [DataRow(AudioSampleFormat.F32Le, 2, 240)] // 1920 / (2 * 4)
    [DataRow(AudioSampleFormat.U8, 1, 1920)] // 1920 / (1 * 1)
    [DataRow(AudioSampleFormat.S24Le, 2, 320)] // 1920 / (2 * 3)
    public void SamplesPerChannel_DividesBytesByChannelsAndWidth(
        AudioSampleFormat fmt,
        int channels,
        int expected
    )
    {
        var frame = new AudioFrame(new byte[1920])
        {
            SampleRate = 48000,
            Channels = channels,
            Format = fmt,
        };
        Assert.AreEqual(expected, frame.SamplesPerChannel);
    }

    [TestMethod]
    public void SamplesPerChannel_TruncatesAPartialFrameRatherThanRoundingUp()
    {
        // 5 bytes of stereo S16 is one whole frame plus a dangling byte.
        var frame = new AudioFrame(new byte[5])
        {
            SampleRate = 48000,
            Channels = 2,
            Format = AudioSampleFormat.S16Le,
        };
        Assert.AreEqual(1, frame.SamplesPerChannel);
    }

    [TestMethod]
    public void AnEmptyAudioFrame_ReportsNoFramesRatherThanThrowing()
    {
        var frame = new AudioFrame([])
        {
            SampleRate = 48000,
            Channels = 2,
            Format = AudioSampleFormat.F32Le,
        };
        Assert.AreEqual(0, frame.SamplesPerChannel);
    }

    // ---------------------------------------------------------------- frames
    [TestMethod]
    public void AnAudioCopy_KeepsItsSamplesAndWhatIsSaidAboutThem()
    {
        byte[] samples = [10, 20, 30, 40, 50, 60, 70, 80];
        var timing = new FrameTiming { GraphTime = Ns.Time(700), Delay = Ns.Time(200) };
        var frame = new AudioFrame(samples)
        {
            SampleRate = 48000,
            Channels = 2,
            Format = AudioSampleFormat.F32Le,
            SequenceNumber = 4,
            Timing = timing,
        };

        OwnedAudioFrame owned = frame.Copy();
        samples[0] = 99;

        Assert.AreEqual(10, owned.Samples.Span[0], "the copy still reads the producer's memory");
        Assert.HasCount(8, owned.Samples);
        Assert.AreEqual(1, owned.Frame.SamplesPerChannel);
        Assert.AreEqual(48000, owned.SampleRate);
        Assert.AreEqual(2, owned.Channels);
        Assert.AreEqual(AudioSampleFormat.F32Le, owned.Format);
        Assert.AreEqual(4ul, owned.SequenceNumber);
        Assert.AreEqual(timing, owned.Timing);
    }

    [TestMethod]
    public void ReadFloatArray_ReturnsEmptyWhenThePropertyIsAbsent()
    {
        // A node with no channel volumes has no array to read, which is not an error.
        Assert.IsEmpty(PipeWireNodeProxy.ReadFloatArray(props: null, SpaProp.ChannelVolumes));

        var props = new SpaObject(
            SpaType.ObjectProps,
            SpaParamType.Props,
            [new SpaPodProperty(SpaProp.Volume, SpaPodPropFlags.None, new SpaFloat(0.5f))]
        );
        Assert.IsEmpty(PipeWireNodeProxy.ReadFloatArray(props, SpaProp.ChannelVolumes));

        var withVolumes = new SpaObject(
            SpaType.ObjectProps,
            SpaParamType.Props,
            [
                new SpaPodProperty(
                    SpaProp.ChannelVolumes,
                    SpaPodPropFlags.None,
                    new SpaArray(SpaType.Float, [new SpaFloat(0.5f), new SpaFloat(0.25f)])
                ),
            ]
        );
        Assert.AreSequenceEqual(
            [0.5f, 0.25f],
            [.. PipeWireNodeProxy.ReadFloatArray(withVolumes, SpaProp.ChannelVolumes)]
        );
    }

    [TestMethod]
    public void SyncBuffersParam_DeclaresSyncBlocksAndMandatoryMetaType()
    {
        // Explicit sync rides two extra data blocks plus a mandatory metaType: a peer that cannot
        // carry timeline metadata must refuse rather than silently accept unordered buffers.
        SpaObject o = Wire.Cross(
            BufferRequirements.Video(
                size: 1024,
                stride: 256,
                dataTypes: 1 << (int)SpaDataType.DmaBuf,
                blocks: 1,
                syncDataBlocks: 2
            )
        );
        Assert.AreEqual(3, Assert.IsInstanceOfType<SpaInt>(o[SpaParamBuffers.Blocks]).Value);

        SpaPodProperty? metaType = o.Find(SpaParamBuffers.MetaType);
        Assert.IsNotNull(metaType, "the sync buffers param must carry a metaType");
        Assert.AreNotEqual(
            SpaPodPropFlags.None,
            metaType.Flags & SpaPodPropFlags.Mandatory,
            "the metaType must be mandatory, not advisory"
        );
        Assert.AreEqual(1 << (int)SpaMetaType.SyncTimeline, ((SpaInt)metaType.Value).Value);
    }
}
