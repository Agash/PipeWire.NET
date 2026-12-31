using System.Collections.Immutable;
using System.Runtime.Versioning;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// The wire half of DMA-BUF device-ID negotiation, checked against the shapes upstream builds: the
/// Capability ParamDict, the PeerCapability a stream is answered with, the device encoding, and the
/// format lists each end announces.
/// </summary>
/// <remarks>
/// No daemon. The pods are built the way upstream's <c>spa_param_dict_build_dict</c> and
/// <c>spa_peer_param_build_*</c> build them, so a mismatch here is a mismatch with every other
/// PipeWire client. The end-to-end half is <see cref="DeviceIdNegotiationEndToEndTests"/>.
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[SupportedOSPlatform("linux")]
public sealed class DeviceIdNegotiationTests : PipeWireTestBase
{
    private static VideoOffer Geometry { get; } =
        new()
        {
            Width = 640,
            Height = 480,
            FrameRate = 30,
            IsFixedSize = true,
        };

    private static DrmDevice CardA => DrmDevice.FromNumbers(226, 128);

    private static DrmDevice CardB => DrmDevice.FromNumbers(226, 129);

    [TestMethod]
    public void ADevice_IsEncodedAsTheBytesOfItsDevT_InHostOrder()
    {
        // makedev(226, 128) = 0xE280; upstream's encode_hex runs over the dev_t's bytes as they sit
        // in memory, so on a little-endian machine the low byte comes first.
        Assert.AreEqual(0xE280UL, CardA.Id);
        Assert.AreEqual("80e2000000000000", DeviceIdNegotiation.EncodeDevice(CardA.Id));
        Assert.AreEqual(CardA.Id, DeviceIdNegotiation.DecodeDevice("80e2000000000000"));

        Assert.IsNull(DeviceIdNegotiation.DecodeDevice("80e2"), "a short value is not a dev_t");
        Assert.IsNull(DeviceIdNegotiation.DecodeDevice("zz00000000000000"), "not hex");
    }

    [TestMethod]
    public void ADrmDevice_IsItsNumber_AndNotItsPath()
    {
        Assert.AreEqual(226u, CardA.Major);
        Assert.AreEqual(128u, CardA.Minor);
        Assert.AreEqual(CardA, new DrmDevice(CardA.Id, "/dev/dri/renderD128"));
        Assert.AreEqual(
            CardA.GetHashCode(),
            new DrmDevice(CardA.Id, "/somewhere/else").GetHashCode()
        );
        Assert.AreNotEqual(CardA, CardB);
        Assert.AreEqual(
            "226:128 (/dev/dri/renderD128)",
            new DrmDevice(CardA.Id, "/dev/dri/renderD128").ToString()
        );
    }

    [TestMethod]
    public void TheRenderNodesOnThisMachine_ReadBackAsTheNodesTheyCameFrom()
    {
        ImmutableArray<DrmDevice> nodes = DrmDevice.EnumerateRenderNodes();
        if (nodes.IsEmpty)
        {
            Assert.Inconclusive("No render node on this machine.");
        }

        foreach (DrmDevice node in nodes)
        {
            Assert.IsNotNull(node.RenderNodePath);
            Assert.AreEqual(226u, node.Major, $"{node} is not a DRM device number");
            Assert.AreEqual(node, DrmDevice.FromRenderNode(node.RenderNodePath));
        }

        Assert.ThrowsExactly<ArgumentException>(() => DrmDevice.FromRenderNode("/dev/null"));
    }

    [TestMethod]
    public void AProducersCapability_ReadsBackAsNegotiatingWithItsDevices()
    {
        SpaObject capability = DeviceIdNegotiation.Capability([CardA, CardB]);

        // What spa_param_dict_build_dict writes: a ParamDict object with one HINT_DICT property holding
        // a struct of Int n followed by n key/value string pairs.
        SpaObject dict = Wire.Cross(capability);
        Assert.AreEqual(SpaType.ObjectParamDict, dict.ObjectType);
        Assert.AreEqual(SpaParamType.Capability, dict.ObjectId);
        SpaPodProperty info = dict.Properties.Single();
        Assert.AreEqual((SpaKey)SpaParamDict.Info, info.Key);
        Assert.AreEqual(SpaPodPropFlags.HintDict, info.Flags);
        ImmutableArray<SpaValue> fields = ((SpaStruct)info.Value).Fields;
        Assert.AreEqual(new SpaInt(2), fields[0]);
        Assert.AreEqual(new SpaString("pipewire.device-id-negotiation"), fields[1]);
        Assert.AreEqual(new SpaString("1"), fields[2]);
        Assert.AreEqual(new SpaString("pipewire.device-ids"), fields[3]);
        Assert.AreEqual(
            new SpaString("""{"available-devices":["80e2000000000000","81e2000000000000"]}"""),
            fields[4]
        );

        PeerCapabilities peer = Parse(PeerCapability((57, capability)));
        Assert.IsTrue(peer.NegotiatesDeviceIds);
        Assert.AreSequenceEqual([CardA.Id, CardB.Id], [.. peer.AvailableDevices]);
        Assert.IsTrue(peer.Accepts(CardB.Id));
        Assert.IsFalse(peer.Accepts(DrmDevice.FromNumbers(226, 130).Id));
    }

