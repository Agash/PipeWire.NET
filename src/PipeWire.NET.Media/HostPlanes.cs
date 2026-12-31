#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>The planes of a mapped frame, whether its producer gave each a block of its own or put all of them in one.</summary>
[SupportedOSPlatform("linux")]
internal readonly ref struct HostPlanes
{
    // SAFETY: the buffer is the stream's for the length of the cycle, and a block's content is checked against its
    // size before it becomes a span.

    /// <summary>Gets or initializes the first plane; empty when the buffer is not mapped.</summary>
    internal ReadOnlySpan<byte> Pixels { get; init; }

    /// <summary>Gets or initializes the bytes per row of the first plane.</summary>
    internal int Stride { get; init; }

    /// <summary>Gets or initializes the second plane, or nothing.</summary>
    internal ReadOnlySpan<byte> Second { get; init; }

    /// <summary>Gets or initializes the bytes per row of the second plane.</summary>
    internal int SecondStride { get; init; }

    /// <summary>Gets or initializes the third plane, or nothing.</summary>
    internal ReadOnlySpan<byte> Third { get; init; }

    /// <summary>Gets or initializes the bytes per row of the third plane.</summary>
    internal int ThirdStride { get; init; }

    /// <summary>Gets or initializes a value indicating whether the format has planes that could not be read. They are left out, the first one is still good.</summary>
    /// <remarks>GStreamer's pipewiresink gives an I420 plane of odd height an offset past the end of its block, for one.</remarks>
    internal bool IsIncomplete { get; init; }

    /// <summary>Gets how many planes there are.</summary>
    internal int Count
    {
        get
        {
            if (Pixels.IsEmpty)
            {
                return 0;
            }

            if (Second.IsEmpty)
            {
                return 1;
            }

            return Third.IsEmpty ? 2 : 3;
        }
    }

    /// <summary>Reads the planes of a buffer.</summary>
    /// <param name="buffer">The buffer.</param>
    /// <param name="format">The negotiated format.</param>
    /// <returns>The planes, valid while the buffer is.</returns>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock. The result
    /// is used no longer.
    /// </safety>
    internal static unsafe HostPlanes Read(spa_buffer* buffer, in VideoFormatInfo format)
    {
        int count = ImageLayout.VideoPlaneCount(format.Format),
            stride;
        ReadOnlySpan<byte> pixels;
        unsafe
        {
            pixels = Block(&buffer->datas[0], out stride);
        }

        if (pixels.IsEmpty || count < 2)
        {
            return new HostPlanes { Pixels = pixels, Stride = stride };
        }

        ReadOnlySpan<byte> first = pixels,
            second,
            third = default;
        int secondStride,
            thirdStride = 0;
        unsafe
        {
            if (buffer->n_datas >= count)
            {
                second = Block(&buffer->datas[1], out secondStride);
                if (count > 2)
                {
                    third = Block(&buffer->datas[2], out thirdStride);
                }
            }
            else
            {
                int at = Length(format, 0, stride, out _);
                first = Slice(pixels, 0, at);
                second = Slice(pixels, at, Length(format, 1, stride, out secondStride));
                at += Length(format, 1, stride, out _);
                if (count > 2)
                {
                    third = Slice(pixels, at, Length(format, 2, stride, out thirdStride));
                }
            }
        }

        return first.IsEmpty || second.IsEmpty || (count > 2 && third.IsEmpty)
            ? new HostPlanes
            {
                Pixels = pixels,
                Stride = stride,
                IsIncomplete = true,
            }
            : new HostPlanes
            {
                Pixels = first,
                Stride = stride,
                Second = second,
                SecondStride = secondStride,
                Third = third,
                ThirdStride = thirdStride,
            };
    }

    /// <summary>The bytes of a plane.</summary>
    /// <param name="plane">Which one.</param>
    /// <returns>The bytes.</returns>
    /// <exception cref="ArgumentOutOfRangeException">There is no such plane.</exception>
    internal ReadOnlySpan<byte> Plane(int plane)
    {
        RequirePlane(plane);
        return plane switch
        {
            0 => Pixels,
            1 => Second,
            _ => Third,
        };
    }

    /// <summary>The bytes per row of a plane.</summary>
    /// <param name="plane">Which one.</param>
    /// <returns>The bytes per row.</returns>
    /// <exception cref="ArgumentOutOfRangeException">There is no such plane.</exception>
    internal int StrideOf(int plane)
    {
        RequirePlane(plane);
        return plane switch
        {
            0 => Stride,
            1 => SecondStride,
            _ => ThirdStride,
        };
    }

    private static int Length(in VideoFormatInfo format, int plane, int firstStride, out int stride)
    {
        (stride, int rows) = ImageLayout.HostPlaneLayout(
            format.Format,
            plane,
            firstStride,
            format.Height
        );
        return stride * rows;
    }

    private static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> bytes, int start, int length) =>
        start >= 0 && length > 0 && start + length <= bytes.Length
            ? bytes.Slice(start, length)
            : default;

    /// <summary>The bytes a block says it holds, or nothing when it is not mapped or says more than it can hold.</summary>
    /// <param name="block">The block. Its header is memory the producer can write to, so it is read once and checked.</param>
    /// <param name="stride">The bytes per row.</param>
    /// <returns>The bytes.</returns>
    private static unsafe ReadOnlySpan<byte> Block(spa_data* block, out int stride)
    {
        stride = 0;
        unsafe
        {
            if (block->data is null || block->chunk is null)
            {
                return default;
            }

            uint offset = block->chunk->offset,
                size = block->chunk->size;
            if ((ulong)offset + size > block->maxsize || size > int.MaxValue)
            {
                return default;
            }

            stride = block->chunk->stride;
            return new ReadOnlySpan<byte>((byte*)block->data + offset, (int)size);
        }
    }

    private void RequirePlane(int plane)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(plane);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(plane, Count);
    }
}
