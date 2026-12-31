#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.Versioning;

namespace PipeWire.NET.Interop;

/// <summary>Owns a <c>pw_proxy</c>.</summary>
/// <remarks>
/// <para>
/// <c>pw_proxy_destroy</c> asks the daemon to destroy the object if it still exists there, and must be called once. A handler
/// of <c>removed</c> therefore records the removal and leaves the proxy to this handle.
/// </para>
/// <para>
/// The listeners go first: <c>pw_proxy_destroy</c> leaves them linked, and the proxy can outlive the call when the library
/// itself still holds a reference.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed class PipeWireProxyHandle : PipeWireObjectHandle
{
    // SAFETY: the handle keeps the native object, and its memory for listeners, until it is destroyed under the
    // loop's lock.

    /// <safety>The object exists, and nothing else destroys it.</safety>
    internal unsafe PipeWireProxyHandle(
        pw_proxy* native,
        PipeWireLoopHandle loop,
        PipeWireCoreHandle? core
    )
        : base((nint)native, loop, core) { }

    /// <safety>
    /// The pointer is valid while the handle is: the caller holds the loop's lock, or is on the loop.
    /// </safety>
    internal unsafe pw_proxy* Proxy => (pw_proxy*)handle;

    /// <inheritdoc/>
    private protected override void Destroy()
    {
        unsafe
        {
            RemoveListeners();
            Native.pw_proxy_destroy(Proxy);
        }
    }
}
