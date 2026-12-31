using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>
/// A module loaded into the daemon.
/// </summary>
/// <remarks>
/// Introspection only. Modules are what provide factories and protocols, so this answers "why is
/// that factory here" and little else.
/// </remarks>
[SupportedOSPlatform("linux")]
public sealed record PipeWireModule : PipeWireObject
{
    internal PipeWireModule(
        uint id,
        PipeWirePermissions permissions,
        uint interfaceVersion,
        PipeWireProperties properties
    )
        : base(id, permissions, interfaceVersion, properties) { }

    /// <summary>The library name, such as <c>libpipewire-module-protocol-native</c>.</summary>
    public string? Name => Properties.Text(PipeWireKeys.ModuleName);

    /// <summary>What the module says it does.</summary>
    public string? Description => Properties.Text(PipeWireKeys.ModuleDescription);

    /// <summary>Who wrote it.</summary>
    public string? Author => Properties.Text(PipeWireKeys.ModuleAuthor);

    /// <summary>The version it reports, which need not match the daemon.</summary>
    public string? Version => Properties.Text(PipeWireKeys.ModuleVersion);

    /// <summary>The file the daemon loaded it from; null until <see cref="PipeWireRegistry.ReadDetailsAsync"/>.</summary>
    public string? FileName { get; internal init; }

    /// <summary>What it was loaded with; null until <see cref="PipeWireRegistry.ReadDetailsAsync"/>, and when it took nothing.</summary>
    public string? Arguments { get; internal init; }
}
