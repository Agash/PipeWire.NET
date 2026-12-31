using System.Runtime.Versioning;
using System.Text;
using PipeWire.NET.Graph;
using PipeWire.NET.Interop;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>Reads objects from properties, including those a daemon should never send.</summary>
[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class RegistryParsingTests : PipeWireTestBase
{
    // ------------------------------------------------------------------ ports
    [TestMethod]
    [DataRow(null)]
    [DataRow("not-a-number")]
    [DataRow("")]
    [DataRow("-1")]
    [DataRow("99999999999999999999")] // overflows uint
    [DataRow("12abc")]
    public void APortWithoutAUsableNodeId_IsRefusedNamingIt(string? nodeId)
    {
        FormatException refused = Assert.ThrowsExactly<FormatException>(() =>
            Announced.Port(42, ("node.id", nodeId), ("port.direction", "out"))
        );

        Assert.Contains("node.id", refused.Message);
    }

    [TestMethod]
    [DataRow(" 7")]
    [DataRow("7 ")]
    [DataRow("+7")]
    public void ANodeIdWithSpacesOrASign_IsAccepted(string nodeId) =>
        Assert.AreEqual(
            7u,
            Announced.Port(42, ("node.id", nodeId), ("port.direction", "out")).NodeId,
            "losing the port over a space would be worse"
        );

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("sideways")]
    [DataRow("In")] // casing matters
    [DataRow("0")] // Enum.TryParse would have taken this as In
    [DataRow("out ")] // trailing space is a different value
    public void APortWithoutAUsableDirection_IsRefusedNamingIt(string? direction)
    {
        FormatException refused = Assert.ThrowsExactly<FormatException>(() =>
            Announced.Port(42, ("node.id", "7"), ("port.direction", direction))
        );

        Assert.Contains("port.direction", refused.Message);
    }

    [TestMethod]
    [DataRow("in", SpaDirection.Input)]
    [DataRow("out", SpaDirection.Output)]
    [DataRow("control", SpaDirection.Input)]
    [DataRow("notify", SpaDirection.Output)]
    public void AWellFormedPort_ReadsEveryProperty(string direction, SpaDirection expected)
    {
        PipeWirePort port = Announced.Port(
            42,
            ("node.id", "7"),
            ("port.direction", direction),
            ("port.name", "capture_FL"),
            ("port.monitor", "true"),
            ("port.id", "3"),
            ("port.control", "true"),
            ("format.dsp", "32 bit float mono audio"),
            ("audio.channel", "FL"),
            ("port.alias", "alsa:capture_FL"),
            ("port.group", "stream.0")
        );

        Assert.AreEqual(42u, port.Id);
        Assert.AreEqual(7u, port.NodeId);
        Assert.AreEqual(expected, port.Direction);
        Assert.AreEqual("capture_FL", port.Name);
        Assert.IsTrue(port.IsMonitor);
        Assert.AreEqual(3u, port.Index);
        Assert.IsTrue(port.IsControl);
        Assert.AreEqual("32 bit float mono audio", port.DspFormat);
        Assert.AreEqual(SpaAudioChannel.FrontLeft, port.AudioChannel);
        Assert.AreEqual("alsa:capture_FL", port.Alias);
        Assert.AreEqual("stream.0", port.Group);
    }

    [TestMethod]
    public void AControlPortSpeltEitherWay_ReadsAsAControlPort()
    {
        // PipeWire's adapters set port.control and keep the direction; JACK clients use the direction.
        PipeWirePort flagged = Announced.Port(1, 7, SpaDirection.Input, control: true);
        PipeWirePort directed = Announced.Port(2, ("node.id", "7"), ("port.direction", "notify"));
        PipeWirePort neither = Announced.Port(3, 7, SpaDirection.Input);

        Assert.IsTrue(flagged.IsControl, "port.control must count");
        Assert.IsTrue(directed.IsControl, "a port.direction of notify must count");
        Assert.AreEqual(SpaDirection.Output, directed.Direction);
        Assert.IsFalse(neither.IsControl);
        Assert.AreEqual(SpaDirection.Input, flagged.Direction);
    }

    [TestMethod]
    public void APortWithOnlyWhatItNeeds_Reads()
    {
        PipeWirePort port = Announced.Port(42, ("node.id", "7"), ("port.direction", "in"));

        Assert.IsNull(port.Name);
        Assert.IsFalse(port.IsMonitor, "an absent port.monitor is false, matching spa_atob");
        Assert.IsNull(port.Index);
        Assert.IsFalse(port.IsControl);
    }

    [TestMethod]
    [DataRow("true", true)]
    [DataRow("1", true)]
    [DataRow("false", false)]
    [DataRow("0", false)]
    [DataRow("True", false)] // spa_atob is ordinal
    [DataRow("yes", false)]
    public void PortBooleans_FollowSpaAtobExactly(string raw, bool expected) =>
        Assert.AreEqual(
            expected,
            Announced
                .Port(42, ("node.id", "7"), ("port.direction", "in"), ("port.monitor", raw))
                .IsMonitor
        );

    // ------------------------------------------------------------------ links
    [TestMethod]
    [DataRow("link.output.node", null)]
    [DataRow("link.output.port", null)]
    [DataRow("link.input.node", null)]
    [DataRow("link.input.port", null)]
    [DataRow("link.output.port", "not-a-number")]
    public void ALinkWithoutAUsableEndpoint_IsRefusedNamingIt(string key, string? value)
    {
        (string, string?)[] properties =
        [
            .. new (string Key, string? Value)[]
            {
                ("link.output.node", "1"),
                ("link.output.port", "2"),
                ("link.input.node", "3"),
                ("link.input.port", "4"),
            }.Where(pair => pair.Key != key),
            (key, value),
        ];

        FormatException refused = Assert.ThrowsExactly<FormatException>(() =>
            Announced.Link(99, properties)
        );

        Assert.Contains(key, refused.Message);
    }

    [TestMethod]
    public void AWellFormedLink_KeepsItsEndpointsInTheRightSlots()
    {
        PipeWireLink link = Announced.Link(99, 1, 2, 3, 4);

        Assert.AreEqual(99u, link.Id);
        Assert.AreEqual(1u, link.OutputNodeId);
        Assert.AreEqual(2u, link.OutputPortId);
        Assert.AreEqual(3u, link.InputNodeId);
        Assert.AreEqual(4u, link.InputPortId);
    }

    // ------------------------------------------------------------------ nodes
    [TestMethod]
    public void ANodeWithNoPropertiesAtAll_Reads()
    {
        PipeWireNode node = Announced.Node(5);

        Assert.AreEqual(5u, node.Id);
        Assert.IsNull(node.Name);
        Assert.IsNull(node.MediaClass);
        Assert.AreEqual(PipeWireMediaKind.Unknown, node.Media);
        Assert.AreEqual(PipeWireMediaFlow.Unknown, node.Flow);
    }

    [TestMethod]
    public void AWellFormedNode_ReadsEveryProperty()
    {
        PipeWireNode node = Announced.Node(
            5,
            ("node.name", "alsa_output.pci"),
            ("node.description", "Speakers"),
            ("node.nick", "Spk"),
            ("media.class", "Audio/Sink"),
            ("device.id", "42"),
            ("object.serial", "8814"),
            ("some.module.key", "kept")
        );

        Assert.AreEqual("alsa_output.pci", node.Name);
        Assert.AreEqual("Speakers", node.Description);
        Assert.AreEqual("Spk", node.Nick);
        Assert.AreEqual("Audio/Sink", node.MediaClass);
        Assert.AreEqual(PipeWireMediaKind.Audio, node.Media);
        Assert.AreEqual(PipeWireMediaFlow.Sink, node.Flow);
        Assert.AreEqual(42u, node.DeviceId);
        Assert.AreEqual(8814ul, node.Serial);
        Assert.AreEqual("kept", node.Properties["some.module.key"]);
        Assert.AreEqual("alsa_output.pci", node.Properties[PipeWireKeys.NodeName]);
        Assert.IsNull(node.Properties.GetValueOrDefault("not.sent"));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("not-a-number")]
    public void ANodeWithoutAUsableDevice_ReportsNone(string? device) =>
        Assert.IsNull(Announced.Node(5, ("device.id", device)).DeviceId);

    // ------------------------------------------------------------------ property dictionaries
    [TestMethod]
    public void APropertyWithANullValue_ReadsAsAbsentAndDoesNotStopTheRest()
    {
        PipeWireNode node = Announced.Node(5, ("node.name", null), ("media.class", "Audio/Sink"));

        Assert.IsNull(node.Name);
        Assert.AreEqual("Audio/Sink", node.MediaClass);
    }

    [TestMethod]
    public void DuplicateKeys_ResolveToTheFirstMatch() =>
        // spa_dict_lookup returns the first one.
        Assert.AreEqual(
            "first",
            Announced.Node(5, ("node.name", "first"), ("node.name", "second")).Name
        );

    [TestMethod]
    public void ADictionaryThatIsMissingOrLiesAboutItsLength_ReadsAsEmpty()
    {
        unsafe
        {
            var empty = new spa_dict { n_items = 0, items = null };
            var lying = new spa_dict { n_items = 4, items = null };

            Assert.AreEqual(0, PipeWireProperties.From(dict: null).Count);
            Assert.AreEqual(0, PipeWireProperties.From(&empty).Count);
            Assert.AreEqual(0, PipeWireProperties.From(&lying).Count);
        }
    }

    [TestMethod]
    public void AnItemWithANullKey_IsSkipped()
    {
        byte[] key = Encoding.UTF8.GetBytes("node.name\0");
        byte[] value = Encoding.UTF8.GetBytes("kept\0");
        unsafe
        {
            spa_dict_item* items = stackalloc spa_dict_item[2];
            fixed (byte* pinnedKey = key)
            fixed (byte* pinnedValue = value)
            {
                items[0] = new spa_dict_item { key = null, value = (sbyte*)pinnedValue };
                items[1] = new spa_dict_item
                {
                    key = (sbyte*)pinnedKey,
                    value = (sbyte*)pinnedValue,
                };
                var dict = new spa_dict { n_items = 2, items = items };

                var properties = PipeWireProperties.From(&dict);

                Assert.AreEqual(1, properties.Count);
                Assert.AreEqual("kept", properties["node.name"]);
            }
        }
    }
}
