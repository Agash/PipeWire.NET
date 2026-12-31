#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>Asks for the metadata of buffers and finds it in them.</summary>
internal static class BufferMetadata
{
    // SAFETY: the buffer is the stream's for the length of the cycle, and each area is as large as the size asked
    // for before it is read.

    /// <summary>The most metadata entries a buffer will be walked for.</summary>
    /// <remarks>
    /// A bound on someone else's count. The buffer struct belongs to the pool, so <c>n_metas</c> is
    /// a number this process reads rather than one it set, and walking it unchecked turns a wrong
    /// value into an out-of-bounds read on the realtime path. Real buffers carry a handful: header,
    /// cursor, region, and a few more.
    /// </remarks>
    private const uint MaxMetasWalked = 64;

    // The largest pointer image there is room for, a side.
    private const int LargestCursor = 64;

    /// <summary>Gets the request for the pointer: its position and its image.</summary>
    /// <remarks>
    /// The image follows the position in the same block. A producer with a larger one sends the position alone.
    /// </remarks>
    internal static SpaObject Cursor
    {
        get
        {
            unsafe
            {
                return SpaBufferParameters.Metadata(
                    SpaMetaType.Cursor,
                    sizeof(spa_meta_cursor)
                        + sizeof(spa_meta_bitmap)
                        + (LargestCursor * LargestCursor * 4)
                );
            }
        }
    }

    /// <summary>Gets the request for the visible region. A producer that sends none shows the whole buffer.</summary>
    internal static SpaObject Crop
    {
        get
        {
            unsafe
            {
                return SpaBufferParameters.Metadata(SpaMetaType.VideoCrop, sizeof(spa_meta_region));
            }
        }
    }

    /// <summary>Gets the request for the orientation.</summary>
    internal static SpaObject Transform
    {
        get
        {
            unsafe
            {
                return SpaBufferParameters.Metadata(
                    SpaMetaType.VideoTransform,
                    sizeof(spa_meta_videotransform)
                );
            }
        }
    }

    /// <summary>
    /// Gets the request for the points on timelines at which a DMA-BUF can be read and written again. A buffer that has them
    /// comes with two descriptors more, and its producer adds no implicit fences.
    /// </summary>
    internal static SpaObject SyncTimeline
    {
        get
        {
            unsafe
            {
                return SpaBufferParameters.Metadata(
                    SpaMetaType.SyncTimeline,
                    sizeof(spa_meta_sync_timeline)
                );
            }
        }
    }

    /// <summary>The request for the regions that changed. Without them the whole frame counts as changed.</summary>
    /// <param name="regions">The most regions that are read. There is room for one more, the empty one that ends them.</param>
    internal static SpaObject Damage(int regions)
    {
        unsafe
        {
            return SpaBufferParameters.Metadata(
                SpaMetaType.VideoDamage,
                sizeof(spa_meta_region) * (regions + 1)
            );
        }
    }

    /// <summary>Reads the pointer, if this frame carries it.</summary>
    /// <remarks>
    /// Two separate absences to respect: an id of 0 means there is no cursor information at all,
    /// and a bitmap offset of 0 means the position moved but the image did not change. The second
    /// is the common case - the pointer moves far more often than it is redrawn - so the bitmap
    /// span is usually empty while the position is not.
    /// </remarks>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal static unsafe bool TryFindCursor(spa_buffer* buf, out VideoCursor cursor)
    {
        cursor = default;
        unsafe
        {
            void* d = FindMeta(buf, SpaMetaType.Cursor, (uint)sizeof(spa_meta_cursor));
            if (d is null)
            {
                return false;
            }

            var c = (spa_meta_cursor*)d;
            if (c->id == 0)
            {
                return false;
            }

            // A bitmap only follows when the offset points past the cursor struct itself; upstream
            // spells that rule out in spa/buffer/meta.h rather than using a flag.
            var place = new VideoCursorInfo(
                c->id,
                c->position.x,
                c->position.y,
                c->hotspot.x,
                c->hotspot.y
            );
            if (c->bitmap_offset < (uint)sizeof(spa_meta_cursor))
            {
                cursor = new VideoCursor(place, default);
                return true;
            }

            var bitmap = (spa_meta_bitmap*)((byte*)d + c->bitmap_offset);
            int stride = bitmap->stride,
                height = checked((int)bitmap->size.height);
            cursor = new VideoCursor(
                place with
                {
                    Format = SpaMappings.FromSpaVideoFormat((SpaVideoFormat)bitmap->format),
                    Width = checked((int)bitmap->size.width),
                    Height = height,
                    Stride = stride,
                },
                stride > 0 && height > 0
                    ? new ReadOnlySpan<byte>(
                        (byte*)bitmap + bitmap->offset,
                        checked(stride * height)
                    )
                    : default
            );
        }

        return true;
    }

