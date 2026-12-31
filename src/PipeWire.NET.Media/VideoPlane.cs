using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PipeWire.NET.Media;

/// <summary>A plane of a picture in shared memory, as a GPU imports it.</summary>
/// <remarks>
/// A packed format such as BGRA has one plane, NV12 has two, and a modifier with compression data adds more. They can share
/// a descriptor.
/// </remarks>
/// <param name="Fd">
/// The file descriptor of the memory. In a <see cref="VideoFrame"/> it belongs to the frame: give an importer that closes
/// what it gets, as Vulkan does, a copy of it (<see cref="DuplicateFd"/>). In a <see cref="DmaBufAllocation"/> it stays the
/// application's.
/// </param>
/// <param name="Offset">
/// Where the plane starts in the memory, in bytes. Not at the start of a page in general: <c>mmap</c> wants it rounded down.
/// </param>
/// <param name="Stride">The bytes per row.</param>
/// <param name="Size">The size in bytes, 0 when unknown.</param>
[StructLayout(LayoutKind.Auto)]
public readonly record struct VideoPlane(int Fd, uint Offset, int Stride, uint Size)
{
    /// <summary>Duplicates the file descriptor.</summary>
    /// <returns>The copy, which the caller closes.</returns>
    /// <exception cref="IOException">The process has no file descriptors left.</exception>
    public SafeFileHandle DuplicateFd() => Descriptors.Duplicate(Fd);
}
