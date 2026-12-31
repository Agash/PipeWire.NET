using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Interop;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>Graph objects as the registry reads them off an announcement of the daemon.</summary>
[SupportedOSPlatform("linux")]
internal static class Announced
{
    internal static PipeWireProperties Properties(params (string Key, string? Value)[] pairs)
    {
        using var native = new NativeDict(pairs);
        unsafe
        {
            fixed (spa_dict* dict = &native.Dict)
            {
                return PipeWireProperties.From(dict);
            }
        }
    }

    internal static PipeWireNode Node(uint id, params (string Key, string? Value)[] properties) =>
        new(id, PipeWirePermissions.Read, 3, Properties(properties));

    internal static PipeWirePort Port(uint id, params (string Key, string? Value)[] properties) =>
        new(id, PipeWirePermissions.Read, 3, Properties(properties));

    internal static PipeWirePort Port(
        uint id,
        uint nodeId,
        SpaDirection direction,
        bool control = false
    ) =>
        Port(
            id,
            ("node.id", Text(nodeId)),
            ("port.direction", direction == SpaDirection.Input ? "in" : "out"),
            ("port.name", $"p{id}"),
            ("port.control", control ? "true" : "false")
        );

    internal static PipeWireLink Link(uint id, params (string Key, string? Value)[] properties) =>
        new(id, PipeWirePermissions.Read, 3, Properties(properties));

    internal static PipeWireLink Link(
        uint id,
        uint outputNode,
        uint outputPort,
        uint inputNode,
        uint inputPort
    ) =>
        Link(
            id,
            ("link.output.node", Text(outputNode)),
            ("link.output.port", Text(outputPort)),
            ("link.input.node", Text(inputNode)),
            ("link.input.port", Text(inputPort))
        );

    internal static PipeWireDevice Device(
        uint id,
        params (string Key, string? Value)[] properties
    ) => new(id, PipeWirePermissions.None, 3, Properties(properties));

    internal static PipeWireClient Client(
        uint id,
        params (string Key, string? Value)[] properties
    ) => new(id, PipeWirePermissions.None, 3, Properties(properties));

    internal static PipeWireMetadata Metadata(
        uint id,
        params (string Key, string? Value)[] properties
    ) => new(id, PipeWirePermissions.Read, 3, Properties(properties));

    internal static PipeWireModule Module(
        uint id,
        params (string Key, string? Value)[] properties
    ) => new(id, PipeWirePermissions.Read, 3, Properties(properties));

    private static string Text(uint id) => id.ToString(CultureInfo.InvariantCulture);
}
