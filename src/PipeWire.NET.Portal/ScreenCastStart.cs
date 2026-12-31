using System.Collections.Immutable;

namespace PipeWire.NET.Portal;

/// <summary>A screen cast session's streams.</summary>
/// <param name="Streams">The streams, one per source the user picked.</param>
/// <param name="RestoreToken">The token that restores the choice next time; null when not remembered.</param>
internal readonly record struct ScreenCastStart(
    ImmutableArray<ScreenCastStream> Streams,
    string? RestoreToken
);
