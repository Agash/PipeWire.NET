using System.Runtime.Versioning;
using System.Text;
using PipeWire.NET.Graph;

namespace PipeWire.NET.Tests;

/// <summary>
/// The kinds beyond node, port and link: device, client, factory, module, metadata and the daemon
/// singletons. Parsing is pure, so all of this runs without a daemon.
/// </summary>
[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class RegistryObjectKindTests : PipeWireTestBase
{
    // Property sets taken from a live session (pw-cli ls), not invented: a Device global really does
    // carry device.name and media.class, and a Module global really does carry only module.name.
    private static readonly (string Key, string? Value)[] _deviceProps =
    [
        ("object.serial", "50"),
        ("factory.id", "15"),
        ("client.id", "49"),
        ("device.api", "alsa"),
        ("device.description", "Radeon High Definition Audio Controller"),
        ("device.name", "alsa_card.pci-0000_e4_00.1"),
        ("device.nick", "HD-Audio Generic"),
        ("media.class", "Audio/Device"),
        ("object.path", "alsa:acp:Generic"),
    ];

    private static readonly (string Key, string? Value)[] _clientProps =
    [
        ("object.serial", "32"),
        ("module.id", "2"),
        ("pipewire.protocol", "protocol-native"),
        ("pipewire.sec.pid", "3046"),
        ("pipewire.sec.uid", "1000"),
        ("pipewire.sec.gid", "1000"),
        ("application.name", "xdg-desktop-portal"),
        ("pipewire.access", "portal"),
    ];

    [TestMethod]
    public void ADeviceGlobal_KeepsEveryPropertyAUiNeedsToNameIt()
    {
        PipeWireDevice device = Announced.Device(50, _deviceProps);

        Assert.AreEqual(50u, device.Id);
        Assert.AreEqual("alsa_card.pci-0000_e4_00.1", device.Name);
        Assert.AreEqual("Radeon High Definition Audio Controller", device.Description);
        Assert.AreEqual("HD-Audio Generic", device.Nick);
        Assert.AreEqual("alsa", device.Api);
        Assert.AreEqual("Audio/Device", device.MediaClass);
        Assert.AreEqual("alsa:acp:Generic", device.ObjectPath);
        Assert.AreEqual(15u, device.FactoryId);
        Assert.AreEqual(49u, device.ClientId);
    }

    [TestMethod]
    public void AClientGlobal_SeparatesWhatTheDaemonMeasuredFromWhatTheAppClaimed()
    {
        PipeWireClient client = Announced.Client(32, _clientProps);

        // Self-reported.
        Assert.AreEqual("xdg-desktop-portal", client.ApplicationName);
        // Read off the socket by the daemon, which is why these are the trustworthy ones.
        Assert.AreEqual(3046, client.ProcessId);
        Assert.AreEqual(1000u, client.UserId);
        Assert.AreEqual(1000u, client.GroupId);
        Assert.AreEqual("portal", client.Access);
        Assert.AreEqual("protocol-native", client.Protocol);
        Assert.AreEqual(2u, client.ModuleId);
    }

    [TestMethod]
    public void AGlobalWithNoPropertiesAtAll_StillParses()
    {
        // Metadata and the daemon singletons routinely arrive with an empty dictionary, and a
        // registry that dropped them would report a graph missing its default sink store.
        PipeWireDevice device = Announced.Device(1);
        PipeWireClient client = Announced.Client(2);

        Assert.AreEqual(1u, device.Id);
        Assert.IsNull(device.Name);
        Assert.IsNull(device.FactoryId);
        Assert.AreEqual(2u, client.Id);
        Assert.IsNull(client.ProcessId);
    }

    [TestMethod]
    public void ANumericPropertyThatIsNotANumber_CostsThatFieldAndNothingElse()
    {
        // The daemon is not trusted. A junk factory.id must not take the device with it.
        PipeWireDevice device = Announced.Device(
            7,
            ("device.name", "alsa_card.junk"),
            ("factory.id", "not-a-number"),
            ("client.id", "-1")
        );

        Assert.AreEqual("alsa_card.junk", device.Name, "the readable fields must survive");
        Assert.IsNull(device.FactoryId);
        Assert.IsNull(device.ClientId, "a negative id is not a uint and must not wrap around");
    }

    [TestMethod]
    public void TheSnapshotSortsObjectsByKind_AndFindsAStoreByName()
    {
        PipeWireDevice device = Announced.Device(10, ("device.name", "card"));
        PipeWireClient client = Announced.Client(11, ("application.name", "firefox"));
        PipeWireMetadata settings = Store(12, "settings");
        PipeWireMetadata defaults = Store(13, "default");
        var core = new PipeWireCore(0, PipeWirePermissions.None, 4, PipeWireProperties.Empty);

        var graph = new PipeWireGraphSnapshot(1, [device, client, settings, defaults, core]);

        Assert.AreSequenceEqual(
            new uint[] { 10 },
            [.. graph.Devices.Select(d => d.Id)],
            Microsoft.VisualStudio.TestTools.UnitTesting.SequenceOrder.InAnyOrder
        );
        Assert.AreSequenceEqual(
            new uint[] { 11 },
            [.. graph.Clients.Select(c => c.Id)],
            Microsoft.VisualStudio.TestTools.UnitTesting.SequenceOrder.InAnyOrder
        );
        Assert.AreSequenceEqual(
            new uint[] { 12, 13 },
            [.. graph.Metadata.Select(m => m.Id)],
            Microsoft.VisualStudio.TestTools.UnitTesting.SequenceOrder.InAnyOrder
        );
        Assert.AreSame(core, graph.Core);
        Assert.IsNull(graph.Profiler, "the daemon in this graph has no profiler");

        Assert.AreSame(defaults, graph.GetMetadata("default"));
        Assert.IsNull(graph.GetMetadata("Default"), "store names are compared exactly");

        Assert.AreSame(device, graph.GetDevice(10));
        Assert.IsNull(graph.GetDevice(11), "a client id must not resolve as a device");
        Assert.AreSame(client, graph.GetObject(11));
    }

    [TestMethod]
    public void TheseObjectsDoNotDisplaceNodesPortsOrLinks_InLookups()
    {
        // Ids are unique across all kinds, so one index must not shadow another.
        PipeWireDevice device = Announced.Device(1);
        var graph = new PipeWireGraphSnapshot(1, [Announced.Node(2), device]);

        Assert.IsNull(graph.GetNode(1), "id 1 is a device, not a node");
        Assert.IsNotNull(graph.GetDevice(1));
        Assert.IsNotNull(graph.GetNode(2));
        Assert.IsNull(graph.GetDevice(2));
    }

    [TestMethod]
    public void Create_ReadsEveryInterfaceAsItsOwnType()
    {
        (string Interface, Type Type)[] known =
        [
            ("Node", typeof(PipeWireNode)),
            ("Port", typeof(PipeWirePort)),
            ("Link", typeof(PipeWireLink)),
            ("Device", typeof(PipeWireDevice)),
            ("Client", typeof(PipeWireClient)),
            ("Factory", typeof(PipeWireFactory)),
            ("Module", typeof(PipeWireModule)),
            ("Metadata", typeof(PipeWireMetadata)),
            ("Core", typeof(PipeWireCore)),
            ("Profiler", typeof(PipeWireProfiler)),
            ("SecurityContext", typeof(PipeWireSecurityContext)),
        ];
        PipeWireProperties properties = Announced.Properties(
            ("node.id", "1"),
            ("port.direction", "in"),
            ("link.output.node", "1"),
            ("link.output.port", "2"),
            ("link.input.node", "3"),
            ("link.input.port", "4")
        );

        foreach ((string name, Type type) in known)
        {
            object? created = Create(name);
            Assert.IsNotNull(created, name);
            Assert.AreEqual(type, created.GetType(), name);
        }

        Assert.IsNull(Create("Teapot"));

        PipeWireObject? Create(string name) =>
            PipeWireObject.Create(
                Encoding.UTF8.GetBytes($"PipeWire:Interface:{name}"),
                7,
                PipeWirePermissions.None,
                3,
                properties
            );
    }

    private static PipeWireMetadata Store(uint id, string name) =>
        new(id, PipeWirePermissions.None, 3, Announced.Properties(("metadata.name", name)));
}
