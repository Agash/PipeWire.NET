#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Graph;

/// <summary>A module, bound for as long as it takes to read what the registry does not say about it.</summary>
/// <remarks>
/// The registry announces the name of a module and little else. Its description, author, version, file name and arguments
/// only arrive here, so the registry binds a module when somebody asks for them.
/// </remarks>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1031",
    Justification = "An exception that leaves a native callback ends the process, so what the callback raised is recorded instead."
)]
internal sealed class PipeWireModuleProxy : PipeWireProxy
{
    // SAFETY: the callbacks are static functions, what PipeWire hands them is valid for the call, and the user
    // data is a handle that is freed after the listener is removed. A call reaches the proxy under the loop's
    // lock, while its handle is held, and strings and pods are pinned for it.
    internal PipeWireModuleProxy(PipeWireContext context, uint id, ILogger logger)
        : base(context, id, logger) { }

    /// <summary>The file the module was loaded from, null until the daemon has described it.</summary>
    internal string? FileName { get; private set; }

    /// <summary>The arguments the module was loaded with, null when there are none.</summary>
    internal string? Arguments { get; private set; }

    private protected override string InterfaceType => PipeWireInterfaces.Module;

    private protected override uint InterfaceVersion => NativeConstants.PW_VERSION_MODULE;

    private protected override int EventsSize
    {
        get
        {
            unsafe
            {
                return sizeof(pw_module_events);
            }
        }
    }

    private protected override unsafe void FillEvents(void* events)
    {
        unsafe
        {
            var table = (pw_module_events*)events;
            table->version = NativeConstants.PW_VERSION_MODULE_EVENTS;
            table->info = &OnInfoCallback;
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
            return Native.pw_module_add_listener(
                (pw_module*)proxy,
                hook,
                (pw_module_events*)events,
                data
            );
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnInfoCallback(void* data, pw_module_info* info)
    {
        unsafe
        {
            if (info is null || FromUserData<PipeWireModuleProxy>(data) is not { } self)
                return;

            try
            {
                self.FileName = DaemonText.String(info->filename);
                self.Arguments = DaemonText.String(info->args);
                self.ObserveProperties(info->props);
            }
            catch (Exception exception)
            {
                self.OnCallbackFaulted(exception);
            }
        }
    }
}
