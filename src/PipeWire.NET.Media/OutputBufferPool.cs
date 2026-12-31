#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Media;

/// <summary>The buffers of a video output: what is behind each, and how a frame gets into one.</summary>
/// <param name="logger">Where refused buffers and missed release points are reported.</param>
[SupportedOSPlatform("linux")]
internal sealed partial class OutputBufferPool(ILogger logger) : IDisposable
{
    // SAFETY: the stream owns a buffer from the time it adds it until it removes it, and blocks are checked for
    // memory and size before they are written.

    /// <summary>The most buffers a pool has. PipeWire's own limit.</summary>
    internal const int MaxBuffers = 64;

    // How long a consumer gets to signal the release point it promised.
    private static readonly TimeSpan _releaseTimeout = TimeSpan.FromSeconds(1);

    private readonly ILogger _logger = logger;

    // Changed on the loop thread only.
    private readonly IOutputBuffer?[] _buffers = new IOutputBuffer?[MaxBuffers];
    private readonly Published<SyncPoints>?[] _stamps = new Published<SyncPoints>?[MaxBuffers];
    private ulong _sequence;

    /// <summary>Gets or sets whose memory the shared buffers are; null for a stream in the daemon's memory.</summary>
    internal IDmaBufAllocator? Allocator { get; set; }

    /// <summary>Gets or sets a value indicating whether shared buffers are offered with timelines.</summary>
    internal bool ExplicitSync { get; set; }

    /// <summary>Takes back what the stream did not. Called when no callback can run any more.</summary>
    public void Dispose()
    {
        for (int i = 0; i < _buffers.Length; i++)
        {
            Interlocked.Exchange(ref _buffers[i], value: null)?.Dispose();
        }
    }

    /// <summary>Up to the end of the last page. A GPU imports whole pages, and so can read a frame straight into them.</summary>
    /// <param name="bytes">A size.</param>
    /// <returns>The size in whole pages.</returns>
    internal static int PageRounded(int bytes) =>
        (bytes + Environment.SystemPageSize - 1) & ~(Environment.SystemPageSize - 1);

    /// <summary>Sets the points of the next frame of a buffer.</summary>
    /// <param name="index">The buffer.</param>
    /// <param name="points">The points.</param>
    internal void Stamp(int index, SyncPoints points) =>
        Volatile.Write(ref _stamps[index], new Published<SyncPoints>(points));

    /// <summary>Puts memory behind a buffer. One that gets none makes PipeWire drop the pool, so each reason is logged.</summary>
    /// <param name="buffer">The buffer.</param>
    /// <param name="format">The agreed format.</param>
    /// <param name="device">The agreed device.</param>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal unsafe void Add(pw_buffer* buffer, in VideoFormatInfo format, DrmDevice? device)
    {
        unsafe
        {
            if (buffer->buffer is null)
            {
                return;
            }

            int index = Array.IndexOf(_buffers, value: null);
            if (index < 0)
            {
                LogTooManyBuffers(MaxBuffers);
                return;
            }

            _buffers[index] =
                format.Modifier == DrmFormatModifier.Invalid
                    ? InMemory(buffer->buffer, index, format)
                    : Shared(buffer->buffer, index, format, device);

            // The index goes along with the buffer, one higher so that 0 stays "nothing".
            if (_buffers[index] is not null)
            {
                buffer->user_data = (void*)(nint)(index + 1);
            }
        }
    }

    /// <summary>Takes back what is behind a buffer that leaves the pool.</summary>
    /// <param name="buffer">The buffer.</param>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal unsafe void Remove(pw_buffer* buffer)
    {
        unsafe
        {
            int index = IndexOf(buffer);
            if (index < 0)
            {
                return;
            }

            buffer->user_data = null;
            Interlocked.Exchange(ref _buffers[index], value: null)?.Dispose();
            _ = TakeStamp(index);
        }
    }

