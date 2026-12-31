# Serving: being an object in the graph

Reading the graph is the easy half. This page is the other one: publishing something other clients
see and use. It assumes [pipewire-concepts.md](pipewire-concepts.md);
[pipewire-roles.md](pipewire-roles.md) is the deep version of *why* this side is different in kind.

The short version: serving is not "creating an object". It is volunteering to **be** one. The daemon
publishes a global on your behalf, and from then on every other client's request against that global
arrives in your process and has to be answered. An object that is created but never served leaves
the daemon waiting on a server that does not exist.

## The four ways to put something in the graph

| You want | Reach for | You answer |
|---|---|---|
| To send or receive media | `PipeWireAudioCapture`, `PipeWireAudioOutput`, `PipeWireVideoCapture`, `PipeWireVideoOutput` | a fill or frame callback |
| Multi-port DSP inside the graph | `PipeWireFilter` | one process callback per cycle |
| A node whose behaviour `pw_stream` cannot express | `PipeWireNodeProvider` | the whole `spa_node` contract |
| A device with profiles and routes, or a metadata store | `PipeWireDeviceProvider`, `PipeWireMetadataProvider` | parameter and property requests |

The first row covers almost everything. A stream is not a lesser thing than an exported node -
`pw_stream` *is* an exported node, with libpipewire implementing the node contract for you.

## A sink other applications can play into

The simplest useful thing to publish, and it needs no callbacks at all: the daemon's
`support.null-audio-sink` factory provides the node, and you just ask for it.

Its ports arrive as separate globals shortly after the node, so wait for them before linking:

```csharp
PipeWireNode sink = await registry.CreateVirtualSinkAsync("My mix", cancellationToken: cancellationToken);

await registry.WaitUntilAsync(g => g.GetPortsForNode(sink.Id).Length == 4, cancellationToken);
```

A new audio node gets its `Props` from the session manager as WirePlumber notices it: the volume, mute
and channel map it stored for that name, or unity volumes. That write happens in WirePlumber's own time,
so values the application sets straight after creating the node can be overwritten.
`RestoresVolume = false` asks it not to (`state.restore-props`), as WirePlumber does for its own
ALSA and Bluetooth nodes.

`CreateVirtualSourceAsync` is the same factory with `media.class` set to `Audio/Source`, which is how a
virtual microphone is built. Both take `VirtualNodeOptions`:

```csharp
PipeWireNode node = await registry.CreateVirtualSinkAsync(
    "Monitor mix",
    new() { Name = "monitor_mix", Lingers = true },
    cancellationToken
);
```

`Lingers` keeps the node alive after your process disconnects. That is the right choice for a
routing setup meant to outlive the app and the wrong one for anything else: a lingering object
cannot be removed by disconnecting, only by destroying it explicitly. `registry.LingeringIds` lists
what you left behind.

## Producing media

`PipeWireVideoOutput` and `PipeWireAudioOutput` publish a node and ask you to fill each buffer. The
callback runs on the realtime thread, so it may not allocate, lock or block.

```csharp
await using var screen = new PipeWireVideoOutput(ctx, "sample_screen", 1280, 720);
screen.FillFrame = buffer =>
{
    Render(buffer.Pixels, buffer.Stride, buffer.Width, buffer.Height);
    return true;          // false publishes nothing this cycle
};

screen.Connect();
```

The span is the daemon's buffer, so writing it is the only copy. For GPU-resident sources there is
`ConnectDmaBuf`, covered in [streaming.md](streaming.md).

On Linux this is how you feed OBS: publish the node, then add a PipeWire video source in OBS. It is
the counterpart to Spout on Windows and Syphon on macOS.

## DSP inside the graph

`PipeWireFilter` is a node with the ports you add, scheduled in the graph like any other. Each kind of
port has what it carries:

| Port | Carries | In a cycle |
|---|---|---|
| `AddAudioPort` | one channel of 32-bit float samples | `GetSamples` |
| `AddVideoPort` | RGBA frames, a `Vector4` per pixel | `GetPixels` |
| `AddEventPort` | MIDI, UMP or control events | `ReadEvents`, `WriteEvents` |

