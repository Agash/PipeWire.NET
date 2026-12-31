#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PipeWire.NET.Interop;

/// <summary>Owns one listener on a connection, which goes before the connection does.</summary>
[SupportedOSPlatform("linux")]
internal sealed class PipeWireCoreListenerHandle : PipeWireObjectHandle
{
    // SAFETY: the handle keeps the native object, and its memory for listeners, until it is destroyed under the
    // loop's lock.
    private GCHandle _owner;

    /// <param name="loop">The loop of the connection.</param>
    /// <param name="core">The connection.</param>
    internal PipeWireCoreListenerHandle(PipeWireLoopHandle loop, PipeWireCoreHandle core)
        : base(core.DangerousGetHandle(), loop, core) { }

    /// <summary>Attaches the listener, under the loop lock.</summary>
    /// <param name="done">Called for every answered sync.</param>
    /// <param name="error">Called for every error the daemon reports to this client.</param>
    /// <param name="owner">
    /// What the callbacks find by their data. It is held strongly until the listener goes: while the daemon works on a
    /// request, nothing else may refer to it.
    /// </param>
    /// <exception cref="PipeWireInteropException">The connection takes no listener.</exception>
    /// <safety>The functions take the owner's handle as their data, and let no exception out.</safety>
    internal unsafe void Attach(
        delegate* unmanaged[Cdecl]<void*, uint, int, void> done,
        delegate* unmanaged[Cdecl]<void*, uint, int, int, sbyte*, void> error,
        object owner
    )
    {
        unsafe
        {
            _owner = GCHandle.Alloc(owner);
            var events = (pw_core_events*)AllocateListener(
                (nuint)sizeof(pw_core_events),
                out spa_hook* hook
            );
            events->version = NativeConstants.PW_VERSION_CORE_EVENTS;
            events->done = done;
            events->error = error;
            int result = Native.pw_core_add_listener(
                (pw_core*)handle,
                hook,
                events,
                (void*)GCHandle.ToIntPtr(_owner)
            );
            if (result < 0)
            {
                throw new PipeWireInteropException("pw_core_add_listener", result);
            }
        }
    }

    /// <inheritdoc/>
    private protected override void Destroy() => RemoveListeners();

    /// <inheritdoc/>
    private protected override void Free()
    {
        if (_owner.IsAllocated)
        {
            unsafe
            {
                _owner.Free();
            }
        }
    }
}
