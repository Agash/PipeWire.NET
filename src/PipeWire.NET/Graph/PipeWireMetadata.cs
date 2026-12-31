using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>
/// A metadata store: a named bag of settings shared between clients.
/// </summary>
/// <remarks>
/// <para>
/// This is the store, not its contents. The <c>"default"</c> store is where the system default sink
/// and source live, and <c>settings</c> holds the graph clock settings.
/// </para>
/// <para>
/// Reading or writing entries needs the metadata interface bound to this id; the registry reports
/// only that the store exists and what it is called.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
public sealed record PipeWireMetadata : PipeWireObject
{
    internal PipeWireMetadata(
        uint id,
        PipeWirePermissions permissions,
        uint interfaceVersion,
        PipeWireProperties properties
    )
        : base(id, permissions, interfaceVersion, properties) { }

    /// <summary>The client that owns this store.</summary>
    public uint? ClientId => Properties.Id(PipeWireKeys.ClientId);

    /// <summary>The factory that made this store.</summary>
    public uint? FactoryId => Properties.Id(PipeWireKeys.FactoryId);

    /// <summary>The module that provides this store.</summary>
    public uint? ModuleId => Properties.Id(PipeWireKeys.ModuleId);

    /// <summary>Which store this is, such as <c>"default"</c> or <c>settings</c>.</summary>
    public string? Name => Properties.Text(PipeWireKeys.MetadataName);
}
