# Contributing

Thanks for your interest in PipeWire.NET.

## Building

```sh
dotnet build PipeWire.NET.slnx
dotnet test --solution PipeWire.NET.slnx --filter "TestCategory!=Integration"
```

The build treats warnings as errors and targets .NET 11 and .NET 10.

Integration tests need a running PipeWire daemon on Linux. Some use GStreamer to produce real
sources; install `gstreamer1.0-tools gstreamer1.0-plugins-base gstreamer1.0-plugins-good
gstreamer1.0-pipewire`. Tests tagged `RequiresGpu` need a DRM render node and are skipped otherwise.

## Generated bindings

Files under `src/PipeWire.NET/generated/` are produced by ClangSharp from the PipeWire headers
and are committed. Do not edit them by hand: change the generator in `generate/`, then run it on Linux with clang 23
installed.

```sh
dotnet tool restore
dotnet run generate/Generate.cs
```

`generate/inputs.json` pins the PipeWire and libdrm releases it downloads the headers of. CI fails if the committed
output does not match a fresh generation.

Hand-written code that extends the generated `Native` class lives in `src/PipeWire.NET/Interop/`,
outside the generated folder.

## Memory safety

An import whose arguments can corrupt memory is `unsafe` and says in `<safety>` what its caller has to
ensure. IDE0380 calls that modifier unnecessary on a marshalled import until the SDK ships Roslyn 5.13
(dotnet/roslyn#85842), so those files disable the rule in their first line. Take the line out when a
newer SDK builds without it, and keep the modifier.

## Pull requests

Keep changes focused. Make sure the build is clean and the non-integration tests pass. If you
change the native surface, regenerate and commit the bindings in the same PR.

## License

By contributing you agree that your contributions are licensed under the MIT License.

## House rules

- **Warnings are errors.** `TreatWarningsAsErrors` is on. Fix the diagnostic rather than suppressing
  it; a `NoWarn` or `#pragma` needs a comment saying why the rule genuinely does not apply.
- **Nullable reference types are enabled** everywhere. No `!` without a reason.
- **All I/O is async**, with a `CancellationToken` accepted and propagated. No `.Result`,
  `.GetAwaiter().GetResult()`, or `Thread.Sleep`.
- **Public API carries XML documentation.**
- **The package is trim- and AOT-clean.** `IsAotCompatible` is set, so the trim and AOT analyzers run
  on every build. Serialization goes through a source-generated `JsonSerializerContext`, never the
  reflection-based `JsonSerializer` overloads.

## Logging

Log through `[LoggerMessage]` methods with an explicit event id. Each area owns a block, and ids are
unique across the packages; `LoggingTests` checks both.

| Block | Area |
| --- | --- |
| 1000-1099 | `PipeWire.NET` context and loop |
| 1100-1199 | `PipeWireRegistry` |
| 1200-1299 | Graph proxies (node, device, metadata, port, link, client, profiler, security context) |
| 1300-1399 | `PipeWireFilter` |
| 1400-1499 | Graph providers (node, device, metadata) |
| 2000-2099 | `PipeWire.NET.Media` stream core |
| 2100-2199 | `PipeWireVideoCapture` |
| 2200-2299 | `PipeWireVideoOutput` |
| 2300-2399 | `PipeWireAudioCapture` |
| 2400-2499 | Video format and buffer negotiation |

## Tests

- Name tests `{Method}_{Scenario}_{ExpectedResult}`.
- Prefer the purpose-built MSTest assertions (`Assert.HasCount`, `Assert.Contains`,
  `Assert.AreSequenceEqual`) over hand-rolled equality checks. The analyzers will point you at them.
- No `Thread.Sleep`. Use `TaskCompletionSource`, channels, or a fake clock.
- New behaviour needs a test. Bug fixes need a test that fails before the fix.

## Commits and pull requests

Commit messages follow [Conventional Commits](https://www.conventionalcommits.org/en/v1.0.0/):

```
fix(media): keep the last frame when a stream pauses
```

Keep the subject under 50 characters and in the imperative mood. Add a body only when the reason for
the change would not be obvious to the next reader. Explain *why*, not *what*.

One logical change per commit. Rebase rather than merge when updating a branch.

## Code of conduct

This project follows the [Contributor Covenant](CODE_OF_CONDUCT.md). By participating you are
expected to uphold it.

## Reporting security issues

Please do not open a public issue. See [SECURITY.md](SECURITY.md).
