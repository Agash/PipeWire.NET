using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>Gives a <see cref="PipeWireVideoOutput"/> the DMA-BUFs its frames are rendered into.</summary>
/// <remarks>Both methods are called on the loop thread.</remarks>
[SupportedOSPlatform("linux")]
public interface IDmaBufAllocator
{
    /// <summary>
    /// Gets a value indicating whether every <see cref="DmaBufAllocation"/> brings timelines of its own, so explicit sync works without a render
    /// node the library could create them on.
    /// </summary>
    bool ProvidesTimelines => false;

    /// <summary>Allocates the memory behind one buffer of the pool, once a format is agreed on.</summary>
    /// <remarks>
    /// The consumer decides how many buffers the pool has, between 2 and 16. Give every one memory: PipeWire drops the
    /// whole pool when one has none, and the stream does not start.
    /// </remarks>
    /// <param name="request">What to allocate.</param>
    /// <returns>The memory, or null when there is none.</returns>
    DmaBufAllocation? Allocate(in DmaBufRequest request);

    /// <summary>The buffer has left the pool and its memory can go. Called once for each allocation.</summary>
    /// <param name="bufferIndex">The buffer. Its index can be used again afterwards.</param>
    void Release(int bufferIndex);
}
