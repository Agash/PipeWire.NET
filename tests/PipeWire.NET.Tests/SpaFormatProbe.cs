#pragma warning disable CA1308 // The names compared are lower case.
using System.Runtime.Versioning;
using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>Exposes the size calculation so a test can check a real frame against it.</summary>
[SupportedOSPlatform("linux")]
internal static class SpaFormatProbe
{
    internal static int ImageSize(PixelFormat fmt, int width, int height) =>
        ImageLayout.VideoImageSize(fmt, width, height);

    internal static int BlockSize(PixelFormat fmt, int width, int height) =>
        ImageLayout.VideoBlockSize(fmt, width, height);
}
