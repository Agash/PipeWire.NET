#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
namespace PipeWire.NET.Graph;

/// <summary>The size and rate of the frames that the graph runs.</summary>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
/// <param name="RateNumerator">The numerator of the frame rate.</param>
/// <param name="RateDenominator">The denominator of the frame rate.</param>
public readonly record struct PipeWireVideoGeometry(
    int Width,
    int Height,
    uint RateNumerator,
    uint RateDenominator
)
{
    // SAFETY: the area is read in the cycle it is for.

    /// <summary>Reads the geometry out of the memory the graph updates.</summary>
    /// <param name="size">The memory.</param>
    /// <returns>The geometry, null when the graph runs no video.</returns>
    /// <safety>The area can be read for the length of the call.</safety>
    internal static unsafe PipeWireVideoGeometry? From(spa_io_video_size* size)
    {
        unsafe
        {
            spa_rectangle frame = size->size;
            return
                (size->flags & (uint)SpaIoVideoSizeFlags.Valid) == 0
                || frame.width is 0 or > int.MaxValue
                || frame.height is 0 or > int.MaxValue
                ? null
                : new PipeWireVideoGeometry(
                    (int)frame.width,
                    (int)frame.height,
                    size->framerate.num,
                    size->framerate.denom
                );
        }
    }
}
