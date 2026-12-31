using System.Collections.Immutable;
using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>The DRM format modifiers one device can use for one pixel format.</summary>
/// <remarks>
/// Modifiers are per format as well as per device: a tiling layout a GPU imports as BGRA it may not
/// import as NV12, whose planes it samples as separate single- and two-channel images.
/// </remarks>
/// <param name="Format">The pixel format.</param>
/// <param name="Modifiers">Its modifiers, in priority order.</param>
[SupportedOSPlatform("linux")]
public readonly record struct DmaBufFormatModifiers(
    PixelFormat Format,
    ImmutableArray<ulong> Modifiers
);
