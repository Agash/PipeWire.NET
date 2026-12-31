#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.Versioning;

namespace PipeWire.NET.Interop;

/// <summary>Owns a <c>pw_filter</c>, whose listener <c>pw_filter_destroy</c> unlinks.</summary>
[SupportedOSPlatform("linux")]
internal sealed class PipeWireFilterHandle : PipeWireObjectHandle
{
    // SAFETY: the handle keeps the native object, and its memory for listeners, until it is destroyed under the
    // loop's lock.

    /// <safety>The object exists, and nothing else destroys it.</safety>
    internal unsafe PipeWireFilterHandle(
        pw_filter* native,
        PipeWireLoopHandle loop,
        PipeWireCoreHandle? core
    )
        : base((nint)native, loop, core) { }

    /// <safety>
    /// The pointer is valid while the handle is: the caller holds the loop's lock, or is on the loop.
    /// </safety>
    internal unsafe pw_filter* Filter => (pw_filter*)handle;

    /// <inheritdoc/>
    private protected override void Destroy()
    {
        unsafe
        {
            _ = Native.pw_filter_disconnect(Filter);
            Native.pw_filter_destroy(Filter);
        }
    }
}
