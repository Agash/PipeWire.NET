using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>
/// What a stream connects to: a node by id, an object by name (<c>target.object</c>), or, by default, the
/// node the session manager picks.
/// </summary>
/// <param name="NodeId">The node's global id; null for none in particular.</param>
/// <param name="ObjectName">The target object's name or serial; null for none.</param>
public readonly record struct PipeWireTarget(uint? NodeId, string? ObjectName)
{
    /// <summary>Gets the node the session manager picks.</summary>
    public static PipeWireTarget Any => default;

    internal uint NativeId => NodeId ?? NativeConstants.PW_ID_ANY;

    /// <summary>A node from the graph.</summary>
    /// <param name="node">The node.</param>
    /// <returns>The target.</returns>
    [SupportedOSPlatform("linux")]
    public static PipeWireTarget Node(PipeWireNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return new(node.Id, ObjectName: null);
    }

    /// <summary>A node by its global id.</summary>
    /// <param name="nodeId">The id.</param>
    /// <returns>The target.</returns>
    public static PipeWireTarget Id(uint nodeId) => new(nodeId, ObjectName: null);

    /// <summary>An object by name or serial, which the session manager resolves.</summary>
    /// <param name="objectName">The name or serial.</param>
    /// <returns>The target.</returns>
    public static PipeWireTarget Named(string objectName)
    {
        ArgumentException.ThrowIfNullOrEmpty(objectName);
        return new(NodeId: null, objectName);
    }
}