    [TestMethod]
    public void AConsumersCapability_NegotiatesAndNamesNoDevices_WhichAcceptsAny()
    {
        PeerCapabilities peer = Parse(PeerCapability((57, DeviceIdNegotiation.Capability([]))));

        Assert.IsTrue(peer.NegotiatesDeviceIds);
        Assert.IsTrue(peer.AvailableDevices.IsEmpty);
        Assert.IsTrue(
            peer.Accepts(CardA.Id),
            "a peer that names no devices works with any, as video-play-fixate reads it"
        );
    }

    [TestMethod]
    public void TheDummyPeerCapability_SaysThePeerDoesNotNegotiate()
    {
        // stream.c's emit_dummy_peer_capability: one property keyed SPA_ID_INVALID with a None value.
        PeerCapabilities peer = Parse(PeerCapability((uint.MaxValue, null)));

        Assert.IsFalse(peer.NegotiatesDeviceIds);
        Assert.IsTrue(peer.AvailableDevices.IsEmpty);
        Assert.AreEqual(default, Parse(null), "a parameter that cannot be read is no capability");
    }

    [TestMethod]
    public void AMalformedDeviceList_IsReadAsNamingNone_NotAsAFailure()
    {
        SpaObject capability = Wire.Cross(
            new SpaObject(
                SpaType.ObjectParamDict,
                SpaParamType.Capability,
                [
                    new SpaPodProperty(
                        SpaParamDict.Info,
                        SpaPodPropFlags.HintDict,
                        new SpaStruct([
                            new SpaInt(2),
                            new SpaString("pipewire.device-id-negotiation"),
                            new SpaString("1"),
                            new SpaString("pipewire.device-ids"),
                            new SpaString("{\"available-devices\": [\"80e2\", 12, "),
                        ])
                    ),
                ]
            )
        );

        PeerCapabilities peer = Parse(PeerCapability((3, capability)));

        Assert.IsTrue(peer.NegotiatesDeviceIds);
        Assert.IsTrue(peer.AvailableDevices.IsEmpty);
    }

    [TestMethod]
    public void AFormatForADevice_CarriesItsIdMandatory_AndReadsBack()
    {
        SpaObject offer = Wire.Cross(
            VideoFormatPod.Offer(
                Geometry,
                [PixelFormat.Bgra],
                VideoFormatPod.Modifiers([0, 0x0100000000000001]),
                CardB.Id
            )
        );
        SpaPodProperty device = offer.Properties.Single(p =>
            p.Key == (SpaKey)SpaFormat.VideoDeviceId
        );
        Assert.AreEqual(SpaPodPropFlags.Mandatory, device.Flags);
        Assert.AreSequenceEqual(
            BitConverter.GetBytes(CardB.Id),
            [.. ((SpaBytes)device.Value).Value]
        );

        VideoFormatInfo info = VideoFormatPod.Read(offer, default);
        Assert.AreEqual(CardB.Id, info.DeviceId);
        Assert.IsTrue(
            info.ModifierNeedsFixation,
            "the negotiation offer leaves the modifier to fixate"
        );

        // The fixation pass keeps the device: a fixation without it matches none of a negotiating
        // peer's formats, which all name one.
        info = VideoFormatPod.Read(Wire.Cross(Geometry.ToFixation(info)), default);
        Assert.AreEqual(CardB.Id, info.DeviceId);
        Assert.IsFalse(info.ModifierNeedsFixation);
        Assert.AreEqual(0UL, info.Modifier);
    }

