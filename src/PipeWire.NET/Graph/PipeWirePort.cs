using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>
/// A discoverable port of a node in the local PipeWire graph.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed record PipeWirePort : PipeWireObject
{
    internal PipeWirePort(
        uint id,
        PipeWirePermissions permissions,
        uint interfaceVersion,
        PipeWireProperties properties
    )
        : base(id, permissions, interfaceVersion, properties)
    {
        NodeId = properties.RequiredId(PipeWireKeys.NodeId);
        Direction = ReadDirection(properties);
    }

    internal override PipeWirePort WithProperties(PipeWireProperties properties) =>
        new(Id, Permissions, InterfaceVersion, properties);

    // As impl-port.c writes it: a control port says "control" where another says "in", and "notify" where another says
    // "out". Written out, because Enum.TryParse would also take numbers and other casing.
    private static SpaDirection ReadDirection(PipeWireProperties properties) =>
        properties.Text(PipeWireKeys.PortDirection) switch
        {
            "in" or "control" => SpaDirection.Input,
            "out" or "notify" => SpaDirection.Output,
            var other => throw new FormatException(
                $"{PipeWireKeys.PortDirection} is '{other}', which is no port direction"
            ),
        };

    /// <summary>The global id of the node that owns this port.</summary>
    public uint NodeId { get; }

    /// <summary>The port's <c>port.name</c>, if it reported one.</summary>
    public string? Name => Properties.Text(PipeWireKeys.PortName);

    /// <summary>Whether data enters the node through this port or leaves it.</summary>
    public SpaDirection Direction { get; }

    /// <summary>True when this is a monitor port (<c>port.monitor</c>).</summary>
    public bool IsMonitor => Properties.Flag(PipeWireKeys.PortMonitor);

    /// <summary>
    /// The port's index within its node (<c>port.id</c>), which is what <c>pw-link</c> prints after
    /// the dot in <c>node.port</c>.
    /// </summary>
    /// <remarks>Not the global id; that is <see cref="PipeWireObject.Id"/>, which is unique across the graph.</remarks>
    public uint? Index => Properties.Id(PipeWireKeys.PortId);

    /// <summary>
    /// True when this port carries control data rather than media.
    /// </summary>
    /// <remarks>
    /// A control port negotiates <c>application/control</c>, so linking one to a media port fails
    /// negotiation with EINVAL rather than being refused up front. Filter on this before offering a
    /// port as a link endpoint.
    /// <para>
    /// Adapters set <c>port.control</c> and keep the direction as in or out; other nodes say <c>control</c> or
    /// <c>notify</c> as their direction. Either counts.
    /// </para>
    /// </remarks>
    public bool IsControl =>
        Properties.Flag(PipeWireKeys.PortControl)
        || Properties.Text(PipeWireKeys.PortDirection) is "control" or "notify";

    /// <summary>True when the port belongs to physical hardware (<c>port.physical</c>).</summary>
    public bool IsPhysical => Properties.Flag(PipeWireKeys.PortPhysical);

    /// <summary>True when the port consumes the data it receives (<c>port.terminal</c>).</summary>
    public bool IsTerminal => Properties.Flag(PipeWireKeys.PortTerminal);

    /// <summary>The internal buffer format of a DSP port (<c>format.dsp</c>), e.g. "32 bit float mono audio".</summary>
    public string? DspFormat => Properties.Text(PipeWireKeys.FormatDsp);

    /// <summary>Which channel this port carries (<c>audio.channel</c>), or null when it does not say.</summary>
    public SpaAudioChannel? AudioChannel =>
        Properties.Text(PipeWireKeys.AudioChannel) is { } name
            ? SpaAudioChannelNames.Parse(name)
            : null;

    /// <summary>An alternative name the port answers to (<c>port.alias</c>).</summary>
    public string? Alias => Properties.Text(PipeWireKeys.PortAlias);

    /// <summary>
    /// The group this port belongs to (<c>port.group</c>), which is how a multi-channel stream's
    /// ports are told apart from an unrelated one on the same node.
    /// </summary>
    public string? Group => Properties.Text(PipeWireKeys.PortGroup);

    /// <summary>The port's stable path (<c>object.path</c>).</summary>
    public string? ObjectPath => Properties.Text(PipeWireKeys.ObjectPath);

    /// <summary>Whether this port carries media into its node.</summary>
    /// <remarks>
    /// Control ports do not count: an adapter's control port reports <c>port.direction=in</c> like any other input,
    /// but negotiates <c>application/control</c>, so linking media to it fails.
    /// </remarks>
    public bool IsDataInput => Direction is SpaDirection.Input && !IsControl;

    /// <summary>Whether this port carries media out of its node. Control ports do not count.</summary>
    public bool IsDataOutput => Direction is SpaDirection.Output && !IsControl;
}
