using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>
/// The daemon profiler, which reports graph timing.
/// </summary>
/// <remarks>
/// One per daemon, and it carries no properties. It exists to be bound to for the profiling data
/// it streams, which is how xruns and driver timing are measured.
/// </remarks>
[SupportedOSPlatform("linux")]
public sealed record PipeWireProfiler : PipeWireObject
{
    internal PipeWireProfiler(
        uint id,
        PipeWirePermissions permissions,
        uint interfaceVersion,
        PipeWireProperties properties
    )
        : base(id, permissions, interfaceVersion, properties) { }
}
