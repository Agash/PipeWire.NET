#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.

namespace PipeWire.NET.Media;

/// <summary>Which memory the buffers of a stream may be in, and how much of it.</summary>
internal static class BufferRequirements
{
    // SAFETY: the buffer is the stream's for the length of the cycle, and has as many blocks as it says.
    // - Param: buffer requirements (declares accepted data types incl. DMA-BUF) -

    /// <summary>Extra data blocks for explicit-sync timeline descriptors: acquire, then release.</summary>
    internal const int SyncTimelineDataBlocks = 2;

    /// <summary>Gets the accepted capture data types: host memory and DMA-BUF.</summary>
    internal static int VideoCaptureDataTypeMask =>
        (1 << (int)SpaDataType.MemPtr)
        | (1 << (int)SpaDataType.MemFd)
        | (1 << (int)SpaDataType.DmaBuf);

    /// <summary>Finds the acquire and release timeline descriptors of a buffer, in order.</summary>
    /// <remarks>
    /// Located by data type, not by position: the sync blocks ride past however many plane blocks
    /// the format negotiated, and only their <c>SyncObj</c> type marks them. Both must be present
    /// and usable, or the buffer cannot take part in explicit sync.
    /// </remarks>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal static unsafe bool TryFindSyncDataFds(
        spa_buffer* buf,
        out int acquireFd,
        out int releaseFd
    )
    {
        acquireFd = -1;
        releaseFd = -1;
        unsafe
        {
            if (buf is null || buf->datas is null)
            {
                return false;
            }

            // Bounded for the same reason every other pool walk is: the count belongs to the pool.
            uint count = Math.Min(buf->n_datas, 128u);
            uint found = 0;
            for (uint i = 0; i < count; i++)
            {
                if (buf->datas[i].type != (uint)SpaDataType.SyncObj)
                {
                    continue;
                }

                long fd = buf->datas[i].fd;
                if (fd is < 0 or > int.MaxValue)
                {
                    return false;
                }

                if (found == 0)
                {
                    acquireFd = (int)fd;
                }
                else
                {
                    releaseFd = (int)fd;
                }

                if (++found == 2)
                {
                    return true;
                }
            }
        }

        acquireFd = -1;
        releaseFd = -1;
        return false;
    }

    /// <summary>
    /// The parameter that says which memory the buffers of a video stream may be in, and how many there are.
    /// Including <c>SPA_DATA_DmaBuf</c> in <paramref name="dataTypes"/> opts into zero-copy GPU
    /// buffers; the producer picks one of the offered types, falling back to host memory when it
    /// cannot provide DMA-BUF.
    /// </summary>
    /// <param name="size">
    /// Size of <em>one data block</em>, not of the whole image. SPA documents
    /// <c>SPA_PARAM_BUFFERS_size</c> as "size of a data block memory", so a planar format declaring
    /// three blocks describes its largest plane here, not the sum of them - see
    /// <see cref="ImageLayout.VideoBlockSize"/>.
    /// </param>
    /// <param name="stride">Stride of a data block.</param>
    /// <param name="dataTypes">Mask of acceptable <c>SpaDataType</c> values.</param>
    /// <param name="blocks">Data blocks per buffer: one per plane.</param>
    /// <param name="isSizeOpen">
    /// When true the size is offered as an open range rather than a fixed value, which is what a
    /// consumer wants: the producer owns the layout and the consumer reads whatever <c>chunk-&gt;size</c> says.
    /// A fixed value risks refusal when the producer lays its planes out differently. PipeWire's own
    /// <c>gstpipewiresrc</c> offers a range for the same reason.
    /// </param>
    /// <param name="syncDataBlocks">
    /// Extra data blocks for explicit-sync timeline descriptors, appended after the plane blocks.
    /// Two for the acquire and release timelines (<c>spa/buffer/meta.h:186-192</c>), which also
    /// requires the <c>SyncTimeline</c> metaType below: without it the pool has nowhere to carry
    /// the points the descriptors order.
    /// </param>
    /// <param name="minBlocks">
    /// The fewest blocks a consumer takes, when it reads a planar format either as a block per plane
    /// or with its planes one after another in one block; 0 for exactly <paramref name="blocks"/>.
    /// </param>
    /// <param name="align">
    /// The alignment of each block's data in bytes; SPA's default of 16 when 0. A page aligns memory a
    /// GPU can import.
    /// </param>
    internal static SpaObject Video(
        int size,
        int stride,
        int dataTypes,
        int blocks = 1,
        bool isSizeOpen = false,
        int syncDataBlocks = 0,
        int minBlocks = 0,
        int align = 0
    )
    {
        var most = new SpaInt(blocks + syncDataBlocks);
        List<SpaPodProperty> properties =
        [
            new(
                SpaParamBuffers.Buffers,
                SpaChoice.Between(new SpaInt(8), new SpaInt(2), new SpaInt(16))
            ),
            new(
                SpaParamBuffers.Blocks,
                minBlocks > 0 && minBlocks < blocks
                    ? SpaChoice.Between(most, new SpaInt(minBlocks + syncDataBlocks), most)
                    : most
            ),
            new(
                SpaParamBuffers.Size,
                isSizeOpen
                    ? SpaChoice.Between(new SpaInt(size), new SpaInt(1), new SpaInt(int.MaxValue))
                    : new SpaInt(size)
            ),
            new(SpaParamBuffers.Stride, new SpaInt(stride)),
        ];
        if (align > 0)
        {
            properties.Add(new(SpaParamBuffers.Align, new SpaInt(align)));
        }

        properties.Add(new(SpaParamBuffers.DataType, SpaChoice.AnyOf(new SpaInt(dataTypes))));

        // Mandatory: a peer without the timelines has to refuse, since it would read frames that are not finished.
        if (syncDataBlocks > 0)
        {
            properties.Add(
                new(
                    SpaParamBuffers.MetaType,
                    SpaPodPropFlags.Mandatory,
                    new SpaInt(1 << (int)SpaMetaType.SyncTimeline)
                )
            );
        }

        return new SpaObject(SpaType.ObjectParamBuffers, SpaParamType.Buffers, [.. properties]);
    }

    // - Buffer metadata -

    /// <summary>Maps a raw <c>spa_data.type</c> to <see cref="PipeWireBufferType"/>.</summary>
    internal static PipeWireBufferType ToBufferType(SpaDataType spaDataType) =>
        spaDataType switch
        {
            SpaDataType.MemPtr => PipeWireBufferType.HostMemory,
            SpaDataType.MemFd => PipeWireBufferType.SharedMemory,
            SpaDataType.DmaBuf => PipeWireBufferType.DmaBuf,
            _ => PipeWireBufferType.Unknown,
        };
}
