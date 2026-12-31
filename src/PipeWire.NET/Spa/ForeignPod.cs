#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
namespace PipeWire.NET.Spa;

/// <summary>Reads a pod another process sent, whose header is all that says how long it is.</summary>
internal static class ForeignPod
{
    // SAFETY: a pod from the library has the size its header gives, which is limited to what a message can hold.
    // The length of a message has 24 bits in the native protocol (pw_protocol_native_connection_get_next in connection.c).
    private const uint LargestMessage = 0xFFFFFF;

    /// <summary>The bytes of a pod with its header.</summary>
    /// <param name="pod">The pod, null when a parameter is withdrawn.</param>
    /// <returns>The bytes, none for null and for a size no message can have.</returns>
    /// <safety>
    /// The memory has the size its header gives, as libpipewire itself assumes of a pod it hands out, and stays as it is
    /// while the span is used.
    /// </safety>
    internal static unsafe ReadOnlySpan<byte> Bytes(spa_pod* pod)
    {
        unsafe
        {
            return pod is null || pod->size > LargestMessage
                ? []
                : new ReadOnlySpan<byte>(pod, sizeof(spa_pod) + (int)pod->size);
        }
    }

    /// <summary>The object in a pod, null when there is none or it cannot be read.</summary>
    /// <param name="pod">The pod.</param>
    /// <safety>As for <see cref="Bytes"/>.</safety>
    internal static unsafe SpaObject? Object(spa_pod* pod)
    {
        unsafe
        {
            return SpaPod.TryParse(Bytes(pod), out SpaValue? value) ? value as SpaObject : null;
        }
    }
}
