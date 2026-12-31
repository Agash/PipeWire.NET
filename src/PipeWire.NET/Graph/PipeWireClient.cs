using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>
/// A connection to the daemon: another application, or this one.
/// </summary>
/// <remarks>
/// <para>
/// What answers "which program owns this stream". A node created by an application carries that
/// client id, so a mixer resolves the name to show beside a stream through here rather than by
/// guessing from the node name.
/// </para>
/// <para>
/// The security fields come from the socket credentials the daemon read at connect time, not from
/// anything the client said about itself - so they can be trusted in a way
/// <see cref="ApplicationName"/> cannot.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
public sealed record PipeWireClient : PipeWireObject
{
    internal PipeWireClient(
        uint id,
        PipeWirePermissions permissions,
        uint interfaceVersion,
        PipeWireProperties properties
    )
        : base(id, permissions, interfaceVersion, properties) { }

    /// <summary>Which socket the client connected on (<c>pipewire.sec.socket</c>).</summary>
    public string? SecuritySocket => Properties.Text(PipeWireKeys.SecSocket);

    /// <summary>The client's security label (<c>pipewire.sec.label</c>), set by the protocol.</summary>
    public string? SecurityLabel => Properties.Text(PipeWireKeys.SecLabel);

    /// <summary>
    /// The sandboxed application's id (<c>pipewire.sec.app-id</c>), set for a client that reached
    /// the daemon through a security context.
    /// </summary>
    /// <remarks>
    /// Present for a Flatpak or portal peer and null for an ordinary one, so it is what tells a
    /// sandboxed client from an unconfined one.
    /// </remarks>
    public string? SecurityAppId => Properties.Text(PipeWireKeys.SecAppId);

    /// <summary>The sandbox instance the client belongs to (<c>pipewire.sec.instance-id</c>).</summary>
    public string? SecurityInstanceId => Properties.Text(PipeWireKeys.SecInstanceId);

    /// <summary>What the application calls itself. Self-reported, so not an identity to trust.</summary>
    public string? ApplicationName => Properties.Text(PipeWireKeys.AppName);

    /// <summary>The process id the daemon read from the socket.</summary>
    public int? ProcessId => Properties.Int(PipeWireKeys.SecPid);

    /// <summary>The user id the daemon read from the socket.</summary>
    public uint? UserId => Properties.Id(PipeWireKeys.SecUid);

    /// <summary>The group id the daemon read from the socket.</summary>
    public uint? GroupId => Properties.Id(PipeWireKeys.SecGid);

    /// <summary>How it connected, such as <c>portal</c> or <c>flatpak</c>. Decides what it may see.</summary>
    public string? Access => Properties.Text(PipeWireKeys.Access);

    /// <summary>The protocol it speaks, normally <c>protocol-native</c>.</summary>
    public string? Protocol => Properties.Text(PipeWireKeys.Protocol);

    /// <summary>The module serving the connection, where the daemon said.</summary>
    public uint? ModuleId => Properties.Id(PipeWireKeys.ModuleId);
}
