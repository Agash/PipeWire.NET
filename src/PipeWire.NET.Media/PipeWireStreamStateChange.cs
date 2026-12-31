namespace PipeWire.NET.Media;

/// <summary>A stream went from one state to another.</summary>
/// <param name="Previous">The state before.</param>
/// <param name="Current">The state now.</param>
/// <param name="Error">What the daemon says went wrong, for the error state; null otherwise.</param>
public readonly record struct PipeWireStreamStateChange(
    PipeWireStreamState Previous,
    PipeWireStreamState Current,
    string? Error
);
