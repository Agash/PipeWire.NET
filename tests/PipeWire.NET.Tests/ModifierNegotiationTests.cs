using System.Collections.Immutable;
using System.Runtime.Versioning;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class ModifierNegotiationTests : PipeWireTestBase
{
    // Two sample DRM format modifiers (values are opaque 64-bit tokens; the test only checks the wire
    // round-trip, not their meaning). Linear plus an AMD GFX9 tiled-ish token exercise multi-value.
    private const ulong ModLinear = 0;
    private const ulong ModTiled = 0x0300_0000_0000_0001;

    private static VideoOffer Geometry { get; } =
        new()
        {
            Width = 1920,
            Height = 1080,
            FrameRate = 30,
        };

    [TestMethod]
    public void AnOffer_LeavesTheChoiceOfItsModifiersToTheProducer()
    {
        SpaPodProperty? modifier = Wire.Cross(OfferOf(ModTiled, ModLinear))
            .Find(SpaFormat.VideoModifier);

        Assert.IsNotNull(modifier);
        Assert.AreEqual(SpaPodPropFlags.Mandatory | SpaPodPropFlags.DontFixate, modifier.Flags);

        // The default comes first and once more among the values. Without the second one a single modifier would leave
        // nothing to choose.
        Assert.AreEqual(
            new SpaChoice(
                SpaChoiceType.Enum,
                SpaType.Long,
                [LongOf(ModTiled), LongOf(ModTiled), LongOf(ModLinear)]
            ),
            modifier.Value
        );
    }

    [TestMethod]
    public void AFixation_HasOneModifierThatIsSettled()
    {
        SpaPodProperty? modifier = Wire.Cross(FixationOf(ModTiled)).Find(SpaFormat.VideoModifier);

        Assert.IsNotNull(modifier);
        Assert.AreEqual(SpaPodPropFlags.Mandatory, modifier.Flags);
        Assert.AreEqual(LongOf(ModTiled), modifier.Value);
    }

    [TestMethod]
    public void AFormatWithModifiersToChooseFrom_StillNeedsFixation()
    {
        VideoFormatInfo info = VideoFormatPod.Read(
            Wire.Cross(OfferOf(ModTiled, ModLinear)),
            default
        );

        Assert.AreEqual(ModTiled, info.Modifier, "the first one is the preferred one");
        Assert.IsTrue(info.ModifierNeedsFixation);
    }

    [TestMethod]
    public void AFormatWithOneModifier_IsFixated()
    {
        VideoFormatInfo info = VideoFormatPod.Read(Wire.Cross(FixationOf(ModTiled)), default);

        Assert.AreEqual(ModTiled, info.Modifier);
        Assert.IsFalse(info.ModifierNeedsFixation);
    }

    [TestMethod]
    public void ARangeOfModifiers_IsNoneToSettleOn()
    {
        // Its values are a lowest and a highest one.
        VideoFormatInfo info = VideoFormatPod.Read(
            Wire.Cross(
                VideoFormatPod.Offer(
                    Geometry,
                    [PixelFormat.Yuv420],
                    new SpaPodProperty(
                        SpaFormat.VideoModifier,
                        SpaPodPropFlags.DontFixate,
                        SpaChoice.Between(new SpaLong(0x100), new SpaLong(0), new SpaLong(0xFFFF))
                    )
                )
            ),
            default
        );

        Assert.AreEqual(DrmFormatModifier.Invalid, info.Modifier);
        Assert.IsFalse(info.ModifierNeedsFixation);
    }

    [TestMethod]
    public void VideoFrame_CarriesModifierAndPlanes()
    {
        ReadOnlySpan<VideoPlane> planes =
        [
            new VideoPlane(Fd: 7, Offset: 0, Stride: 1920, Size: 1920 * 1080),
            new VideoPlane(Fd: 7, Offset: 1920 * 1080, Stride: 1920, Size: 1920 * 1080 / 2),
        ];
        var frame = new VideoFrame(
            new VideoFrameInfo
            {
                Width = 1920,
                Height = 1080,
                Format = PixelFormat.Yuv420,
                BufferType = PipeWireBufferType.DmaBuf,
                Modifier = ModTiled,
            },
            default
        )
        {
            Planes = planes,
        };

        Assert.AreEqual(ModTiled, frame.Modifier);
        Assert.HasCount(2, frame.Planes);
        Assert.AreEqual(1920 * 1080u, frame.Planes[1].Offset);
    }

    private static SpaObject OfferOf(params ImmutableArray<ulong> modifiers) =>
        VideoFormatPod.Offer(Geometry, [PixelFormat.Yuv420], VideoFormatPod.Modifiers(modifiers));

    private static SpaObject FixationOf(ulong modifier) =>
        VideoFormatPod.Offer(Geometry, [PixelFormat.Yuv420], VideoFormatPod.Fixed(modifier));

    private static SpaLong LongOf(ulong modifier) => new(unchecked((long)modifier));
}
