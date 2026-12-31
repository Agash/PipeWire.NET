namespace PipeWire.NET.Media;

/// <summary>A buffer that is ready to be written: a shared one, or memory.</summary>
/// <param name="Format">What it holds.</param>
internal readonly record struct OutputPicture(VideoFormatInfo Format)
{
    // SAFETY: the address and the length are those of the buffer that is open for this picture.

    /// <summary>Gets or initializes the shared buffer, or null for memory.</summary>
    internal SharedOutputBuffer? Shared { get; init; }

    /// <summary>Gets or initializes a value indicating whether the consumer takes explicit sync for it.</summary>
    internal bool IsSynced { get; init; }

    /// <summary>Gets or initializes the points of the frame, when nothing newer is stamped until it is published.</summary>
    internal SyncPoints Points { get; init; }

    /// <summary>Gets or initializes where the memory is.</summary>
    internal nint Address { get; init; }

    /// <summary>Gets or initializes how long the picture is, in bytes.</summary>
    internal int Length { get; init; }

    /// <summary>Gets or initializes the same up to the end of its last page, where the buffer goes that far.</summary>
    internal int PagedLength { get; init; }

    /// <summary>Gets or initializes the bytes per row of the first plane.</summary>
    internal int Stride { get; init; }

    /// <summary>The memory from the first pixel on.</summary>
    /// <param name="length">How much of it.</param>
    /// <returns>The memory, valid while the buffer is out.</returns>
    internal Span<byte> Memory(int length)
    {
        unsafe
        {
            return new Span<byte>((void*)Address, length);
        }
    }
}
