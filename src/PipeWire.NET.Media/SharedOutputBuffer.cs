#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Collections.Immutable;
using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>A buffer of an output's pool whose memory is the application's DMA-BUF.</summary>
/// <param name="allocator">Whose memory it is.</param>
/// <param name="index">The buffer's index.</param>
/// <param name="planes">The planes.</param>
[SupportedOSPlatform("linux")]
internal sealed class SharedOutputBuffer(
    IDmaBufAllocator allocator,
    int index,
    ImmutableArray<VideoPlane> planes
) : IOutputBuffer
{
    // SAFETY: the buffer is the stream's while it is described, and no block past the number it has is touched.

    /// <summary>Gets the buffer's index.</summary>
    internal int Index => index;

    /// <summary>Gets the timeline that says when a frame is written; null without explicit sync.</summary>
    internal OutputTimeline? Acquire { get; private set; }

    /// <summary>Gets the timeline that says when a frame was read; null without explicit sync.</summary>
    internal OutputTimeline? Release { get; private set; }

    /// <inheritdoc/>
    public void Dispose()
    {
        try
        {
            allocator.Release(index);
        }
        finally
        {
            Acquire?.Dispose();
            Release?.Dispose();
        }
    }

    /// <summary>Says that the planes hold nothing.</summary>
    /// <param name="buffer">The native buffer.</param>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal static unsafe void Clear(spa_buffer* buffer)
    {
        unsafe
        {
            for (uint i = 0; i < buffer->n_datas; i++)
            {
                if (buffer->datas[i].chunk is not null)
                {
                    buffer->datas[i].chunk->size = 0;
                }
            }
        }
    }

    /// <summary>Adds the timelines.</summary>
    /// <param name="allocation">The application's, where it has any.</param>
    /// <returns>Whether both can be used.</returns>
    internal bool OpenTimelines(DmaBufAllocation allocation)
    {
        Acquire = OutputTimeline.Open(allocation.AcquireTimeline);
        Release = OutputTimeline.Open(allocation.ReleaseTimeline);
        return Acquire is not null && Release is not null;
    }

    /// <summary>Describes the memory and the timelines to the consumer.</summary>
    /// <param name="buffer">The native buffer.</param>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal unsafe void Attach(spa_buffer* buffer)
    {
        unsafe
        {
            for (int i = 0; i < planes.Length && i < buffer->n_datas; i++)
            {
                VideoPlane plane = planes[i];
                spa_data* data = &buffer->datas[i];
                data->type = (uint)SpaDataType.DmaBuf;
                data->flags = (uint)SpaDataFlags.Readable;
                data->fd = plane.Fd;
                data->mapoffset = 0;
                data->maxsize = plane.Size;
                data->data = null;
            }

            WriteLayout(buffer);
            if (Acquire is { } acquire && Release is { } release)
            {
                Attach(&buffer->datas[planes.Length], acquire);
                Attach(&buffer->datas[planes.Length + 1], release);
            }
        }
    }

    /// <summary>
    /// Says where the planes are and that they hold a frame. Written for every frame: the consumer shares this memory, and
    /// a filter that changed it would shift all pictures after it.
    /// </summary>
    /// <param name="buffer">The native buffer.</param>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal unsafe void WriteLayout(spa_buffer* buffer)
    {
        unsafe
        {
            for (int i = 0; i < planes.Length && i < buffer->n_datas; i++)
            {
                spa_chunk* chunk = buffer->datas[i].chunk;
                if (chunk is null)
                {
                    continue;
                }

                chunk->offset = planes[i].Offset;
                chunk->stride = planes[i].Stride;
                chunk->size = planes[i].Size;
            }
        }
    }

    private static unsafe void Attach(spa_data* data, OutputTimeline timeline)
    {
        unsafe
        {
            data->type = (uint)SpaDataType.SyncObj;
            data->fd = timeline.Descriptor;
            data->flags = 0;
            data->data = null;
            data->chunk = null;
        }
    }
}
