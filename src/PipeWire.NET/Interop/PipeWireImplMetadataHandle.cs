#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.Versioning;

namespace PipeWire.NET.Interop;

/// <summary>Owns a <c>pw_impl_metadata</c>, a metadata store of this process, and the interface behind it.</summary>
[SupportedOSPlatform("linux")]
internal sealed class PipeWireImplMetadataHandle : PipeWireObjectHandle
{
    // SAFETY: the handle keeps the native object, and its memory for listeners, until it is destroyed under the
    // loop's lock.
    private readonly NativeInterface _served;

    /// <param name="metadata">The store. It stays the caller's when this throws, as the interface does.</param>
    /// <param name="loop">The loop it lives on.</param>
    /// <param name="served">What implements it.</param>
    /// <safety>The object exists, and nothing else destroys it.</safety>
    internal unsafe PipeWireImplMetadataHandle(
        pw_impl_metadata* metadata,
        PipeWireLoopHandle loop,
        NativeInterface served
    )
        : base((nint)metadata, loop, parent: null) => _served = served;

    /// <inheritdoc/>
    private protected override void Destroy()
    {
        unsafe
        {
            Native.pw_impl_metadata_destroy((pw_impl_metadata*)handle);
        }
    }

    /// <inheritdoc/>
    private protected override void Free() => _served.Dispose();
}
