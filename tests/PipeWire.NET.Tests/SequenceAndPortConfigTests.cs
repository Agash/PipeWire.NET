#pragma warning disable MSTEST0051 // A ref struct cannot be captured, so it is made where it is used.
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// The sequence writer and the port-configuration model.
/// </summary>
/// <remarks>
/// The writer is checked by parsing what it wrote: the reader is the thing the daemon's own output
/// is validated against, so agreeing with it is the only meaningful statement about the bytes.
/// </remarks>
[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class SequenceAndPortConfigTests : PipeWireTestBase
{
    [TestMethod]
    public void AnEmptySequence_RoundTrips()
    {
        var value = (SpaSequence)Parse(SpaPod.ToBytes(new SpaSequence(48000, [])));

        Assert.AreEqual(48000u, value.Unit);
        Assert.IsEmpty(value.Controls);
    }

    [TestMethod]
    public void ASequenceOfMidiControls_RoundTripsWithItsOffsetsAndBytes()
    {
        // Note on, note off. The bytes are opaque to the pod layer, which is the point: a control
        // carries a payload the sequence does not interpret.
        byte[] noteOn = [0x90, 0x40, 0x7f];
        byte[] noteOff = [0x80, 0x40, 0x00];

        var value = (SpaSequence)Parse(
            SpaPod.ToBytes(
                new SpaSequence(
                    0,
                    [
                        new(0, SpaControlType.Ump, new SpaBytes([.. noteOn])),
                        new(480, SpaControlType.Ump, new SpaBytes([.. noteOff])),
                    ]
                )
            )
        );

        Assert.AreEqual(0u, value.Unit);
        Assert.HasCount(2, value.Controls);

        Assert.AreEqual(0u, value.Controls[0].Offset);
        Assert.AreEqual(SpaControlType.Ump, value.Controls[0].Type);
        Assert.AreSequenceEqual(noteOn, [.. ((SpaBytes)value.Controls[0].Value).Value]);

        Assert.AreEqual(480u, value.Controls[1].Offset);
        Assert.AreSequenceEqual(noteOff, [.. ((SpaBytes)value.Controls[1].Value).Value]);
    }

    [TestMethod]
    public void AControlWhosePayloadIsNotAMultipleOfEight_IsStillReadBack()
    {
        // Every pod is padded to eight bytes, and the padding belongs between pods rather than to
        // the pod. A writer that counted it into the size makes the reader compute a wrong number of
        // following controls, which shows up as a refusal here rather than as a wrong value.
        foreach (int length in new[] { 1, 3, 7, 8, 9, 15, 16 })
        {
            byte[] payload = [.. Enumerable.Range(0, length).Select(static i => (byte)i)];

            var bytes = new SpaBytes([.. payload]);
            var value = (SpaSequence)Parse(
                SpaPod.ToBytes(
                    new SpaSequence(
                        0,
                        [new(0, SpaControlType.Midi, bytes), new(1, SpaControlType.Midi, bytes)]
                    )
                )
            );

            Assert.HasCount(2, value.Controls, $"a {length} byte payload lost a control");
            Assert.AreSequenceEqual(
                payload,
                [.. ((SpaBytes)value.Controls[1].Value).Value],
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"a {length} byte payload came back wrong"
                )
            );
        }
    }

    [TestMethod]
    public void ASequenceOfPropertyControls_CarriesWholeObjects()
    {
        // The other control shape: a Props object applied at an offset, which is how timed
        // automation rides the same sequence as MIDI.
        var value = (SpaSequence)Parse(
            SpaPod.ToBytes(
                new SpaSequence(
                    0,
                    [
                        new(
                            256,
                            SpaControlType.Properties,
                            new SpaObject(
                                SpaType.ObjectProps,
                                SpaParamType.Props,
                                [new(SpaProp.LatencyOffsetNanoseconds, new SpaLong(1234))]
                            )
                        ),
                    ]
                )
            )
        );

        Assert.HasCount(1, value.Controls);
        Assert.AreEqual(256u, value.Controls[0].Offset);

        var props = (SpaObject)value.Controls[0].Value;
        Assert.AreEqual(SpaType.ObjectProps, props.ObjectType);
        Assert.AreEqual(new SpaLong(1234), props[SpaProp.LatencyOffsetNanoseconds]);
    }

    // ------------------------------------------------------------------ port configuration
    [TestMethod]
    public void APortConfig_SurvivesTheRoundTrip()
    {
        var written = new PipeWirePortConfig(
            SpaDirection.Input,
            SpaParamPortConfigMode.Dsp,
            Monitor: true,
            Control: true
        );

        var read = PipeWirePortConfig.From(written.ToParameter());

        Assert.AreEqual(written, read);
    }

    [TestMethod]
    public void APortConfigWithoutAFormatFilter_DoesNotWriteAnEmptyOne()
    {
        // An empty Object property is not the same as an absent one: the adapter reads it as a
        // filter matching nothing, so a config with no filter must omit the property entirely.
        SpaObject param = new PipeWirePortConfig(
            SpaDirection.Output,
            SpaParamPortConfigMode.Convert
        ).ToParameter();

        Assert.IsNull(
            param[SpaParamPortConfig.Format],
            "an absent format filter was written as an empty object"
        );
    }

    [TestMethod]
    public void APortConfigCarryingAFormatFilter_KeepsIt()
    {
        var filter = new SpaObject(
            SpaType.ObjectFormat,
            SpaParamType.EnumFormat,
            [new SpaPodProperty(SpaFormat.AudioChannels, SpaPodPropFlags.None, new SpaInt(2))]
        );

        var written = new PipeWirePortConfig(
            SpaDirection.Input,
            SpaParamPortConfigMode.Dsp,
            Format: filter
        );

        var read = PipeWirePortConfig.From(written.ToParameter());

        Assert.IsNotNull(read?.Format);
        Assert.AreEqual(new SpaInt(2), read.Format[SpaFormat.AudioChannels]);
    }

    [TestMethod]
    public void AnObjectOfAnotherType_IsNotReadAsAPortConfig()
    {
        var props = new SpaObject(SpaType.ObjectProps, SpaParamType.Props, []);

        Assert.IsNull(PipeWirePortConfig.From(props));
        Assert.IsNull(PipeWirePortConfig.From(param: null));
    }

    // ------------------------------------------------------------------ live session
    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    public async Task APortConfigWrite_ReachesTheDaemon()
    {
        // The adapter owns port configuration, so this is attempted against a node that has
        // one to write: whether the daemon accepts or refuses, the write path itself is what
        // is under test, and both outcomes complete the round trip. The node is throwaway
        // because a successful write destroys and recreates its ports.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40), TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-portconfig-live",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;

        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "PortConfigLive",
            new()
            {
                Name = string.Create(
                    CultureInfo.InvariantCulture,
                    $"pwnet_pconf_{Environment.ProcessId}_{Random.Shared.Next():x}"
                ),
            },
            cts.Token
        );

        try
        {
            await using PipeWireNodeProxy control = await registry.BindAsync(node, cts.Token);

            ImmutableArray<PipeWirePortConfig> configs = await control.EnumeratePortConfigsAsync(
                cts.Token
            );
            TestContext.WriteLine($"adapter reports {configs.Length} port configs");

            var dsp = new PipeWirePortConfig(SpaDirection.Output, SpaParamPortConfigMode.Dsp);

            try
            {
                await control.SetPortConfigAsync(dsp, cts.Token);
                TestContext.WriteLine("port config write accepted");
            }
            catch (PipeWireException ex)
            {
                TestContext.WriteLine($"port config write refused: {ex.Message}");
            }
        }
        finally
        {
            await registry.DestroyAsync(node.Id, cts.Token);
        }
    }

    // ------------------------------------------------------------------ the sequence writer
    private static SpaValue Parse(ReadOnlySpan<byte> pod)
    {
        Assert.IsTrue(
            SpaPod.TryParse(pod, out SpaValue? value),
            "the writer produced bytes the reader refuses"
        );

        // ! Asserted above.
        return value!;
    }
}
