#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace PipeWire.NET.Media;

/// <summary>Parameters as the array of pods a native call takes, in memory the collector does not move.</summary>
/// <remarks>
/// The pods are in the arrays of this object, so the object has to outlive the call that reads them: follow the call with
/// <see cref="GC.KeepAlive"/>.
/// </remarks>
internal sealed class NativePods
{
    // SAFETY: the pods and the pointers to them are in pinned arrays of this object, which the caller keeps alive
    // over the call.
    private readonly byte[] _bytes;
    private readonly nint[] _starts;

    /// <param name="parameters">The parameters.</param>
    internal NativePods(ImmutableArray<SpaObject> parameters)
    {
        int size = 0;
        foreach (SpaObject parameter in parameters)
        {
            size = checked(size + SpaPod.GetByteCount(parameter));
        }

        _bytes = GC.AllocateArray<byte>(size, pinned: true);
        _starts = GC.AllocateArray<nint>(parameters.Length, pinned: true);
        int used = 0;
        for (int i = 0; i < parameters.Length; i++)
        {
            unsafe
            {
                _starts[i] = Marshal.UnsafeAddrOfPinnedArrayElement(_bytes, used);
            }

            _ = SpaPod.TryWrite(parameters[i], _bytes.AsSpan(used), out int written);
            used += written;
        }
    }

    /// <summary>Gets how many there are.</summary>
    internal uint Count => (uint)_starts.Length;

    /// <summary>Gets the pods, valid while this object is alive.</summary>
    /// <safety>
    /// The pointer is valid while this object is: follow the call that uses it with <see cref="GC.KeepAlive"/>.
    /// </safety>
    internal unsafe spa_pod** Pointer
    {
        get
        {
            unsafe
            {
                return (spa_pod**)Marshal.UnsafeAddrOfPinnedArrayElement(_starts, 0);
            }
        }
    }
}
