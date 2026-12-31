#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.Versioning;

namespace PipeWire.NET.Interop;

/// <summary>Owns a <c>pw_stream</c>.</summary>
/// <remarks>
/// The listener stays linked while the stream goes: the last state and the removal of its buffers are announced through it,
/// and <c>pw_stream_destroy</c> unlinks it.
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed class PipeWireStreamHandle : PipeWireObjectHandle
{
    // SAFETY: the handle keeps the native object, and its memory for listeners, until it is destroyed under the
    // loop's lock.

    /// <safety>The object exists, and nothing else destroys it.</safety>
    internal unsafe PipeWireStreamHandle(
        pw_stream* native,
        PipeWireLoopHandle loop,
        PipeWireCoreHandle? core
    )
        : base((nint)native, loop, core) { }

    /// <safety>
    /// The pointer is valid while the handle is: the caller holds the loop's lock, or is on the loop.
    /// </safety>
    internal unsafe pw_stream* Stream => (pw_stream*)handle;

    /// <inheritdoc/>
    private protected override void Destroy()
    {
        unsafe
        {
            _ = Native.pw_stream_disconnect(Stream);
            Native.pw_stream_destroy(Stream);
        }
    }
}
