#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.Versioning;

namespace PipeWire.NET.Interop;

/// <summary>Owns the <c>pw_context</c>.</summary>
/// <remarks>
/// The connection holds a reference on it, because <c>pw_context_destroy</c> disconnects every connection of the context.
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed class PipeWireContextHandle : PipeWireObjectHandle
{
    // SAFETY: the handle keeps the native object, and its memory for listeners, until it is destroyed under the
    // loop's lock.

    /// <safety>The object exists, and nothing else destroys it.</safety>
    internal unsafe PipeWireContextHandle(pw_context* native, PipeWireLoopHandle loop)
        : base((nint)native, loop, parent: null) { }

    /// <safety>
    /// The pointer is valid while the handle is: the caller holds the loop's lock, or is on the loop.
    /// </safety>
    internal unsafe pw_context* Context => (pw_context*)handle;

    /// <inheritdoc/>
    private protected override void Destroy()
    {
        unsafe
        {
            Native.pw_context_destroy(Context);
        }
    }
}
