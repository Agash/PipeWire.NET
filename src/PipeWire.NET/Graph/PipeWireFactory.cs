using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>
/// A factory: something the daemon can create objects with.
/// </summary>
/// <remarks>
/// Creating a node or a link names a factory as a string, and this is how to discover which names
/// the daemon being talked to actually has rather than assuming the usual ones are present.
/// </remarks>
[SupportedOSPlatform("linux")]
public sealed record PipeWireFactory : PipeWireObject
{
    internal PipeWireFactory(
        uint id,
        PipeWirePermissions permissions,
        uint interfaceVersion,
        PipeWireProperties properties
    )
        : base(id, permissions, interfaceVersion, properties) { }

    /// <summary>The name to pass when creating an object, such as <c>adapter</c> or <c>link-factory</c>.</summary>
    public string? Name => Properties.Text(PipeWireKeys.FactoryName);

    /// <summary>The interface it produces, such as <c>PipeWire:Interface:Node</c>.</summary>
    public string? TypeName => Properties.Text(PipeWireKeys.FactoryTypeName);

    /// <summary>The version of that interface it produces.</summary>
    public uint? TypeVersion => Properties.Id(PipeWireKeys.FactoryTypeVersion);

    /// <summary>The module that registered it, where the daemon said.</summary>
    public uint? ModuleId => Properties.Id(PipeWireKeys.ModuleId);
}