```csharp
await using PipeWireFilter filter = new PipeWireFilter(ctx, "sample_gain");
PipeWireAudioPort input = filter.AddAudioPort(SpaDirection.Input, "in");
PipeWireAudioPort output = filter.AddAudioPort(SpaDirection.Output, "out");

filter.ProcessCallback = (_, cycle) =>
{
    Span<float> dry = input.GetSamples(cycle);
    Span<float> wet = output.GetSamples(cycle);
    for (int i = 0; i < Math.Min(dry.Length, wet.Length); i++)
        wet[i] = dry[i] * 0.5f;
};

await filter.ConnectAsync(cancellationToken: cancellationToken);
```

Buffers exist only once the ports are linked; until then the spans come back empty. `samples/`'s
`filter` command is this, wired to the default sink.

Ports can be added and removed while the filter runs, and `UpdateProperties` changes the properties of
the filter or of one port. `PipeWireFilterOptions` has the rest: driving the graph, waiting for
`TriggerCycle`, starting inactive, and processing on the loop thread, where a handler may allocate.

## A metadata store of your own

Metadata is how session-wide state is shared. Serving one means other clients read and write it
through you.

```csharp
await using var provider = new PipeWireMetadataProvider(ctx, "my-app-state");
provider.Set("some.key", "\"value\"", "Spa:String:JSON");
await provider.PublishAsync(cancellationToken);
```

One rule with teeth: **you cannot bind a proxy to a store this same connection serves.** The answer
would have to come from the process that is blocked waiting for it. `registry.BindMetadataAsync` refuses
that outright rather than hanging; read your own store through the provider you already hold.

## A device with profiles and routes

`PipeWireDeviceProvider` publishes a device that appears in a mixer alongside real hardware, with
the profiles and routes you answer with. It needs `libpipewire-module-client-device`, which
`client.conf` loads unless it has been turned off.

What it does *not* do is publish the device's child nodes. A real card announces its PCM nodes
through `object_info`, and each of those is a node implementation of its own. A device announcing no
objects is legal and selectable and carries no audio - for audio, use a virtual sink.

`PipeWirePluginProvider` publishes a device or node that a SPA plugin implements, such as the monitors
`api.v4l2.enum.udev` and `api.bluez5.enum.dbus`, which enumerate the hardware and create its nodes.

## Being the node yourself

`PipeWireNodeProvider` is the bottom of the stack: you implement the node, and the graph calls
*in* rather than out. Formats, buffer negotiation and the realtime contract are yours. Upstream's
`export-source` and `export-sink` examples are the same shape.

Reach for it when `pw_stream`'s policy is the thing in your way, and not before -
[pipewire-roles.md](pipewire-roles.md) is honest about what it costs.

If your node misses a cycle, say so. Nothing else can report it on your behalf, and a cycle that is
simply missing leaves the daemon's own accounting wrong - `pw-top` attributes it to nobody. The two
readings below then tell you what the graph is doing with the node, which are different questions:

```csharp
await using var node = new PipeWireNodeProvider(
    ctx, "my-source", PipeWireExportedFormat.AudioF32(48000, 2));

node.ProcessCallback = (self, data) =>
{
    int written = WriteTone(data, 48000, 2);

    // Nothing ready in time is an xrun, and only this node can report its own.
    if (written == 0) self.ReportXrun(trigger: TimeSpan.Zero, delay: TimeSpan.FromMicroseconds(250));

    return written;
};

await node.PublishAsync(cancellationToken);

if (!node.HasBeenScheduled)
{
    // Nothing is driving it: unlinked, or its peer is not running.
}
else if (!node.HasProcessed)
{
    // Cycles are arriving and the handler is producing nothing.
}
```

`ReportXrun` returns false when the graph installed no xrun callback, which is legal and means it
does not want them. Call it from inside the process callback, on the realtime thread, which is where
the graph expects its own callbacks to come from.

## Serving and consuming in one process

A served object owes the daemon prompt answers. If it shares a context with heavy consuming work,
your own slow work becomes its latency - this is the lesson WirePlumber learned and acted on, and it
retired its shared export core because of it. A process that serves something busy should serve it
on its own `PipeWireContext`. Serving one small metadata store beside your other work is fine.