    [TestMethod]
    public void ANegotiatedFormat_YieldsItsDevice_FromInsideTheChoiceTheFilterWrapsItIn()
    {
        // The daemon's settled Format: spa_pod_filter_prop writes every property it intersected as a
        // Choice, and a single match stays a Choice(None) holding one value (filter.h 246-257). A
        // reader that only takes a bare Bytes pod reports the device as undefined - which is how the
        // first live run of the end-to-end tests streamed on the right device and reported none.
        SpaObject pod = Wire.Cross(
            new SpaObject(
                SpaType.ObjectFormat,
                SpaParamType.Format,
                [
                    new SpaPodProperty(
                        SpaFormat.MediaType,
                        SpaPodPropFlags.None,
                        new SpaId(SpaMediaType.Video)
                    ),
                    new SpaPodProperty(
                        SpaFormat.MediaSubtype,
                        SpaPodPropFlags.None,
                        new SpaId(SpaMediaSubtype.Raw)
                    ),
                    new SpaPodProperty(
                        SpaFormat.VideoDeviceId,
                        SpaPodPropFlags.Mandatory,
                        new SpaChoice(
                            SpaChoiceType.None,
                            SpaType.Bytes,
                            [new SpaBytes([.. BitConverter.GetBytes(CardB.Id)])]
                        )
                    ),
                    new SpaPodProperty(
                        SpaFormat.VideoFormat,
                        SpaPodPropFlags.None,
                        new SpaChoice(
                            SpaChoiceType.None,
                            SpaType.Id,
                            [new SpaId(SpaVideoFormat.Bgra)]
                        )
                    ),
                ]
            )
        );

        VideoFormatInfo info = VideoFormatPod.Read(pod, default);

        Assert.AreEqual(CardB.Id, info.DeviceId);
        Assert.AreEqual(PixelFormat.Bgra, info.Format);
    }

    [TestMethod]
    public void AFormatWithoutADevice_ReadsBackAsDeviceUndefined_EvenAfterOneThatHadIt()
    {
        SpaObject pod = Wire.Cross(
            VideoFormatPod.Offer(Geometry, [PixelFormat.Bgra], VideoFormatPod.Fixed(0))
        );

        var previous = new VideoFormatInfo(
            PixelFormat.Bgra,
            640,
            480,
            VideoColorInfo.Unknown,
            DeviceId: CardA.Id
        );
        VideoFormatInfo info = VideoFormatPod.Read(pod, previous);

        Assert.IsNull(
            info.DeviceId,
            "a device from the last negotiation must not survive into one that named none"
        );
    }

    [TestMethod]
    public void ANegotiatingPeer_IsOfferedOneFormatPerDeviceItAccepts_InOrder()
    {
        var cardC = DrmDevice.FromNumbers(226, 130);
        DmaBufDeviceOffer[] offers =
        [
            new(cardC, PixelFormat.Bgra, [0x0100000000000002]),
            new(CardA, PixelFormat.Bgra, [0]),
            new(CardB, PixelFormat.Bgra, [0x0100000000000001, 0]),
        ];

        // The producer named A and B only: C is filtered out, as video-play-fixate's has_device_id does.
        var peer = new PeerCapabilities(NegotiatesDeviceIds: true, [CardA.Id, CardB.Id]);
        ImmutableArray<SpaObject> formats = new VideoOffer
        {
            Width = 640,
            Height = 480,
            FrameRate = 30,
            IsFixedSize = false,

            SharedFormats = [PixelFormat.Bgra],
            MemoryFormats = [PixelFormat.Bgra],
            OffersMemory = true,
            Devices = [.. offers],
        }.ToParameters(peer);

        Assert.HasCount(3, formats);
        Assert.AreEqual(2, formats.Count(f => f.Find(SpaFormat.VideoDeviceId) is not null));

        List<VideoFormatInfo> read = Read(formats);
        Assert.AreEqual(CardA.Id, read[0].DeviceId);
        Assert.AreEqual(0UL, read[0].Modifier);
        Assert.AreEqual(CardB.Id, read[1].DeviceId);
        Assert.AreEqual(
            0x0100000000000001UL,
            read[1].Modifier,
            "each device keeps its own modifiers, first preferred"
        );
        Assert.IsNull(read[2].DeviceId);
        Assert.AreEqual(
            DrmFormatModifier.Invalid,
            read[2].Modifier,
            "the fallback is host memory: no modifier at all"
        );
    }

