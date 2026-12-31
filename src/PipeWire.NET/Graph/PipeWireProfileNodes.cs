using System.Collections.Immutable;

namespace PipeWire.NET.Graph;

/// <summary>The nodes of one media class a profile puts into the graph.</summary>
/// <param name="MediaClass">Their <c>media.class</c>, such as <c>Audio/Sink</c>.</param>
/// <param name="Count">How many there are.</param>
/// <param name="Devices">The card's device each of them belongs to (<c>card.profile.device</c>).</param>
public sealed record PipeWireProfileNodes(string MediaClass, int Count, ImmutableArray<int> Devices)
{
    /// <summary>Whether two records say the same.</summary>
    /// <param name="other">The other record.</param>
    /// <returns><see langword="true"/> when every member is equal, the devices one by one.</returns>
    public bool Equals(PipeWireProfileNodes? other) =>
        other is not null
        && string.Equals(MediaClass, other.MediaClass, StringComparison.Ordinal)
        && Count == other.Count
        && Devices.AsSpan().SequenceEqual(other.Devices.AsSpan());

    /// <inheritdoc/>
    public override int GetHashCode() =>
        HashCode.Combine(MediaClass, Count, Devices.IsDefault ? 0 : Devices.Length);
}
