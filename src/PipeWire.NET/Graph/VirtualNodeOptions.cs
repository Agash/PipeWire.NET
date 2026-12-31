using System.Collections.Immutable;

namespace PipeWire.NET.Graph;

/// <summary>What a virtual sink or source is like, beyond its description.</summary>
/// <seealso cref="PipeWireRegistry.CreateVirtualSinkAsync"/>
/// <seealso cref="PipeWireRegistry.CreateVirtualSourceAsync"/>
public sealed record VirtualNodeOptions
{
    /// <summary>The <c>node.name</c>, by which other programs find the node. A random one by default.</summary>
    public string? Name { get; init; }

    /// <summary>The channels, one port each and named after it: left and right by default.</summary>
    public ImmutableArray<SpaAudioChannel> Channels { get; init; } =
    [SpaAudioChannel.FrontLeft, SpaAudioChannel.FrontRight];

    /// <summary>Gets a value indicating whether the node stays when this client disconnects (<c>object.linger</c>).</summary>
    /// <remarks>
    /// For a routing that outlives the app. Only <see cref="PipeWireRegistry.DestroyAsync(uint, CancellationToken)"/>
    /// removes such a node, and <see cref="PipeWireRegistry.LingeringIds"/> lists those that are left.
    /// </remarks>
    public bool Lingers { get; init; }

    /// <summary>Gets a value indicating whether the session manager restores the volume a node of this name had.</summary>
    /// <remarks>
    /// True by default, and it covers mute and the channel volumes too. WirePlumber writes them some time after the node
    /// appears, over what the application may have set by then: turn it off for a node whose volume you set.
    /// </remarks>
    public bool RestoresVolume { get; init; } = true;

    /// <summary>
    /// The name or <see cref="PipeWireObject.Serial"/> of the node the session manager is asked to link this one to
    /// (<c>target.object</c>).
    /// </summary>
    /// <remarks>
    /// A request the session manager may refuse. <see cref="PipeWireRegistry.CreateLinkAsync"/> links in any case. A name
    /// is used again when its device comes back, a serial never.
    /// </remarks>
    public string? Target { get; init; }

    /// <summary>
    /// Whether the session manager links the node by itself (<c>node.autoconnect</c>), or null to leave that to it.
    /// </summary>
    /// <remarks>Set it to false for a node you link yourself.</remarks>
    public bool? AutoConnect { get; init; }

    /// <summary>
    /// Gets a value indicating whether the daemon destroys the node when its <see cref="Target"/> goes, where it would
    /// be linked to another one otherwise (<c>node.dont-reconnect</c>).
    /// </summary>
    public bool EndsWithTarget { get; init; }

    /// <summary>More properties of the node. They win over the other options.</summary>
    /// <remarks>
    /// PipeWire documents them, and adds some with every release: <c>node.nick</c>, <c>node.group</c>,
    /// <c>priority.driver</c>, or <c>media.class</c> for another kind of audio node.
    /// </remarks>
    public IReadOnlyDictionary<string, string> Properties { get; init; } =
        ImmutableDictionary<string, string>.Empty;

    private static string NameOf(SpaAudioChannel channel) =>
        SpaAudioChannelNames.NameOf(channel)
        ?? throw new ArgumentException($"No port can be named after {channel}.", nameof(Channels));

    /// <summary>All of it as the properties the daemon takes.</summary>
    internal ImmutableDictionary<string, string> ToProperties(string description, string mediaClass)
    {
        ArgumentException.ThrowIfNullOrEmpty(description);
        if (Name is "")
            throw new ArgumentException("A node cannot have an empty name.", nameof(Name));
        if (Channels.IsDefaultOrEmpty)
            throw new ArgumentException("A node needs a channel.", nameof(Channels));

        var properties = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        properties[PipeWireKeys.FactoryName] = PipeWireValues.NullAudioSink;
        properties[PipeWireKeys.NodeName] = Name ?? Guid.NewGuid().ToString();
        properties[PipeWireKeys.NodeDescription] = description;
        properties[PipeWireKeys.MediaClass] = mediaClass;
        properties[PipeWireKeys.AudioPosition] = $"[ {string.Join(' ', Channels.Select(NameOf))} ]";
        if (Lingers)
            properties[PipeWireKeys.ObjectLinger] = PipeWireValues.True;
        if (!RestoresVolume)
            properties["state.restore-props"] = PipeWireValues.False;
        if (Target is not null)
            properties[PipeWireKeys.TargetObject] = Target;
        if (AutoConnect is { } connect)
        {
            properties[PipeWireKeys.NodeAutoconnect] = connect
                ? PipeWireValues.True
                : PipeWireValues.False;
        }

        if (EndsWithTarget)
            properties[PipeWireKeys.NodeDontReconnect] = PipeWireValues.True;

        return properties.With(Properties, reserved: [PipeWireKeys.FactoryName]);
    }
}