    [TestMethod]
    public void SeveralGpuFormats_AreOfferedPerDeviceInOrder_EachWithItsOwnModifiers()
    {
        // A GPU that imports NV12 linear only and BGRA tiled too; card B imports only BGRA.
        DmaBufDeviceOffer[] offers =
        [
            new(
                CardA,
                [new(PixelFormat.Bgra, [0x0100000000000001, 0]), new(PixelFormat.Nv12, [0])]
            ),
            new(CardB, PixelFormat.Bgra, [0]),
        ];
        var peer = new PeerCapabilities(NegotiatesDeviceIds: true, [CardA.Id, CardB.Id]);

        ImmutableArray<SpaObject> formats = new VideoOffer
        {
            Width = 640,
            Height = 480,
            FrameRate = 30,
            IsFixedSize = false,

            SharedFormats = [PixelFormat.Nv12, PixelFormat.Bgra],
            MemoryFormats = [PixelFormat.Nv12, PixelFormat.Bgra],
            OffersMemory = false,
            Devices = [.. offers],
        }.ToParameters(peer);

        Assert.HasCount(3, formats);
        Assert.AreEqual(3, formats.Count(f => f.Find(SpaFormat.VideoDeviceId) is not null));
        List<VideoFormatInfo> read = Read(formats);
        Assert.AreEqual(
            (PixelFormat.Nv12, CardA.Id, 0UL),
            (read[0].Format, read[0].DeviceId, read[0].Modifier)
        );
        Assert.AreEqual(
            (PixelFormat.Bgra, CardA.Id, 0x0100000000000001UL),
            (read[1].Format, read[1].DeviceId, read[1].Modifier)
        );
        Assert.AreEqual(
            (PixelFormat.Bgra, CardB.Id, 0UL),
            (read[2].Format, read[2].DeviceId, read[2].Modifier)
        );
    }

    [TestMethod]
    public void ModifiersFor_AFormatNotOffered_IsEmpty()
    {
        DmaBufDeviceOffer offer = new(CardA, PixelFormat.Bgra, [0]);

        Assert.HasCount(1, offer.ModifiersFor(PixelFormat.Bgra));
        Assert.IsTrue(offer.ModifiersFor(PixelFormat.Nv12).IsEmpty);
    }

    [TestMethod]
    public void TheHostMemoryFallback_OffersEveryFormatTheConsumerReads()
    {
        // A consumer that imports BGRA on the GPU but reads a camera's YUYV or NV12 from memory: the
        // DMA-BUF offer stays one format, the fallback lists them all, a pod each in order, so each
        // declares only the colour that fits it.
        var peer = new PeerCapabilities(NegotiatesDeviceIds: true, [CardA.Id]);
        VideoColorInfo bt709 = new(
            VideoColorRange.Limited,
            VideoColorMatrix.Bt709,
            VideoTransferFunction.Bt709,
            VideoColorPrimaries.Bt709
        );
        ImmutableArray<SpaObject> formats = new VideoOffer
        {
            Width = 640,
            Height = 480,
            FrameRate = 30,
            IsFixedSize = false,
            Color = bt709,
            SharedFormats = [PixelFormat.Bgra],
            MemoryFormats = [PixelFormat.Bgra, PixelFormat.Yuyv, PixelFormat.Nv12],
            OffersMemory = true,
            Devices = [new(CardA, PixelFormat.Bgra, [0])],
        }.ToParameters(peer);

        Assert.HasCount(4, formats);
        Assert.IsInstanceOfType<SpaId>(formats[0][SpaFormat.VideoFormat], "one GPU format");
        SpaVideoFormat[] order = [SpaVideoFormat.Bgra, SpaVideoFormat.Yuy2, SpaVideoFormat.Nv12];
        for (int i = 0; i < order.Length; i++)
        {
            SpaObject pod = formats[i + 1];
            Assert.AreEqual(
                order[i],
                Assert
                    .IsInstanceOfType<SpaId>(pod[SpaFormat.VideoFormat])
                    .Value.As<SpaVideoFormat>()
            );
            bool rgb = order[i] == SpaVideoFormat.Bgra;
            Assert.AreEqual(
                !rgb,
                pod[SpaFormat.VideoColorMatrix] is not null,
                $"{order[i]} matrix"
            );
            Assert.AreEqual(!rgb, pod[SpaFormat.VideoColorRange] is not null, $"{order[i]} range");
            Assert.IsNotNull(pod[SpaFormat.VideoTransferFunction], $"{order[i]} transfer");
        }
    }

