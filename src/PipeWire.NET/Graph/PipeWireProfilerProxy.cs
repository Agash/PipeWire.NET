#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Graph;

/// <summary>
/// Receives the daemon's profiling reports.
/// </summary>
/// <remarks>
/// Each report carries the driver's clock, the quantum, and per-node timings for the cycle. The
/// daemon serves only the first client to subscribe, so hold this no longer than needed.
/// </remarks>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1003",
    Justification = "The event hands over one value, and EventHandler<T> takes any type: a class around it would only be unwrapped again."
)]
[SuppressMessage(
    "Design",
    "CA1031",
    Justification = "An exception that leaves a native callback ends the process, so what the callback raised is recorded instead."
)]
public sealed partial class PipeWireProfilerProxy : PipeWireProxy
{
    // SAFETY: the callbacks are static functions, what PipeWire hands them is valid for the call, and the user
    // data is a handle that is freed after the listener is removed. A call reaches the proxy under the loop's
    // lock, while its handle is held, and strings and pods are pinned for it.
    private readonly ILogger _logger;

    internal PipeWireProfilerProxy(PipeWireContext context, uint id, ILogger logger)
        : base(context, id, logger)
    {
        _logger = logger;
        LoadProfilerModule(context);
    }

    /// <summary>
    /// Raised for each report, on the loop thread.
    /// </summary>
    /// <remarks>
    /// The report as the daemon sent it. Its shape changes between versions, so it is not modelled
    /// further; read the fields you need out of the object.
    /// </remarks>
    public event EventHandler<SpaObject>? ProfileReceived;

    private protected override string InterfaceType => PipeWireInterfaces.Profiler;

    private protected override uint InterfaceVersion => NativeConstants.PW_VERSION_PROFILER;

    private protected override int EventsSize
    {
        get
        {
            unsafe
            {
                return sizeof(pw_profiler_events);
            }
        }
    }

    /// <summary>Reads a report: a struct of Profiler objects, one for each driver in the cycle, or one such object.</summary>
    /// <param name="pod">The report.</param>
    /// <returns>The objects, none when it is not a report.</returns>
    /// <safety>As for <see cref="ForeignPod.Bytes"/>.</safety>
    internal static unsafe ImmutableArray<SpaObject> ParseReport(spa_pod* pod)
    {
        unsafe
        {
            _ = SpaPod.TryParse(ForeignPod.Bytes(pod), out SpaValue? value);
            return value switch
            {
                SpaObject one => [one],
                SpaStruct several => [.. several.Fields.OfType<SpaObject>()],
                _ => [],
            };
        }
    }

    private protected override unsafe void FillEvents(void* events)
    {
        unsafe
        {
            var table = (pw_profiler_events*)events;
            table->version = NativeConstants.PW_VERSION_PROFILER_EVENTS;
            table->profile = &OnProfileCallback;
        }
    }

    private protected override unsafe int AddListener(
        void* proxy,
        spa_hook* hook,
        void* events,
        void* data
    )
    {
        unsafe
        {
            return Native.pw_profiler_add_listener(
                (pw_profiler*)proxy,
                hook,
                (pw_profiler_events*)events,
                data
            );
        }
    }

    /// <summary>Loads the module that knows the profiler's protocol, without which the bind fails.</summary>
    /// <remarks>No configuration loads it, which is why pw-top does the same. Loading it again is harmless.</remarks>
    private static void LoadProfilerModule(PipeWireContext ctx)
    {
        ReadOnlySpan<byte> name = "libpipewire-module-profiler\0"u8;
        using (ctx.Lock())
        {
            unsafe
            {
                fixed (byte* n = name)
                {
                    _ = Native.pw_context_load_module(
                        ctx.ContextHandle,
                        (sbyte*)n,
                        args: null,
                        properties: null
                    );
                }
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnProfileCallback(void* data, spa_pod* pod)
    {
        unsafe
        {
            if (pod is null || FromUserData<PipeWireProfilerProxy>(data) is not { } self)
            {
                return;
            }

            try
            {
                ImmutableArray<SpaObject> reports = ParseReport(pod);
                if (reports.IsEmpty)
                {
                    self.LogUnparsedReport(pod->size);
                    return;
                }

                foreach (SpaObject report in reports)
                {
                    self.Raise(self.ProfileReceived, report);
                }
            }
            catch (Exception exception)
            {
                self.OnCallbackFaulted(exception);
            }
        }
    }

    [LoggerMessage(
        EventId = 1260,
        Level = LogLevel.Warning,
        Message = "a profiler report of {Size} bytes did not parse as an object"
    )]
    private partial void LogUnparsedReport(uint size);
}
