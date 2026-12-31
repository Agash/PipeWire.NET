using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>
/// The daemon core itself, always global id 0.
/// </summary>
/// <remarks>
/// Always present, and the object every other one hangs off. Carries the daemon name and version,
/// which is what to check before using anything version-gated.
/// </remarks>
[SupportedOSPlatform("linux")]
public sealed record PipeWireCore : PipeWireObject
{
    internal PipeWireCore(
        uint id,
        PipeWirePermissions permissions,
        uint interfaceVersion,
        PipeWireProperties properties
    )
        : base(id, permissions, interfaceVersion, properties) { }

    /// <summary>The daemon instance name, such as <c>pipewire-0</c>.</summary>
    public string? Name => Properties.Text(PipeWireKeys.CoreName);

    /// <summary>The daemon version string.</summary>
    public string? Version => Properties.Text(PipeWireKeys.CoreVersion);

    /// <summary>The host the daemon runs on.</summary>
    public string? HostName => Properties.Text(PipeWireKeys.AppProcessHost);

    /// <summary>The user it runs as.</summary>
    public string? UserName => Properties.Text(PipeWireKeys.AppProcessUser);
}