    [TestMethod]
    public void APeerThatDoesNotNegotiate_IsOfferedTheFirstDevicesModifiersWithoutADevice()
    {
        DmaBufDeviceOffer[] offers =
        [
            new(CardA, PixelFormat.Bgra, [0x0100000000000001]),
            new(CardB, PixelFormat.Bgra, [0]),
        ];

        ImmutableArray<SpaObject> formats = new VideoOffer
        {
            Width = 640,
            Height = 480,
            FrameRate = 30,
            IsFixedSize = true,

            SharedFormats = [PixelFormat.Bgra],
            MemoryFormats = [PixelFormat.Bgra],
            OffersMemory = false,
            Devices = [.. offers],
        }.ToParameters(default);

        Assert.HasCount(1, formats);
        Assert.AreEqual(0, formats.Count(f => f.Find(SpaFormat.VideoDeviceId) is not null));
        VideoFormatInfo only = Read(formats).Single();
        Assert.IsNull(
            only.DeviceId,
            "an old peer cannot match a mandatory property it has never heard of"
        );
        Assert.AreEqual(0x0100000000000001UL, only.Modifier);
    }

    [TestMethod]
    public void DeviceOffers_AreValidatedBeforeAnythingIsSent()
    {
        Assert.ThrowsExactly<ArgumentException>(() => DeviceIdNegotiation.Validate([], "offers"));
        Assert.ThrowsExactly<ArgumentException>(() =>
            DeviceIdNegotiation.Validate([new(CardA, PixelFormat.Bgra, [])], "offers")
        );
        Assert.ThrowsExactly<ArgumentException>(() =>
            DeviceIdNegotiation.Validate([new(CardA, PixelFormat.Bgra, default)], "offers")
        );
        Assert.ThrowsExactly<ArgumentException>(() =>
            DeviceIdNegotiation.Validate([new DmaBufDeviceOffer(CardA, [])], "offers")
        );
        Assert.ThrowsExactly<ArgumentException>(() =>
            DeviceIdNegotiation.Validate(
                [
                    new DmaBufDeviceOffer(
                        CardA,
                        [new(PixelFormat.Bgra, [0]), new(PixelFormat.Bgra, [0])]
                    ),
                ],
                "offers"
            )
        );
        Assert.ThrowsExactly<ArgumentException>(() =>
            DeviceIdNegotiation.Validate(
                [
                    new(CardA, PixelFormat.Bgra, [0]),
                    new(new DrmDevice(CardA.Id, "/dev/dri/renderD128"), PixelFormat.Bgra, [0]),
                ],
                "offers"
            )
        );

        DeviceIdNegotiation.Validate(
            [new(CardA, PixelFormat.Bgra, [0]), new(CardB, PixelFormat.Bgra, [0])],
            "offers"
        );
    }

    [TestMethod]
    public void TheNegotiatedDevice_IsDescribedByTheMatchingOffer()
    {
        var named = new DrmDevice(CardB.Id, "/dev/dri/renderD129");
        DmaBufDeviceOffer[] offers =
        [
            new(CardA, PixelFormat.Bgra, [0]),
            new(named, PixelFormat.Bgra, [0]),
        ];

        Assert.IsNull(DeviceIdNegotiation.Resolve(negotiated: null, offers));
        // ! A device with a render node was picked for this test.
        Assert.AreEqual(
            "/dev/dri/renderD129",
            DeviceIdNegotiation.Resolve(CardB.Id, offers)!.Value.RenderNodePath
        );

        DrmDevice? unknown = DeviceIdNegotiation.Resolve(
            DrmDevice.FromNumbers(226, 140).Id,
            offers
        );
        // ! Asserted above.
        Assert.AreEqual(140u, unknown!.Value.Minor);
        Assert.IsNull(unknown.Value.RenderNodePath);
    }

    /// <summary>A PeerCapability the way the daemon hands it over: a PeerParam object keyed by peer id.</summary>
    private static SpaObject PeerCapability(params (uint PeerId, SpaObject? Capability)[] peers)
    {
        ImmutableArray<SpaPodProperty>.Builder props =
            ImmutableArray.CreateBuilder<SpaPodProperty>();
        foreach ((uint peerId, SpaObject? capability) in peers)
        {
            props.Add(new(SpaKey.FromRaw(peerId), (SpaValue?)capability ?? SpaNone.Instance));
        }

        return Wire.Cross(
            new SpaObject(SpaType.ObjectPeerParam, SpaParamType.PeerCapability, props.ToImmutable())
        );
    }

    private static PeerCapabilities Parse(SpaObject? parameter) =>
        DeviceIdNegotiation.Parse(parameter);

    private static List<VideoFormatInfo> Read(ImmutableArray<SpaObject> formats) =>
        [.. formats.Select(static format => VideoFormatPod.Read(Wire.Cross(format), default))];
}
