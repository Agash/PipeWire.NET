# Streaming: timing, sync and zero copy

What a frame carries, how two streams line up, and how to keep pixels on the GPU. The types are in
`PipeWire.NET.Media`; [choosing-a-type.md](choosing-a-type.md) says when to reach for a stream at
all rather than for a filter or a node provider.

## Timing and A/V sync

Every stream runs off one graph clock. `frame.Timing` says when a frame belongs, as `TimeSpan`s:

- `PresentationTime`: the producer's timestamp from the buffer header (`spa_meta_header.pts`), in the producer's clock. It crosses the graph intact for video, so a video consumer aligns on it. No audio converter or mixer copies the header, so audio arrives without one and this is null.
- `QueuedTime`: the graph cycle time the buffer was queued in (`pw_buffer.time`, CLOCK_MONOTONIC). This is what an audio consumer aligns on, and what GStreamer's pipewiresrc falls back to when there is no header.
- `GraphTime`: the graph time of the cycle that delivered the frame (`pw_time.now`). One value per cycle, so frames delivered together share it.
- `StreamPosition` and `Delay`: the stream's media position and its latency, for sample-accurate timestamping.

Audio and video from one producer meet on one timeline when the video is stamped in the graph's clock, which is what the outputs do unless you set `NextPresentationTime` yourself.

Every stream also reports its clock on demand: `Time` is a `PipeWireStreamTime` (`pw_stream_get_time_n`)
with the graph time, the stream's media position, its latency to the hardware (`Delay`) and what it
holds (`Queue`). For playback, a sample written now reaches the device after `Delay` plus what is queued
ahead of it, which `PipeWireAudioOutput.PlaybackLatency` adds up; for capture, `Delay` is how long ago
the data now arriving left the device.

## What a video frame carries

`frame.Color` is the frame's colour description (range, matrix, transfer, primaries) as the producer
negotiated it, so a consumer converts YUV with the right coefficients instead of guessing.
`frame.Transform` says how the picture has to be turned to be upright, and `NegotiatedFormat` on the
stream has the frame rate: a fraction, or `VideoFrameRate.Variable` for a producer that sends a frame
when there is something new, with `MaxFrameRate` beside it.

Planar formats such as NV12 and I420 are read plane by plane: `PixelPlaneCount` says how many planes are
readable in host memory (every plane for a mapped frame, whether the producer put them in one block or
several; 0 for an unmapped DMA-BUF), and `GetPixels` and `GetStride` give each plane's bytes and
stride. `frame.Pixels` is the first plane.

## Driving the graph yourself

A stream that is the driver decides when the graph advances. `TriggerCycle` asks for a cycle and
returns immediately; `RunCycleAsync` waits until that cycle has completed:

```csharp
await using var output = new PipeWireVideoOutput(ctx, "my-source", 1920, 1080);
output.FillFrame = buffer =>
{
    Render(buffer.Pixels, buffer.Stride, buffer.Width, buffer.Height);
    return true;
};

output.Connect(options: new() { Driver = true });

output.TriggerCycle();                                     // fire and forget
await output.RunCycleAsync(cancellationToken);  // pace against completion
```

The wait only completes for a stream the daemon made the driver, because `trigger_done` is reported
to a driver and to nobody else. On a follower the request still reaches the daemon, does nothing
useful, and the wait faults. `IsDriving` says which of the two a stream is.

A driver without a clock of its own can let a timer on the loop run the cycles:
`output.DriveInterval = TimeSpan.FromMilliseconds(20)`.

The daemon also tells a stream when it is started, suspended or paused. `CommandReceived` carries
those through, which is what a producer with its own capture loop uses to stop working while the
graph is not running:

```csharp
await using var capture = new PipeWireVideoCapture(ctx, "my-consumer");

capture.CommandReceived += (_, command) =>
{
    // SpaNodeCommand.Start, .Pause, .Suspend, and the rest of spa_node_command.
};

capture.Connect();
```

## Zero copy

On capture, `frame.Pixels` points straight into the daemon's mapped buffer, so reading is free. Capture also accepts DMA-BUF buffers, so a GPU source can hand frames over without touching the CPU; `frame.BufferType` and `frame.Planes` have the descriptors for GPU import.

A frame is valid only during its `FrameReady` handler. A reader that works on it later, such as an
encoder on another thread or a GPU queue that has not finished, calls `frame.Hold()` in the handler
and disposes the `OwnedVideoFrame` when done, from any thread; under explicit sync that signals the
buffer's release point. Nothing is copied, and the frame stays readable when the stream stops. Its
descriptors stay the same for each buffer of the pool, so a GPU import can be kept and used again. The producer only has the buffers it negotiated (eight unless it allocated
fewer), so hold the few frames in flight and let them go as soon as they are read. `frame.Copy()` is for a consumer that keeps more.

A consumer with a clock of its own, such as a render loop, sets `KeepLatestFrame` and takes the newest
frame with `TryGetLatestFrame` when it needs one.

On publish, `FillFrame` and `FillSamples` give you a span over the daemon's buffer, so you write the frame once with no intermediate copy.

To publish without leaving the GPU, implement `IDmaBufAllocator` and connect with
`ConnectDmaBufWithoutDevice(allocator, modifiers)`. The stream agrees with the consumer on one of the DRM format
modifiers and asks `Allocate` for each buffer of its pool: allocate a GPU image and export it once, with
`vkGetMemoryFdKHR` for example. `FillDmaBuf` then says which buffer to render into, and `Release` is called when a buffer
has left the pool.

