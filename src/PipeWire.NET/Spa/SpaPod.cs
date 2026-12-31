using System.Runtime.InteropServices;

namespace PipeWire.NET.Spa;

/// <summary>
/// Reads and writes SPA POD wire format as <see cref="SpaValue"/> trees.
/// </summary>
/// <remarks>
/// <para>
/// The wire format is <c>[uint32 size][uint32 type][body]</c>, every pod padded to eight bytes.
/// Sizes on the wire come from the daemon and are treated as hostile throughout: a size larger than
/// the buffer, a negative remainder, or a nesting depth chosen to exhaust the stack all end as a
/// failed parse rather than an exception.
/// </para>
/// <para>
/// This is the whole-tree API, for parameters whose shape is not known ahead of time. Code that
/// knows exactly which fields it wants - stream format negotiation, for instance - uses the
/// internal reader and builder directly and never allocates a tree.
/// </para>
/// <para>
/// A note on byte order. Pods are native-endian: the protocol is a unix socket between processes
/// on one machine, and PipeWire swaps nothing anywhere - checked against its own connection.c
/// and pod headers, which memcpy structs and read fields directly. Every integer access here
/// therefore goes through <see cref="MemoryMarshal"/> reads and writes, which are native-endian
/// by construction, rather than spelling out an order. On today's little-endian targets the
/// bytes are identical either way; on a big-endian host this is the half that stays right.
/// </para>
/// </remarks>
public static class SpaPod
{
    /// <summary>
    /// How deeply values may nest before a pod is rejected.
    /// </summary>
    /// <remarks>
    /// Real parameters nest three or four deep. The limit exists so a pod crafted to nest thousands
    /// of times fails to parse instead of overflowing the stack, which no <see langword="catch"/> can recover.
    /// </remarks>
    public const int MaxDepth = 32;

    /// <summary>Parses one pod, including everything nested inside it.</summary>
    /// <param name="pod">The bytes, starting at the pod header.</param>
    /// <param name="value">The decoded value, or <see langword="null"/> when parsing failed.</param>
    /// <returns><see langword="false"/> if the bytes are not a well-formed pod.</returns>
    public static bool TryParse(ReadOnlySpan<byte> pod, out SpaValue? value)
    {
        value = null;
        return SpaPodParser.TryParseValue(pod, 0, out value, out _) && value is not null;
    }

    /// <summary>The number of bytes <see cref="TryWrite"/> needs, padding included.</summary>
    /// <param name="value">The value to measure.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public static int GetByteCount(SpaValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return SpaPodWriter.Measure(value);
    }

    /// <summary>Writes a value in wire format.</summary>
    /// <param name="value">The value to write.</param>
    /// <param name="destination">Where to write it; must be at least <see cref="GetByteCount"/> long.</param>
    /// <param name="written">How many bytes were written, padding included.</param>
    /// <returns><see langword="false"/> if <paramref name="destination"/> was too short.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public static bool TryWrite(SpaValue value, Span<byte> destination, out int written)
    {
        ArgumentNullException.ThrowIfNull(value);

        written = 0;
        int needed = GetByteCount(value);
        if (destination.Length < needed)
            return false;

        destination[..needed].Clear();
        written = SpaPodWriter.Write(value, destination);
        return true;
    }

    /// <summary>Writes a value in wire format into a new array.</summary>
    /// <param name="value">The value to write.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public static byte[] ToBytes(SpaValue value)
    {
        ArgumentNullException.ThrowIfNull(value);

        var buffer = new byte[GetByteCount(value)];
        TryWrite(value, buffer, out _);
        return buffer;
    }
}
