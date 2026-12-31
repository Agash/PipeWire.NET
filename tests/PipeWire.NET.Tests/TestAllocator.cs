using PipeWire.NET.Media;

namespace PipeWire.NET.Tests;

/// <summary>An allocator that does what a test says.</summary>
/// <param name="allocate">Answers each request.</param>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
internal sealed class TestAllocator(Func<DmaBufRequest, DmaBufAllocation?> allocate)
    : IDmaBufAllocator
{
    public bool ProvidesTimelines { get; init; }

    /// <summary>Gets or sets what is told of every buffer that is released.</summary>
    public Action<int>? Released { get; set; }

    public DmaBufAllocation? Allocate(in DmaBufRequest request) => allocate(request);

    public void Release(int bufferIndex) => Released?.Invoke(bufferIndex);
}
