# PipeWire.NET

[![NuGet](https://img.shields.io/nuget/v/PipeWire.NET.svg)](https://www.nuget.org/packages/PipeWire.NET)
[![build](https://github.com/Agash/PipeWire.NET/actions/workflows/build.yml/badge.svg)](https://github.com/Agash/PipeWire.NET/actions/workflows/build.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

.NET bindings for [PipeWire](https://pipewire.org), the audio and video graph on modern Linux
desktops. Read and route the graph, control volumes and devices, capture and publish audio and
video, run DSP inside the graph, or publish virtual devices of your own.

> **Alpha.** Early and working, but largely untested in the wild and rough in places. Try it and
> file issues; expect breaking changes before 1.0.

## Install

```sh
dotnet add package PipeWire.NET          # graph, control, serving, SPA pods
dotnet add package PipeWire.NET.Media    # audio and video streams
dotnet add package PipeWire.NET.Portal   # ScreenCast and Camera portals (Wayland, Flatpak)
```

## Hello, graph

```csharp
await using var ctx = new PipeWireContext();
await ctx.StartAsync();

await using var registry = new PipeWireRegistry(ctx);
await registry.ReadyAsync();

foreach (PipeWireNode node in registry.Nodes)
    Console.WriteLine($"[{node.Id}] {node.Description} ({node.MediaClass})");
```

A `PipeWireContext` is one connection and one event loop thread; a `PipeWireRegistry` keeps a live
snapshot of what the daemon has.

**New here?** [docs/quickstart.md](docs/quickstart.md) takes you from an empty project to reading the
graph, changing a volume, capturing audio and publishing a node, picking up the concepts on the way.
[docs/pipewire-concepts.md](docs/pipewire-concepts.md) is the model on its own.

## What you can do

| | Start here |
|---|---|
| List what exists, watch it change | `PipeWireRegistry`, below |
| Set a volume, switch a card profile, read session defaults | [one object at a time](#acting-on-one-object) |
| Capture or publish audio and video | [streams](#streaming), [docs/streaming.md](docs/streaming.md) |
| Keep video on the GPU, hold frames, push from your own thread | [docs/streaming.md](docs/streaming.md#zero-copy) |
| Run DSP in the graph, publish a virtual device | [docs/serving.md](docs/serving.md) |
| Work out which type you want | [docs/choosing-a-type.md](docs/choosing-a-type.md) |

The rule the API turns on: are you *reading somebody else's* object, or *being* one? Those are
different types with different suffixes, and picking wrong compiles and then does nothing you
wanted. [docs/choosing-a-type.md](docs/choosing-a-type.md) is one table per case.

## Requirements

|          |                                                                      |
| -------- | -------------------------------------------------------------------- |
| OS       | Linux (x64 / arm64)                                                  |
| Runtime  | `libpipewire-0.3.so.0` (ships with any PipeWire install)             |
| PipeWire | Bindings generated against 1.6.12; see [version policy](#pipewire-version-policy) |
| Daemon   | A running PipeWire daemon plus a session manager such as WirePlumber |
| .NET     | .NET 11, or .NET 10                                                  |

```sh
sudo apt-get install pipewire wireplumber     # Debian / Ubuntu
sudo dnf install pipewire wireplumber          # Fedora
sudo pacman -S pipewire wireplumber            # Arch
```

The packages are Native AOT compatible, and CI publishes and runs the sample as AOT on every build.

## Reading the graph

`registry.Current` is an immutable snapshot: nodes, ports, links, devices, clients, metadata. Read
it for point queries, or consume `WatchAsync` for one snapshot per change.

```csharp
await foreach (PipeWireGraphSnapshot graph in registry.WatchAsync(cancellationToken))
{
    foreach (PipeWireNode node in graph.Nodes)
        Console.WriteLine($"[{graph.Version}] [{node.Id}] {node.Description}");
}
```

To wait for something to appear, `WaitForAsync` returns it once a snapshot has it, and
`WaitUntilAsync` returns the first snapshot a condition holds for:

```csharp
PipeWireNode mic = await registry.WaitForAsync(
    g => g.Nodes.FirstOrDefault(n => n.Name == "alsa_input.usb-mic"),
    cancellationToken);
```

### Connecting over a portal fd

A sandboxed client may not see the daemon socket. xdg-desktop-portal's ScreenCast
`OpenPipeWireRemote` returns a socket fd already connected to the daemon, restricted to what the
user granted. The handle is borrowed: the library duplicates it close-on-exec, as PipeWire does
itself, and yours stays open.

`PipeWire.NET.Portal` runs the portal's flows over D-Bus and hands back that descriptor:

```csharp
await using ScreenCastPortal portal = await ScreenCastPortal.ConnectAsync();
await using ScreenCastSession session = await portal.StartAsync(new() { Sources = ScreenCastSources.Monitor });
using SafeHandle remote = await session.OpenPipeWireRemoteAsync();

await using var ctx = new PipeWireContext();
await ctx.StartAsync(remote, cancellationToken);
// session.Streams[0].NodeId is the node to capture
```

`CameraPortal.OpenCameraRemoteAsync` does the same for cameras. A descriptor from elsewhere goes in
as any `SafeHandle`.

## Acting on one object

Bind a proxy to act on one object: volumes and mutes on nodes, profiles and routes on devices,
permissions on clients, defaults and clock on metadata.

```csharp
await using PipeWireNodeProxy node = await registry.BindAsync(speaker, cancellationToken);

float? volume = await node.GetVolumeAsync(cancellationToken);
bool? muted = await node.GetMutedAsync(cancellationToken);
Console.WriteLine($"volume {volume}, muted {muted}");

await node.SetVolumeAsync(0.5f, cancellationToken);
await node.SetMutedAsync(false, cancellationToken);
```

Device routes and profiles work the same way through a bound device:

```csharp
await using PipeWireDeviceProxy device = await registry.BindAsync(card, cancellationToken);

foreach (PipeWireRoute route in await device.EnumerateRoutesAsync(cancellationToken))
    Console.WriteLine($"{route.Description}: {route.Availability}");
```

The session manager keeps the default devices in the `default` metadata store, and the daemon keeps the graph's clock
in `settings`. A session without a session manager has no `default` store:

```csharp
PipeWireMetadataProxy? store = await registry.BindMetadataAsync("default", cancellationToken);
if (store is not null)
{
    await using (store)
    {
        var devices = new PipeWireDefaultDevices(store);
        Console.WriteLine($"sink: {devices.AudioSink}, source: {devices.AudioSource}");
    }
}

PipeWireMetadataProxy? settings = await registry.BindMetadataAsync("settings", cancellationToken);
if (settings is not null)
{
    await using (settings)
    {
        var clock = new PipeWireClockSettings(settings);
        Console.WriteLine($"{clock.Rate} Hz, {clock.Quantum} samples a cycle");
    }
}
```

## Linking

```csharp
// Output port first, input port second.
PipeWireLink link = await registry.CreateLinkAsync(output, input, cancellationToken: cancellationToken);

await registry.DestroyAsync(link, cancellationToken);
```

`LinkOptions.IsPassive` makes a link follow the graph without forcing the nodes active. Most applications
never call this: routing is the session manager's job, as
[docs/pipewire-concepts.md](docs/pipewire-concepts.md) explains.

## Streaming

Capture reads from a node; output publishes one. Both take a target node id or name, or let the
session manager choose.

```csharp
await using var capture = new PipeWireAudioCapture(ctx);
capture.FrameReady += (_, frame) =>
    Console.WriteLine($"{frame.SampleRate} Hz {frame.Channels}ch {frame.Format}");

capture.Connect();
```

```csharp
await using var output = new PipeWireAudioOutput(ctx, "sample_synth");
output.FillSamples = buffer =>
{
    // The byte count written; 0 publishes silence.
    return WriteTone(buffer.Samples, buffer.SampleRate, buffer.Channels);
};

output.Connect();
```

Video is the same shape:

```csharp
await using var camera = new PipeWireVideoCapture(ctx);
camera.FrameReady += (_, frame) =>
    Console.WriteLine($"{frame.Width}x{frame.Height} {frame.Format}");

camera.Connect();   // auto-selects the default video source
```

```csharp
await using var screen = new PipeWireVideoOutput(ctx, "sample_screen", 1280, 720);
screen.FillFrame = buffer =>
{
    Render(buffer.Pixels, buffer.Stride, buffer.Width, buffer.Height);
    return true;          // false publishes nothing this cycle
};

screen.Connect();
```

Frames are `ref struct`s delivered on the loop thread and valid only for the handler. `Hold` keeps a
video frame's buffer longer, `Copy` copies it. A frame carries the pixels or samples, the negotiated
format, the backing memory and its timing. Fill callbacks write straight into the daemon's buffer, so there is no intermediate
copy, and capture can take DMA-BUF buffers for GPU sources.

[docs/streaming.md](docs/streaming.md) covers timestamps and A/V sync, DMA-BUF, explicit sync and
multi-GPU device negotiation.

### Screen capture on Wayland

This library does not talk to Wayland. Screen capture goes through the
`org.freedesktop.portal.ScreenCast` portal, which returns a node id after the user grants
permission ([Connecting over a portal fd](#connecting-over-a-portal-fd)); pass it to
`PipeWireVideoCapture.Connect(PipeWireTarget.Id(nodeId))` and it behaves like any other source.
`ScreenCastRequest.Persistence` and `RestoreToken` share the same sources again without asking.

## Serving

Publishing something other clients use - a virtual sink, a DSP node, a device, a metadata store - is
its own guide: [docs/serving.md](docs/serving.md). The shortest example is a sink other applications
can play into, which needs no callbacks at all:

```csharp
PipeWireNode sink = await registry.CreateVirtualSinkAsync("My mix", cancellationToken: cancellationToken);
```

## SPA pods

Everything configurable on a node, port or device is a parameter, and every parameter is a SPA pod.
`SpaPod` parses and writes the value model (`SpaInt`, `SpaString`, `SpaObject`, `SpaChoice` and the
rest); [docs/parameters-and-pods.md](docs/parameters-and-pods.md) covers reading a device's routes,
what a `SpaChoice` means during negotiation, and writing one back.

```csharp
byte[] bytes = SpaPod.ToBytes(new SpaInt(48000));
if (SpaPod.TryParse(bytes, out SpaValue? value) && value is SpaInt rate)
    Console.WriteLine(rate.Value);
```

## Sample app

`samples/PipeWire.NET.SampleConsole` is a small CLI over the packages, and the quickest way to see
whether your machine is set up.

```sh
dotnet run --project samples/PipeWire.NET.SampleConsole -- list
dotnet run --project samples/PipeWire.NET.SampleConsole -- monitor
dotnet run --project samples/PipeWire.NET.SampleConsole -- volume alsa_output.pci --set 0.5
dotnet run --project samples/PipeWire.NET.SampleConsole -- defaults
dotnet run --project samples/PipeWire.NET.SampleConsole -- capture-audio --seconds 5
dotnet run --project samples/PipeWire.NET.SampleConsole -- capture-video --seconds 5
dotnet run --project samples/PipeWire.NET.SampleConsole -- filter --seconds 8
dotnet run --project samples/PipeWire.NET.SampleConsole -- serve
dotnet run --project samples/PipeWire.NET.SampleConsole -- portal
dotnet run --project samples/PipeWire.NET.SampleConsole -- screencast
```

`filter` plays a quiet generated tone through a gain node into the default sink; `serve` publishes a
virtual source until Ctrl+C.

## Documentation

**Start here**

| | |
|---|---|
| [quickstart.md](docs/quickstart.md) | empty project to working program, with the concepts as you need them |
| [pipewire-concepts.md](docs/pipewire-concepts.md) | the graph model in ten minutes, if PipeWire is new to you |
| [choosing-a-type.md](docs/choosing-a-type.md) | which type to reach for, per task, with upstream's name for each |
| [troubleshooting.md](docs/troubleshooting.md) | symptoms and what they usually mean |

**Going further**

| | |
|---|---|
| [threading-and-lifetimes.md](docs/threading-and-lifetimes.md) | callback threading, the realtime contract, disposal, lingering objects |
| [parameters-and-pods.md](docs/parameters-and-pods.md) | reading and writing parameters: routes, profiles, formats |
| [streaming.md](docs/streaming.md) | frame timing, A/V sync, DMA-BUF, explicit sync |
| [serving.md](docs/serving.md) | publishing nodes, devices, filters and metadata |
| [pipewire-roles.md](docs/pipewire-roles.md) | consuming versus being an object, and what serving costs |
| [running-tests.md](docs/running-tests.md) | the test categories and what each one needs |

Upstream's own [Overview](https://docs.pipewire.org/page_overview.html) and
[API tutorial](https://docs.pipewire.org/page_tutorial.html) are the reference for the C API these
bindings cover.

## How it is built

[ClangSharp](https://github.com/dotnet/ClangSharp) produces the low-level bindings in
`src/PipeWire.NET/generated/` from the headers of one PipeWire release, which `generate/inputs.json` pins.
They are committed, so a build never runs the generator. The types on top (context, registry, proxies,
providers, streams, filters and the SPA pod codec) are ordinary C#.

After changing the pinned release or the generator, on Linux with clang 23:

```sh
dotnet tool restore
dotnet run generate/Generate.cs
```

CI regenerates them and fails if the committed files differ.

### PipeWire version policy

`dotnet run eng/Verify.cs` runs every test on a desktop machine with the pinned release. CI runs
the daemon tests in a Debian testing container, which has the current release.

Older daemons are not rejected and should mostly work: the library binds a small, long-stable part
of the protocol. What an older daemon can lack is usually a whole interface, and binding one that is
not there fails at the bind rather than silently misbehaving. If you need a specific older release
supported, open an issue with the version.

## Testing

```sh
dotnet test --solution PipeWire.NET.slnx --filter "TestCategory!=Integration"     # pure logic, runs anywhere
dotnet test --solution PipeWire.NET.slnx --filter "TestCategory=Integration"      # needs a running daemon
```

Integration tests run against a live daemon, some of them driving real producers through GStreamer.
[docs/running-tests.md](docs/running-tests.md) lists every category and what it needs.

## License

MIT, see [LICENSE](LICENSE). PipeWire is MIT licensed and is not redistributed here.