    /// <summary>When a buffer belongs.</summary>
    /// <param name="buffer">The buffer.</param>
    /// <param name="clock">The clock of the cycle that delivered it.</param>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    [SupportedOSPlatform("linux")]
    internal static unsafe FrameTiming TimingOf(pw_buffer* buffer, in StreamClock clock)
    {
        unsafe
        {
            var header = (spa_meta_header*)FindMeta(
                buffer->buffer,
                SpaMetaType.Header,
                (uint)sizeof(spa_meta_header)
            );
            return new FrameTiming
            {
                PresentationTime = header is null
                    ? null
                    : Nanoseconds.ToTimeSpanOrNull(header->pts),

                // A daemon older than 1.0.5 leaves it zero.
                QueuedTime = buffer->time == 0 ? null : Nanoseconds.ToTimeSpan((long)buffer->time),
                GraphTime = clock.GraphTime,
                StreamPosition = clock.StreamPosition,
                Delay = clock.Delay,
            };
        }
    }

    /// <summary>Finds a metadata block of the given type on a buffer, or null.</summary>
    /// <remarks>
    /// The managed equivalent of upstream's <c>spa_buffer_find_meta_data</c>. Metadata is only
    /// present when it was asked for in a ParamMeta at negotiation and the producer chose to
    /// attach it, so every reader has to cope with its absence.
    /// </remarks>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal static unsafe void* FindMeta(spa_buffer* buf, SpaMetaType type, uint minimumSize)
    {
        unsafe
        {
            if (buf is null || buf->metas is null)
            {
                return null;
            }

            uint want = (uint)type;
            uint count = Math.Min(buf->n_metas, MaxMetasWalked);
            for (uint i = 0; i < count; i++)
            {
                spa_meta* m = &buf->metas[i];
                if (m->type == want && m->data is not null && m->size >= minimumSize)
                {
                    return m->data;
                }
            }
        }

        return null;
    }

    /// <summary>The visible region of a buffer, when the producer sends one larger than the frame.</summary>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal static unsafe VideoRegion? FindCrop(spa_buffer* buf)
    {
        unsafe
        {
            void* d = FindMeta(buf, SpaMetaType.VideoCrop, (uint)sizeof(spa_meta_region));
            if (d is null)
            {
                return null;
            }

            spa_region r = ((spa_meta_region*)d)->region;

            // An all-zero region is how a producer says "nothing cropped" rather than "crop everything".
            if (r.size.width == 0 || r.size.height == 0)
            {
                return null;
            }

            return RegionOf(r);
        }
    }

    /// <summary>How the producer says the image is oriented.</summary>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal static unsafe VideoTransform FindTransform(spa_buffer* buf)
    {
        unsafe
        {
            void* d = FindMeta(
                buf,
                SpaMetaType.VideoTransform,
                (uint)sizeof(spa_meta_videotransform)
            );
            return d is null
                ? VideoTransform.None
                : (VideoTransform)((spa_meta_videotransform*)d)->transform;
        }
    }

    /// <summary>Says how a picture has to be turned, when the consumer asked for that.</summary>
    /// <param name="buffer">The buffer of the picture.</param>
    /// <param name="transform">How.</param>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal static unsafe void WriteTransform(spa_buffer* buffer, VideoTransform transform)
    {
        unsafe
        {
            var meta = (spa_meta_videotransform*)FindMeta(
                buffer,
                SpaMetaType.VideoTransform,
                (uint)sizeof(spa_meta_videotransform)
            );
            if (meta is not null)
            {
                meta->transform = (uint)transform;
            }
        }
    }

    /// <summary>
    /// The regions that changed since the last buffer, or an empty span if the producer did not say.
    /// </summary>
    /// <remarks>
    /// The list is terminated by a region with a negative width, not by a count, so it is walked
    /// rather than indexed. An empty result means "no damage information", which is not the same as
    /// "nothing changed" - a consumer that cannot tell them apart must treat the whole frame as
    /// changed.
    /// </remarks>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal static unsafe int ReadDamage(spa_buffer* buf, Span<VideoRegion> into)
    {
        unsafe
        {
            void* d = FindMeta(buf, SpaMetaType.VideoDamage, (uint)sizeof(spa_meta_region));
            if (d is null || into.IsEmpty)
            {
                return 0;
            }

            var region = (spa_meta_region*)d;
            int n = 0;
            while (
                n < into.Length && region->region.size.width != 0 && region->region.size.height != 0
            )
            {
                into[n++] = RegionOf(region->region);
                region++;
            }

            return n;
        }
    }

    // A size past int.MaxValue is no picture's, and stays larger than any.
    private static VideoRegion RegionOf(spa_region region) =>
        new(
            region.position.x,
            region.position.y,
            (int)Math.Min(region.size.width, int.MaxValue),
            (int)Math.Min(region.size.height, int.MaxValue)
        );
}
