using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>An object in the PipeWire graph, as the daemon described it.</summary>
/// <remarks>Immutable: when the daemon tells more about an object, the graph holds a new record of it.</remarks>
[SupportedOSPlatform("linux")]
public abstract record PipeWireObject
{
    private protected PipeWireObject(
        uint id,
        PipeWirePermissions permissions,
        uint interfaceVersion,
        PipeWireProperties properties
    )
    {
        Id = id;
        Permissions = permissions;
        InterfaceVersion = interfaceVersion;
        Properties = properties;
    }

    /// <summary>The id of the object, unique among the live ones.</summary>
    /// <remarks>
    /// The daemon gives out the lowest free id, so one seen twice may be two unrelated objects. <see cref="Serial"/>
    /// tells them apart.
    /// </remarks>
    public uint Id { get; }

    /// <summary>What this client is permitted to do with the object.</summary>
    public PipeWirePermissions Permissions { get; }

    /// <summary>The version of its interface the daemon announced, which decides what methods and events it has.</summary>
    public uint InterfaceVersion { get; }

    /// <summary>Every property the daemon sent, those without a member of their own included.</summary>
    public PipeWireProperties Properties { get; internal init; }

    /// <summary>The daemon's serial for this object, which is never reused. Null when the daemon sent none.</summary>
    public ulong? Serial => Properties.Serial;

    /// <summary>Whether this client holds <see cref="PipeWirePermissions.Execute"/> on the object.</summary>
    /// <remarks>
    /// For showing somebody what they may do. A call can still be refused: changing an object also needs
    /// <see cref="PipeWirePermissions.Write"/>, and permissions change at any time. Handle
    /// <see cref="PipeWireException.IsPermissionDenied"/> on the call.
    /// </remarks>
    public bool CanInvokeMethods => Permissions.HasFlag(PipeWirePermissions.Execute);

    /// <summary>Whether a graph still holds this object, and not another one that was given its id.</summary>
    /// <param name="graph">The graph to look in.</param>
    /// <remarks>Without serials on both sides it compares what kind of object holds the id.</remarks>
    public bool IsStillIn(PipeWireGraphSnapshot graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        return graph.GetObject(Id) is { } current
            && (
                Serial is { } mine && current.Serial is { } theirs
                    ? mine == theirs
                    : GetType() == current.GetType()
            );
    }

    /// <summary>Reads an object the daemon announced.</summary>
    /// <returns>The object, or null when this library does not know its interface.</returns>
    /// <exception cref="FormatException">A property the object cannot exist without is missing or unreadable.</exception>
    internal static PipeWireObject? Create(
        ReadOnlySpan<byte> interfaceType,
        uint id,
        PipeWirePermissions permissions,
        uint version,
        PipeWireProperties properties
    )
    {
        if (interfaceType.SequenceEqual(NativeConstants.PW_TYPE_INTERFACE_Node))
            return new PipeWireNode(id, permissions, version, properties);
        if (interfaceType.SequenceEqual(NativeConstants.PW_TYPE_INTERFACE_Port))
            return new PipeWirePort(id, permissions, version, properties);
        if (interfaceType.SequenceEqual(NativeConstants.PW_TYPE_INTERFACE_Link))
            return new PipeWireLink(id, permissions, version, properties);
        if (interfaceType.SequenceEqual(NativeConstants.PW_TYPE_INTERFACE_Device))
            return new PipeWireDevice(id, permissions, version, properties);
        if (interfaceType.SequenceEqual(NativeConstants.PW_TYPE_INTERFACE_Client))
            return new PipeWireClient(id, permissions, version, properties);
        if (interfaceType.SequenceEqual(NativeConstants.PW_TYPE_INTERFACE_Factory))
            return new PipeWireFactory(id, permissions, version, properties);
        if (interfaceType.SequenceEqual(NativeConstants.PW_TYPE_INTERFACE_Module))
            return new PipeWireModule(id, permissions, version, properties);
        if (interfaceType.SequenceEqual(NativeConstants.PW_TYPE_INTERFACE_Metadata))
            return new PipeWireMetadata(id, permissions, version, properties);
        if (interfaceType.SequenceEqual(NativeConstants.PW_TYPE_INTERFACE_Core))
            return new PipeWireCore(id, permissions, version, properties);
        if (interfaceType.SequenceEqual(NativeConstants.PW_TYPE_INTERFACE_Profiler))
            return new PipeWireProfiler(id, permissions, version, properties);
        if (interfaceType.SequenceEqual(NativeConstants.PW_TYPE_INTERFACE_SecurityContext))
            return new PipeWireSecurityContext(id, permissions, version, properties);
        return null;
    }

    /// <summary>The same object with other properties.</summary>
    /// <exception cref="FormatException">A property the object cannot exist without is missing or unreadable.</exception>
    internal virtual PipeWireObject WithProperties(PipeWireProperties properties) =>
        this with
        {
            Properties = properties,
        };
}
