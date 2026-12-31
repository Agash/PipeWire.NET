# Changelog

## Unreleased

### What to change

Connecting and the graph:

| Before | Now |
| --- | --- |
| `context.StartOnFdAsync(fd)` | `context.StartAsync(socket)` |
| `context.LoadModule(name, args)` | `new PipeWireContext(...) { Modules = [new(name, args)] }` |
| `PipeWireContext.LibraryVersion`, `MinimumLibraryVersion` | `PipeWireLibrary.Version`, `MinimumVersion` |
| `EnterLoop`, `IterateLoop`, `LeaveLoop`, `LoopDescriptor` | `Enter`, `Dispatch`, `Leave` and `Descriptor` of `context.HostLoop` |
| `Action` and custom delegates as events | `EventHandler` and `EventHandler<T>` |
| `registry.WaitForInitialEnumerationAsync()` | `registry.ReadyAsync()` |
| `registry.BindNode(id)`, then `proxy.ReadyAsync()` | `await registry.BindAsync(node)`, and the same for each kind of object |
| `registry.CreateVirtualSink(...).With...().CreateAsync()`, `CreateLink(...)` builders | `CreateVirtualSinkAsync(description, new VirtualNodeOptions { ... })`, `CreateLinkAsync(output, input, new LinkOptions { ... })` |
| `RemoveLinkAsync(link)`, `DestroyGlobalAsync(id)` | `DestroyAsync(link)`, `DestroyAsync(id)` |
| `ReadModuleDetailsAsync(id)` | `ReadDetailsAsync(module)` |
| `graph.TryGetNode(id, out var node)` | `graph.GetNode(id)`, null when there is none |
| `IPipeWireObject`, `PipeWireObjectKind` | `PipeWireObject` and its derived types, matched with `is` |
| `node.NodeId`, `NodeName`, `NodeNick`, `port.PortDirection`, `ObjectSerial` and the like | `Id`, `Name`, `Nick`, `Direction`, `Serial` |
| `PipeWirePortDirection` | `SpaDirection` |
| `PipeWireKeys.PW_KEY_NODE_NAME` | `PipeWireKeys.NodeName` |
| `SpaAudioChannel.Fl`, `Lfe` | `FrontLeft`, `LowFrequency` |

Stores, devices and what a program publishes:

| Before | Now |
| --- | --- |
| `metadata.ClockRate`, `SetForcedRateAsync(0)` | `new PipeWireClockSettings(metadata)` with `Rate`, `ForceRateAsync` and `ReleaseRateAsync` |
| `metadata.DefaultAudioSink`, `SetDefaultAudioSinkAsync` | `new PipeWireDefaultDevices(metadata)` with `AudioSink`, `SetAudioSinkAsync` |
| `SpaObject` for device profiles and routes | `PipeWireProfile` and `PipeWireRoute` |
| `PipeWireNodeProvider.Create(...)`, then `ReadyAsync()` | `new PipeWireNodeProvider(...)`, then `PublishAsync()`; the same for devices and stores |
| `PipeWireNodeProvider.FromSpaFactory`, `PipeWireDeviceProvider.FromSpaFactory` | `PipeWirePluginProvider` |

Streams:

| Before | Now |
| --- | --- |
| `capture.FrameReady += (capture, frame) => ...` | `(sender, frame) => ...` |
| `FillSamples += (sender, samples, rate, channels, format) => ...`, `FillFrame += ...` | `FillSamples = buffer => ...`, `FillFrame = buffer => ...` |
| `AllocateDmaBuf`, `AllocateDmaBufSync`, `ReleaseDmaBuf` | An `IDmaBufAllocator` given to `ConnectDmaBuf` |
| `capture.HoldCurrentFrame()`, `SkipCurrentFrame()` | `frame.Hold()`, `frame.Skip()` |
| `frame.Clone()` | `frame.Copy()` |
| `Retention`, `TryGetFrame`, `TryGetBorrowedFrame` | `KeepLatestFrame` and `TryGetLatestFrame` |
| `PresentationTimestampNs`, `QueuedTimeNs`, `GraphTimeNs`, `DelayNs` | `frame.Timing`, whose values are `TimeSpan` |
| `frame.FrameCount` of audio | `SamplesPerChannel` |
| `GetHostPlane`, `GetHostStride`, `HostPlaneCount` | `GetPixels`, `GetStride`, `PixelPlaneCount` |
| `frame.HasCursor`, `Cursor` | `frame.TryGetCursor(out var cursor)` |
| `long` DRM modifiers and descriptors, `SafeDescriptorHandle` | `ulong` modifiers, `int` descriptors, `SafeFileHandle` |
| `int frameRate` | `VideoFrameRate`, which an `int` converts to |
| `NegotiatedPixelFormat` | `NegotiatedFormat?.PixelFormat` |
| `TriggerProcess()`, `TriggerProcessAndWaitAsync()` | `TriggerCycle()`, `RunCycleAsync()` |
| `DriveAt(interval)` | `DriveInterval = interval` |
| `SetRate(rate)` | `TrySetRate(rate)`, false while the stream has no rate to match |
| `PullMode`, `StayWithTheSource` | `Driver`, `EndsWithTarget` |
| `NextPresentationTimestampNs` | `NextPresentationTime` |

Filters:

| Before | Now |
| --- | --- |
| `PipeWireFilter.Create(...)` | `new PipeWireFilter(...)` |
| `AddMidiPort`, `AddUmpPort`, `AddControlPort`, `AddPort` | `AddEventPort(direction, name, format)` |
| `port.GetSamples(count)`, `GetPixels(width, height)` | `port.GetSamples(cycle)`, `GetPixels(cycle)`, with the cycle `ProcessCallback` gets |
| `port.ReadEvents()`, `WriteEvents(events)` | `foreach` over `ReadEvents(cycle)`, and `TryAdd` on `WriteEvents(cycle)`; neither allocates |
| `ConnectAsync(PipeWireFilterFlags)` | `ConnectAsync(new PipeWireFilterOptions { ... })` |

A project that turns on C# 15's memory safety rules sees which members are `unsafe`.

### Added

- The negotiated video format has the frame rate, the highest frame rate, and the colour range, matrix, transfer
  function, primaries and chroma position. An output offers them, and `HasVariableFrameRate` offers a rate the
  producer paces.
- `PipeWireVideoOutput.Transform` tells consumers how to turn the picture.
- `SpaChoice.OneOf`, `Between` and `AnyOf` build the choices of a format.
- `PipeWireInterfaces` has the names of the object types.
- `ProcessErrorCount` on `PipeWireNodeProvider`.

### Fixed

- `DriveInterval` set while the stream was starting could leave the timer off.
- A video output lost frames that were removed while they were written, and stamped synchronisation points late or not
  at all.
- `RequestFormat` on a DMA-BUF output went back to frames in memory, and the allocator got the size of the constructor
  after the size had changed.
- Descriptors of a frame that is held stay open when the producer replaces its buffers.
- Reading `IsDriving` or `IsLazy`, or triggering a cycle, while a stream connects no longer crashes the process.
- Waiting on a stream, a filter or an object to be created ends with an error when the daemon goes away.
- A context whose start failed loaded its modules a second time on the next attempt.
- Plugins of an exported device or node are unloaded when it goes.
- Removing a filter port cannot race a cycle that uses it, and a filter that runs on a trigger does.
- A client that binds a metadata store while it is cleared no longer sees half of its entries.
- An exported device or node answers a filtered request with the values the filter leaves, as PipeWire's own do.
- Arrays without entries and formats with a single settled choice are read.
