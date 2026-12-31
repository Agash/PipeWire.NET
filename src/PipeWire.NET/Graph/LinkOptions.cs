using System.Collections.Immutable;
using System.Globalization;

namespace PipeWire.NET.Graph;

/// <summary>What a link is like, beyond the ports it connects.</summary>
/// <seealso cref="PipeWireRegistry.CreateLinkAsync"/>
public sealed record LinkOptions
{
    /// <summary>Gets a value indicating whether the link stays when this client disconnects (<c>object.linger</c>).</summary>
    /// <remarks>
    /// For a patchbay, whose routing outlives the app. Only
    /// <see cref="PipeWireRegistry.DestroyAsync(uint, CancellationToken)"/> removes such a link, and
    /// <see cref="PipeWireRegistry.LingeringIds"/> lists those that are left.
    /// </remarks>
    public bool Lingers { get; init; }

    /// <summary>
    /// Gets a value indicating whether the link alone does not keep its nodes running (<c>link.passive</c>).
    /// </summary>
    /// <remarks>
    /// The daemon drops this without an error unless its link factory was loaded with <c>allow.link.passive</c>, which is
    /// off by default. The <see cref="PipeWireObject.Properties"/> of the new link tell.
    /// </remarks>
    public bool IsPassive { get; init; }

    /// <summary>More properties of the link. They win over the other options.</summary>
    public IReadOnlyDictionary<string, string> Properties { get; init; } =
        ImmutableDictionary<string, string>.Empty;

    /// <summary>All of it as the properties the daemon takes.</summary>
    internal ImmutableDictionary<string, string> ToProperties(
        PipeWirePort output,
        PipeWirePort input
    )
    {
        var properties = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        properties[PipeWireKeys.LinkOutputNode] = Text(output.NodeId);
        properties[PipeWireKeys.LinkOutputPort] = Text(output.Id);
        properties[PipeWireKeys.LinkInputNode] = Text(input.NodeId);
        properties[PipeWireKeys.LinkInputPort] = Text(input.Id);
        if (Lingers)
            properties[PipeWireKeys.ObjectLinger] = PipeWireValues.True;
        if (IsPassive)
            properties[PipeWireKeys.LinkPassive] = PipeWireValues.True;

        return properties.With(
            Properties,
            reserved:
            [
                PipeWireKeys.FactoryName,
                PipeWireKeys.LinkOutputNode,
                PipeWireKeys.LinkOutputPort,
                PipeWireKeys.LinkInputNode,
                PipeWireKeys.LinkInputPort,
            ]
        );
    }

    private static string Text(uint id) => id.ToString(CultureInfo.InvariantCulture);
}
