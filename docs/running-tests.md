# Running the tests

## Against your own session

`dotnet test --solution PipeWire.NET.slnx` works against a desktop session. Know what that costs: the daemon-facing tests create
nodes, write metadata, and in two cases change a sound card's profile and a route's mixer volume.
Each restores what it changed, but an interrupted run may not get that far.

## Against a private session

Preferred. It changes nothing of yours and starts from the same state every time:

```bash
dotnet build PipeWire.NET.slnx
dotnet run eng/Session.cs -- --without-hardware --null-audio -- \
  dotnet test --solution PipeWire.NET.slnx --no-build
```

`eng/Session.cs` runs any command in a PipeWire and WirePlumber of their own, with folders of their own for
the socket, configuration, state and data. WirePlumber keeps defaults, routes and profiles in its state
folder, so a separate socket alone would still write into the desktop's. `--without-hardware` leaves the
sound cards to the desktop session, and `--null-audio` adds null devices in their place.

On a machine with an older PipeWire, `eng/session/Dockerfile` has the current one; its first lines show
how to run a session in it.

## Everything

```bash
dotnet run eng/PatchPipeWire.cs
dotnet run eng/Verify.cs
```

`eng/Verify.cs` runs the whole suite on a machine with a desktop session: in private sessions, and in your
own session with its real devices. It fails on a failure, a skip, a test that ran nowhere, an object or
descriptor left behind, and a daemon error no test explains. During the desktop part your session runs the
patched PipeWire that `eng/PatchPipeWire.cs` built; `--stock-desktop` leaves it as it is.

## Categories

| Filter | Needs |
|---|---|
| `TestCategory!=Integration` | nothing |
| `TestCategory=Integration&TestCategory!=RequiresDaemon` | the runtime, no daemon |
| `TestCategory=RequiresDaemon` | a running PipeWire session |
| `TestCategory=RequiresGStreamer` | `gst-launch-1.0` with `pipewiresink` |
| `TestCategory=RequiresGpu` | a GPU that can import DMA-BUF |
| `TestCategory=PenTest` | a session of its own; `PWNET_PEN_SECONDS` to soak |
| `TestCategory=KillsTheDaemon` | a session you are willing to lose |

Stateful modules run with `--max-parallel-test-modules 1`. They share one graph, so running them
concurrently makes them fail on each other's changes instead of on defects.

Two categories are excluded from every ordinary leg and have to be asked for by name.

**`PenTest`** churns one session hard for seconds at a time - twelve contexts opening at once,
metadata written in a loop - so anything sharing that session fails on this traffic rather than on
anything of its own. Give it a session to itself.

**`KillsTheDaemon`** is the permission tests. On PipeWire 1.6.12 and earlier they can do what the name
says: withdrawing a client's read access makes `pw_global_update_permissions` destroy its resources while
walking the global's resource list, and `pw_impl_client_update_permissions` calls it while walking the
context's global list. A destroy can take other resources with it, and the global itself when the client
exported it, so the walks continue into freed memory. Everything after that in the same session fails to
connect. `eng/patches/libpipewire-permissions.patch` fixes it, and `eng/Verify.cs` runs the category against
a daemon that loads the patched library.

## External tools

Tests that cross-check against PipeWire's own tools resolve them through `PATH`. Override with
`PWNET_TEST_<TOOL>`, dashes as underscores, uppercased:

```bash
export PWNET_TEST_PW_DUMP=/opt/pipewire/bin/pw-dump
export PWNET_TEST_WPCTL=/opt/wireplumber/bin/wpctl
```

A missing tool skips its tests rather than failing them.

## Diagnosing a failure

The daemon's state at the time of failure is usually what you need:

```bash
pw-dump | head -400
wpctl status
pw-link -l -I
pw-metadata -n default
```

`eng/Session.cs` prints these when its command fails.