    /// <summary>
    /// Readies a buffer to be written. It counts as empty until <see cref="Close"/>, so nothing old is published when the
    /// application throws. Under explicit sync this waits for the consumer to have read it.
    /// </summary>
    /// <param name="buffer">The buffer.</param>
    /// <param name="format">The agreed format.</param>
    /// <param name="picture">Where the frame goes.</param>
    /// <returns>Whether it can be written this time.</returns>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal unsafe bool TryOpen(
        pw_buffer* buffer,
        in VideoFormatInfo format,
        out OutputPicture picture
    )
    {
        picture = default;
        unsafe
        {
            spa_buffer* content = buffer->buffer;
            if (content is null || content->datas is null || content->n_datas == 0)
            {
                return false;
            }

            int index = IndexOf(buffer);
            return index >= 0 && _buffers[index] is SharedOutputBuffer shared
                ? TryOpen(shared, content, format, out picture)
                : TryOpen(&content->datas[0], format, out picture);
        }
    }

    /// <summary>Ends the writing of a buffer.</summary>
    /// <param name="buffer">The buffer.</param>
    /// <param name="picture">What <see cref="TryOpen(pw_buffer*, in VideoFormatInfo, out OutputPicture)"/> gave.</param>
    /// <param name="hasFrame">Whether it holds a frame now.</param>
    /// <param name="isWritten">
    /// Whether the frame is finished, so that the library may signal its own timeline; false when the application's GPU does.
    /// </param>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal unsafe void Close(
        pw_buffer* buffer,
        in OutputPicture picture,
        bool hasFrame,
        bool isWritten
    )
    {
        unsafe
        {
            spa_buffer* content = buffer->buffer;
            if (picture.Shared is not { } shared)
            {
                if (hasFrame)
                {
                    content->datas[0].chunk->size = (uint)picture.Length;
                }

                return;
            }

            // Without a frame too: the consumer waits for the point of whatever buffer it gets.
            spa_meta_sync_timeline* sync = picture.IsSynced ? FindSync(shared, content) : null;
            if (sync is not null)
            {
                SyncPoints points = TakeStamp(shared.Index) ?? picture.Points;
                sync->flags = (uint)SpaMetaSyncTimelineFlags.UnscheduledRelease;
                sync->acquire_point = points.Acquire;
                sync->release_point = points.Release;
                if (
                    isWritten
                    && shared.Acquire is { IsOwn: true } acquire
                    && !acquire.Signal(points.Acquire)
                )
                {
                    LogAcquireNotSignalled(shared.Index, points.Acquire);
                }
            }

            if (hasFrame)
            {
                shared.WriteLayout(content);
            }
        }
    }

    private static unsafe int IndexOf(pw_buffer* buffer)
    {
        unsafe
        {
            int index = (int)(nint)buffer->user_data - 1;
            return index < MaxBuffers ? index : -1;
        }
    }

    private static unsafe bool TryOpen(
        spa_data* block,
        in VideoFormatInfo format,
        out OutputPicture picture
    )
    {
        picture = default;
        unsafe
        {
            // The whole image: for a planar format the first plane is only part of it.
            int stride = ImageLayout.VideoStride(format.Format, format.Width),
                size = ImageLayout.VideoImageSize(format.Format, format.Width, format.Height);
            if (block->data is null || block->chunk is null || size <= 0)
            {
                return false;
            }

            block->chunk->offset = 0;
            block->chunk->stride = stride;
            block->chunk->size = 0;
            picture = new OutputPicture(format)
            {
                Address = (nint)block->data,
                Length = (int)Math.Min(block->maxsize, (uint)size),
                PagedLength = (int)Math.Min(block->maxsize, (uint)PageRounded(size)),
                Stride = stride,
            };
            return true;
        }
    }

    private static unsafe spa_meta_sync_timeline* FindSync(
        SharedOutputBuffer shared,
        spa_buffer* content
    )
    {
        unsafe
        {
            return shared.Release is null
                ? null
                : (spa_meta_sync_timeline*)
                    BufferMetadata.FindMeta(
                        content,
                        SpaMetaType.SyncTimeline,
                        (uint)sizeof(spa_meta_sync_timeline)
                    );
        }
    }

    private SyncPoints? TakeStamp(int index) =>
        Interlocked.Exchange(ref _stamps[index], value: null)?.Value;

    private unsafe MemoryOutputBuffer? InMemory(
        spa_buffer* content,
        int index,
        in VideoFormatInfo format
    )
    {
        unsafe
        {
            int size = ImageLayout.VideoImageSize(format.Format, format.Width, format.Height);
            if (content->n_datas < 1 || size <= 0)
            {
                LogDeclined(index);
                return null;
            }

            var memory = MemoryOutputBuffer.Create((uint)PageRounded(size), out int error);
            if (memory is null)
            {
                LogNoMemory(index, error);
            }
            else
            {
                memory.Attach(content);
            }

            return memory;
        }
    }

    private unsafe SharedOutputBuffer? Shared(
        spa_buffer* content,
        int index,
        in VideoFormatInfo format,
        DrmDevice? device
    )
    {
        unsafe
        {
            DmaBufAllocation? allocation = Allocator?.Allocate(
                new DmaBufRequest(
                    index,
                    format.Width,
                    format.Height,
                    format.Format,
                    format.Modifier,
                    device
                )
            );
            if (allocation is null)
            {
                LogDeclined(index);
                return null;
            }

            // ! A shared pool is made only with an allocator.
            var shared = new SharedOutputBuffer(Allocator!, index, allocation.Planes);
            if (IsUsable(shared, allocation, content->n_datas, format.Format))
            {
                shared.Attach(content);
                return shared;
            }

            shared.Dispose();
            return null;
        }
    }

    // Under explicit sync a consumer that takes it gets two blocks more, for the timelines. One that does not has the planes
    // alone, and its frames are published when they are finished.
    private bool IsUsable(
        SharedOutputBuffer shared,
        DmaBufAllocation allocation,
        uint blocks,
        PixelFormat format
    )
    {
        int planes = ImageLayout.VideoPlaneCount(format),
            given = allocation.Planes.IsDefault ? 0 : allocation.Planes.Length;
        bool synced = ExplicitSync && blocks == planes + BufferRequirements.SyncTimelineDataBlocks;
        if (given != planes || (!synced && blocks != planes))
        {
            LogWrongPlanes(shared.Index, given, planes, blocks);
            return false;
        }

        foreach (VideoPlane plane in allocation.Planes)
        {
            if (plane.Fd is < 0 or > int.MaxValue)
            {
                LogBadDescriptor(shared.Index, plane.Fd);
                return false;
            }
        }

        if (!synced || shared.OpenTimelines(allocation))
        {
            return true;
        }

        LogBadTimelines(shared.Index, allocation.AcquireTimeline, allocation.ReleaseTimeline);
        return false;
    }

    private unsafe bool TryOpen(
        SharedOutputBuffer shared,
        spa_buffer* content,
        in VideoFormatInfo format,
        out OutputPicture picture
    )
    {
        unsafe
        {
            SharedOutputBuffer.Clear(content);
            spa_meta_sync_timeline* sync = FindSync(shared, content);
            picture = new OutputPicture(format) { Shared = shared, IsSynced = sync is not null };
            if (sync is null)
            {
                return true;
            }

            if (!WaitUntilRead(shared, sync))
            {
                return false;
            }

            _sequence++;
            picture = picture with
            {
                Points = TakeStamp(shared.Index) ?? new SyncPoints(_sequence, _sequence),
            };
            return true;
        }
    }

    // A consumer clears UNSCHEDULED_RELEASE to promise that it signals the release point. Without the promise, or on a
    // buffer that was never published, there is nothing to wait for. When the promise is not kept the buffer is left as it
    // is and waited for again when it comes round, since writing into it would change a frame that is still being read.
    private unsafe bool WaitUntilRead(SharedOutputBuffer shared, spa_meta_sync_timeline* sync)
    {
        unsafe
        {
            ulong point = sync->release_point;
            if (
                point == 0
                || ((SpaMetaSyncTimelineFlags)sync->flags).HasFlag(
                    SpaMetaSyncTimelineFlags.UnscheduledRelease
                )
            )
            {
                return true;
            }

            // ! A buffer with a release point has its timeline.
            SyncWait wait = shared.Release!.Wait(point, _releaseTimeout);
            if (wait.Reached)
            {
                return true;
            }

            if (wait.Outcome == SyncWaitOutcome.TimedOut)
            {
                LogReleaseTimedOut(shared.Index, point, _releaseTimeout.TotalMilliseconds);
            }
            else
            {
                LogReleaseFailed(shared.Index, point, wait.Errno);
            }

            return false;
        }
    }

    [LoggerMessage(
        EventId = 2200,
        Level = LogLevel.Warning,
        Message = "buffer {Index}: there is no memory for it (errno {Errno}); the pool fails"
    )]
    private partial void LogNoMemory(int index, int errno);

    [LoggerMessage(
        EventId = 2201,
        Level = LogLevel.Warning,
        Message = "buffer {Index}: acquire point {Point} could not be signalled; a consumer waiting for it times out"
    )]
    private partial void LogAcquireNotSignalled(int index, ulong point);

    [LoggerMessage(
        EventId = 2202,
        Level = LogLevel.Warning,
        Message = "buffer {Index}: the consumer did not signal release point {Point} within {TimeoutMs}ms; the frame is skipped"
    )]
    private partial void LogReleaseTimedOut(int index, ulong point, double timeoutMs);

    [LoggerMessage(
        EventId = 2203,
        Level = LogLevel.Warning,
        Message = "buffer {Index}: waiting for release point {Point} failed with errno {Errno}; the frame is skipped"
    )]
    private partial void LogReleaseFailed(int index, ulong point, int errno);

    [LoggerMessage(
        EventId = 2204,
        Level = LogLevel.Warning,
        Message = "buffer {Index}: {Given} planes were allocated for a format with {Planes}, in {Blocks} blocks; the pool fails"
    )]
    private partial void LogWrongPlanes(int index, int given, int planes, uint blocks);

    [LoggerMessage(
        EventId = 2205,
        Level = LogLevel.Warning,
        Message = "buffer {Index}: a plane has descriptor {Descriptor}; the pool fails"
    )]
    private partial void LogBadDescriptor(int index, long descriptor);

    [LoggerMessage(
        EventId = 2206,
        Level = LogLevel.Warning,
        Message = "buffer {Index} got no memory; the pool fails, so allocate every buffer that is asked for"
    )]
    private partial void LogDeclined(int index);

    [LoggerMessage(
        EventId = 2207,
        Level = LogLevel.Warning,
        Message = "the pool has more than {Maximum} buffers and fails"
    )]
    private partial void LogTooManyBuffers(int maximum);

    [LoggerMessage(
        EventId = 2208,
        Level = LogLevel.Warning,
        Message = "buffer {Index}: timelines {Acquire}/{Release} cannot be used; the pool fails"
    )]
    private partial void LogBadTimelines(int index, int? acquire, int? release);
}
