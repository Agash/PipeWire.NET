namespace PipeWire.NET.Media;

/// <summary>What an <see cref="IDmaBufAllocator"/> is asked for.</summary>
/// <param name="BufferIndex">The buffer of the pool. It keeps its index until it is released.</param>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
/// <param name="Format">The pixel format.</param>
/// <param name="Modifier">The DRM format modifier.</param>
/// <param name="Device">
/// The device to allocate on, or null when none was negotiated: then on the one that would be used without negotiation,
/// which is the first one offered.
/// </param>
public readonly record struct DmaBufRequest(
    int BufferIndex,
    int Width,
    int Height,
    PixelFormat Format,
    ulong Modifier,
    DrmDevice? Device
);