<!-- no-compile: GpuImage stands for the application's own graphics code -->
```csharp
sealed class Surfaces : IDmaBufAllocator
{
    private readonly GpuImage?[] _images = new GpuImage?[64];

    public DmaBufAllocation? Allocate(in DmaBufRequest request)
    {
        GpuImage image = GpuImage.Create(request.Width, request.Height, request.Format, request.Modifier);
        _images[request.BufferIndex] = image;
        return new DmaBufAllocation([new VideoPlane(image.Fd, 0, image.Stride, image.Size)]);
    }

    public void Release(int bufferIndex) => _images[bufferIndex]?.Dispose();
}
```

Every stream type exposes `NodeId` once the daemon has assigned one, which is how a consumer targets
a producer in the same process directly instead of going through the session manager.

On a machine with more than one GPU, pass `DmaBufDeviceOffer`s to `ConnectDmaBuf` or to the capture's `VideoCaptureOptions.DeviceOffers` instead of bare modifiers. An offer is a `DrmDevice` and, per pixel format, the modifiers it can use (`DmaBufFormatModifiers`): modifiers are per format as well as per device, since a tiling layout a GPU imports as BGRA it may not import as NV12. `ModifiersFor` reads them back by format. Both ends then negotiate which device the buffers live on, as PipeWire's device-ID negotiation does; `NegotiatedDevice` reports the result and `DmaBufRequest.Device` carries it. A peer that does not negotiate still streams, with the device left undefined.

A consumer that cannot import a shared buffer at all (a CPU-only one) can still be served: set
`HostMemoryFallback`, and the output also offers host memory. When the consumer
settles on memory the stream backs its pool with memfd memory and fills frames through `FillFrame`;
when it takes a shared buffer, `FillDmaBuf` fills it as before.

## Pushing frames from your own thread

`FillFrame` and `FillDmaBuf` are pulled: the graph asks for a frame each cycle. A producer with its own
loop, such as a renderer or an encoder's output, pushes instead, as GStreamer's pipewiresink does. Set
`PushFrames`, then for each frame:

```csharp
await using var output = new PipeWireVideoOutput(ctx, "my-renderer", 1920, 1080) { PushFrames = true };
output.Connect();

// For each frame the renderer makes:
if (output.TryBeginFrame(out PipeWireOutputFrame frame))
{
    using (frame)
    {
        // With shared buffers, frame.BufferIndex names the application's own DMA-BUF to render into,
        // with no copy; otherwise the frame is the daemon's memory, written once.
        if (!output.SharesBuffers)
        {
            Render(frame.Pixels, frame.Stride, 1920, 1080);
        }

        frame.Publish();
    }
}
```

One frame waits for the consumer at most: while the last one published has not been taken,
`TryBeginFrame` returns false and the frame is skipped, so the consumer never falls more than a frame
behind. Under explicit sync it also waits for the consumer's release of the buffer it hands out.
`IsPushing` says whether the stream runs this way.

## Explicit sync

DMA-BUF says where the pixels are, not whether the GPU has finished writing them. Explicit sync is
the answer: a DRM syncobj timeline carries an *acquire* point the consumer waits on before reading,
and a *release* point it signals when finished.

Passing `explicitSync: true` to `ConnectDmaBuf` or `ConnectDmaBufWithoutDevice` attaches that timeline.
The library creates the timelines and numbers the frames. An application whose GPU signals its own timelines
returns them in `DmaBufAllocation.AcquireTimeline` and `ReleaseTimeline`, and gives each frame its points with
`StampSyncPoints`, inside `FillDmaBuf` or before. On the consuming side a frame
carries `SyncTimeline` when the producer negotiated one.

Needs a kernel and driver with DRM syncobj timeline support, and `libdrm`
(`PipeWireVideoOutput.ExplicitSyncAvailable` says whether this machine has them). A consumer that does
not negotiate explicit sync still streams: the output offers a plain pool next to the synchronised one,
as upstream's `video-src-sync` does, and frames into it go out finished.

Nothing has to wait on the CPU for the GPU. A producer pushing frames (`TryBeginFrame`) reads the
frame's acquire point from `frame.Acquire`, has its GPU work signal it, and publishes with
`Publish(signalAcquire: false)`; the consumer's GPU waits for it. A consumer sets
`WaitAcquireOnGpu` and gets frames as they arrive, with `SyncTimeline.AcquireFd` and
`AcquirePoint` naming what its GPU waits for; it holds the frame (`frame.Hold()`) until that work
has run, and letting it go signals the release point.

## Renegotiating against a GStreamer producer

`RequestFormat` asks the peer to re-settle the link mid-stream. Against `pipewiresink` that wedges
the producer roughly a quarter of the time, and it does not recover.

The cause is in `pipewiresink`, not here: its `on_param_changed` blocks the PipeWire thread loop
until the gst buffer pool goes active again (`gstpipewiresink.c`), and the pool is only reactivated
from the streaming thread, which needs the loop lock the blocked callback is holding. What it looks
like from this side is a stream that goes to `Paused` and either stays there or returns to
`Streaming` and never delivers again. Measured on PipeWire 1.6.8: 4 stalls in 15 runs, with the
sink's `pipewire-main-l` thread parked in `__futex_wait` rather than `epoll_wait`, after logging the
removal of every buffer and nothing since.

This side stays healthy through it - the stream does not error, teardown completes, and the
connection keeps serving - which is what
`ARenegotiationAGstProducerMayNotAnswer_LeavesThisSideUsable` pins. Until upstream fixes it, treat
mid-stream renegotiation as something to do against producers you control.
