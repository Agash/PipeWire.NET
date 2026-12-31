using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// Every kind of choice, written and read back.
/// </summary>
/// <remarks>
/// The writer and the parser are two independent encodings of the same wire layout. A round trip
/// catches the class where they disagree without anybody having to predict which field will be
/// wrong next. The daemon is not involved; this is the encoding, not the protocol.
/// </remarks>
[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class SpaPodChoiceRoundTripTests : PipeWireTestBase
{
    [TestMethod]
    public void ChoiceEnumOverIds_LeadsWithTheDefaultAndThenEveryValue()
    {
        // Choice(Enum) is {default, alt0, alt1, ...}: the first child is the preferred value and the
        // rest are what may be selected, so the default appears twice. Writing it once leaves a
        // default with no alternatives, which is a negotiation that fails with "no more input
        // formats" rather than an error anybody can read.
        SpaChoice choice = RoundTrip(
            SpaChoice.OneOf(
                new SpaId(SpaVideoFormat.Bgra),
                new SpaId(SpaVideoFormat.Rgba),
                new SpaId(SpaVideoFormat.Nv12)
            )
        );
        Assert.AreEqual(SpaChoiceType.Enum, choice.Kind);
        Assert.AreEqual(SpaType.Id, choice.ChildType);

        Assert.AreSequenceEqual(
            [
                (uint)SpaVideoFormat.Bgra,
                (uint)SpaVideoFormat.Bgra,
                (uint)SpaVideoFormat.Rgba,
                (uint)SpaVideoFormat.Nv12,
            ],
            [.. choice.Alternatives.Cast<SpaId>().Select(v => v.Value.Value)],
            "the default must lead, and every offered value must follow it in order"
        );
    }

    [TestMethod]
    public void ChoiceEnumOverLongs_LeadsWithTheDefaultAndThenEveryModifier()
    {
        long[] modifiers = [0x0100000000000001L, 0x0100000000000002L, 0L];

        SpaChoice choice = RoundTrip(SpaChoice.OneOf([.. modifiers.Select(m => new SpaLong(m))]));
        Assert.AreEqual(SpaChoiceType.Enum, choice.Kind);
        Assert.AreEqual(SpaType.Long, choice.ChildType);
        Assert.AreSequenceEqual(
            [modifiers[0], .. modifiers],
            [.. choice.Alternatives.Cast<SpaLong>().Select(v => v.Value)],
            "a single modifier written once would be a default with nothing to select"
        );
    }

    [TestMethod]
    public void ChoiceRangeOverInts_ReadsBackAsDefaultMinMax()
    {
        SpaChoice choice = RoundTrip(
            SpaChoice.Between(new SpaInt(44100), new SpaInt(8000), new SpaInt(192000))
        );
        Assert.AreEqual(SpaChoiceType.Range, choice.Kind);
        Assert.AreEqual(SpaType.Int, choice.ChildType);
        Assert.AreSequenceEqual(
            [44100, 8000, 192000],
            [.. choice.Alternatives.Cast<SpaInt>().Select(v => v.Value)],
            "Range is three values in the order default, min, max"
        );
    }

    [TestMethod]
    public void ChoiceFlagsOverInt_CarriesExactlyOneValue()
    {
        // The header documents Flags as carrying its flags in the first value, singular, unlike
        // Range and Enum.
        SpaChoice choice = RoundTrip(SpaChoice.AnyOf(new SpaInt(0b1011)));
        Assert.AreEqual(SpaChoiceType.Flags, choice.Kind);
        Assert.AreEqual(SpaType.Int, choice.ChildType);
        Assert.HasCount(
            1,
            choice.Alternatives,
            "Flags carries one value, not a default and a mask"
        );
        Assert.AreEqual(0b1011, ((SpaInt)choice.Alternatives[0]).Value);
    }

    [TestMethod]
    public void ChoiceRangeOverRectangles_ReadsBackAsDefaultMinMax()
    {
        SpaChoice choice = RoundTrip(
            SpaChoice.Between(
                new SpaRectangle(1920, 1080),
                new SpaRectangle(320, 240),
                new SpaRectangle(3840, 2160)
            )
        );
        Assert.AreEqual(SpaChoiceType.Range, choice.Kind);
        Assert.AreEqual(SpaType.Rectangle, choice.ChildType);

        ImmutableArray<SpaRectangle> r = [.. choice.Alternatives.Cast<SpaRectangle>()];
        Assert.HasCount(3, r);
        Assert.AreEqual((1920u, 1080u), (r[0].Width, r[0].Height));
        Assert.AreEqual((320u, 240u), (r[1].Width, r[1].Height));
        Assert.AreEqual((3840u, 2160u), (r[2].Width, r[2].Height));
    }

    [TestMethod]
    public void ChoiceRangeOverFractions_ReadsBackAsDefaultMinMax()
    {
        SpaChoice choice = RoundTrip(
            SpaChoice.Between(
                new SpaFraction(30, 1),
                new SpaFraction(1, 1),
                new SpaFraction(240, 1)
            )
        );
        Assert.AreEqual(SpaChoiceType.Range, choice.Kind);
        Assert.AreEqual(SpaType.Fraction, choice.ChildType);

        ImmutableArray<SpaFraction> f = [.. choice.Alternatives.Cast<SpaFraction>()];
        Assert.HasCount(3, f);
        Assert.AreEqual((30u, 1u), (f[0].Numerator, f[0].Denominator));
        Assert.AreEqual((1u, 1u), (f[1].Numerator, f[1].Denominator));
        Assert.AreEqual((240u, 1u), (f[2].Numerator, f[2].Denominator));
    }

    [TestMethod]
    public void AnyNumberOfModifiers_SurvivesTheRoundTrip()
    {
        // The count goes in the header and the values follow it. An off-by-one there is invisible at
        // one or two values and corrupts everything after the choice at larger counts, so the sizes
        // are swept rather than sampled.
        var random = new Random(20260902);

        for (int count = 1; count <= 40; count++)
        {
            long[] values = [.. Enumerable.Range(0, count).Select(_ => (long)random.Next())];

            SpaChoice choice = RoundTrip(
                SpaChoice.OneOf([.. values.Select(value => new SpaLong(value))])
            );

            Assert.AreSequenceEqual(
                [values[0], .. values],
                [.. choice.Alternatives.Cast<SpaLong>().Select(v => v.Value)],
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"a choice of {count} values did not survive"
                )
            );
        }
    }

    [TestMethod]
    public void AChoicePropertyAmongOthers_LeavesTheOthersReadable()
    {
        // A choice is variable-length in the middle of a run of fixed-length properties. If its size
        // is written wrong the parser resumes mid-pod, and what breaks is the property after it
        // rather than the choice itself.
        SpaObject obj = Wire.Cross(
            new SpaObject(
                SpaType.ObjectFormat,
                SpaParamType.EnumFormat,
                [
                    new(SpaFormat.MediaType, new SpaId(SpaMediaType.Video)),
                    new(
                        SpaFormat.VideoFormat,
                        SpaChoice.OneOf(
                            new SpaId(SpaVideoFormat.Bgra),
                            new SpaId(SpaVideoFormat.Nv12)
                        )
                    ),
                    new(SpaFormat.VideoSize, new SpaRectangle(1920, 1080)),
                    new(
                        SpaFormat.VideoFrameRate,
                        SpaChoice.Between(
                            new SpaFraction(30, 1),
                            new SpaFraction(1, 1),
                            new SpaFraction(240, 1)
                        )
                    ),
                    new(SpaFormat.MediaSubtype, new SpaId(SpaMediaSubtype.Raw)),
                ]
            )
        );

        Assert.HasCount(
            5,
            obj.Properties,
            "a property was lost, so a choice reported the wrong size"
        );

        var size = obj.Properties[2].Value as SpaRectangle;
        Assert.IsNotNull(size, "the property after a choice did not read back as itself");
        Assert.AreEqual((1920u, 1080u), (size.Width, size.Height));

        var subtype = obj.Properties[4].Value as SpaId;
        Assert.IsNotNull(
            subtype,
            "the property after the second choice did not read back as itself"
        );
        Assert.AreEqual(SpaMediaSubtype.Raw, subtype.Value.As<SpaMediaSubtype>());
    }

    private static SpaChoice RoundTrip(SpaChoice choice)
    {
        SpaObject read = Wire.Cross(
            new SpaObject(
                SpaType.ObjectFormat,
                SpaParamType.EnumFormat,
                [new(SpaFormat.VideoFormat, choice)]
            )
        );
        Assert.HasCount(1, read.Properties);
        return Assert.IsInstanceOfType<SpaChoice>(read.Properties[0].Value);
    }
}
