using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>
/// A security context: a restricted way for a sandboxed application to connect.
/// </summary>
/// <remarks>
/// Created by a sandbox manager, not by ordinary clients. Its presence says the daemon can hand
/// out restricted sockets, which is how a Flatpak gets a connection with fewer permissions than
/// the user running it.
/// </remarks>
[SupportedOSPlatform("linux")]
public sealed record PipeWireSecurityContext : PipeWireObject
{
    internal PipeWireSecurityContext(
        uint id,
        PipeWirePermissions permissions,
        uint interfaceVersion,
        PipeWireProperties properties
    )
        : base(id, permissions, interfaceVersion, properties) { }
}
