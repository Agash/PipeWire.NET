namespace PipeWire.NET.Graph;

/// <summary>A filter went from one state to another.</summary>
/// <param name="Previous">The state before.</param>
/// <param name="Current">The state now.</param>
/// <param name="Error">What the daemon says went wrong, for the error state; null otherwise.</param>
public readonly record struct PipeWireFilterStateChange(
    PipeWireFilterState Previous,
    PipeWireFilterState Current,
    string? Error
);
