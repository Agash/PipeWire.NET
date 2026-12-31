using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>
/// A link in the local PipeWire graph: a connection between two <see cref="PipeWirePort"/>s.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed record PipeWireLink : PipeWireObject
{
    internal PipeWireLink(
        uint id,
        PipeWirePermissions permissions,
        uint interfaceVersion,
        PipeWireProperties properties
    )
        : base(id, permissions, interfaceVersion, properties)
    {
        InputNodeId = properties.RequiredId(PipeWireKeys.LinkInputNode);
        InputPortId = properties.RequiredId(PipeWireKeys.LinkInputPort);
        OutputNodeId = properties.RequiredId(PipeWireKeys.LinkOutputNode);
        OutputPortId = properties.RequiredId(PipeWireKeys.LinkOutputPort);
    }

    internal override PipeWireLink WithProperties(PipeWireProperties properties) =>
        new(Id, Permissions, InterfaceVersion, properties);

    /// <summary>
    /// True when the link does not by itself keep its nodes running (<c>link.passive</c>).
    /// </summary>
    /// <remarks>
    /// A passive link carries data when something else already drives the graph, and does not
    /// count as a reason to start it. Monitor and metering links are made this way.
    /// </remarks>
    public bool IsPassive => Properties.Flag(PipeWireKeys.LinkPassive);

    /// <summary>The factory that made this link.</summary>
    public uint? FactoryId => Properties.Id(PipeWireKeys.FactoryId);

    /// <summary>The client that asked for this link.</summary>
    public uint? ClientId => Properties.Id(PipeWireKeys.ClientId);

    /// <summary>The global id of the node this link feeds into.</summary>
    public uint InputNodeId { get; }

    /// <summary>The global id of the port this link feeds into.</summary>
    public uint InputPortId { get; }

    /// <summary>The global id of the node this link starts from.</summary>
    public uint OutputNodeId { get; }

    /// <summary>The global id of the port this link starts from.</summary>
    public uint OutputPortId { get; }
}
