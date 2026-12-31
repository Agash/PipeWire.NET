using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;

namespace PipeWire.NET.Spa;

/// <summary>Makes a <see cref="SpaValue"/> of the bytes of a pod.</summary>
/// <remarks>
/// The bytes come from another process. A size that is too large, a remainder or a nesting without end all make the parse
/// fail, and none of them raises an exception.
/// </remarks>
internal static class SpaPodParser
{
    // SAFETY: every number is read from a span that is checked to hold it.

    /// <summary>The bytes in a Bytes pod, in place: events are read on the realtime thread, which must not allocate.</summary>
    /// <param name="pod">The pod.</param>
    /// <param name="bytes">The bytes, none when it is another pod.</param>
    /// <returns>Whether it is a Bytes pod that is all there.</returns>
    internal static bool TryReadBytes(ReadOnlySpan<byte> pod, out ReadOnlySpan<byte> bytes)
    {
        bytes = default;
        if (pod.Length < 8)
            return false;

        unsafe
        {
            uint size = MemoryMarshal.Read<uint>(pod);
            if (
                MemoryMarshal.Read<uint>(pod[4..]) != (uint)SpaType.Bytes
                || size > (uint)(pod.Length - 8)
            )
            {
                return false;
            }

            bytes = pod.Slice(8, (int)size);
            return true;
        }
    }

    internal static bool TryParseValue(
        ReadOnlySpan<byte> pod,
        int depth,
        out SpaValue? value,
        out int consumed
    )
    {
        value = null;
        consumed = 0;

        if (depth > SpaPod.MaxDepth || pod.Length < 8)
            return false;

        unsafe
        {
            uint size = MemoryMarshal.Read<uint>(pod);
            var type = (SpaType)MemoryMarshal.Read<uint>(pod[4..]);

            // The declared size is the daemon's word against the buffer we actually hold.
            if (size > (uint)(pod.Length - 8))
                return false;

            ReadOnlySpan<byte> body = pod.Slice(8, (int)size);
            if (!TryParseBody(type, body, depth, out value))
                return false;

            // Pods are padded to eight bytes when another follows. The last one in a buffer often is
            // not, so an unpadded tail is accepted too rather than rejecting a well-formed final pod.
            int unpadded = 8 + (int)size;
            int padded = SpaPodLayout.Pad(unpadded);

            if (padded <= pod.Length)
            {
                consumed = padded;
                return true;
            }

            if (unpadded <= pod.Length)
            {
                consumed = unpadded;
                return true;
            }
        }

        return false;
    }

    private static bool TryParseBody(
        SpaType type,
        ReadOnlySpan<byte> body,
        int depth,
        out SpaValue? value
    )
    {
        value = null;
        if (body.Length < SpaPodLayout.SmallestBody(type))
        {
            return false;
        }

        unsafe
        {
            switch (type)
            {
                case SpaType.None:
                    value = SpaNone.Instance;
                    return true;

                case SpaType.Bool:
                    value = new SpaBool(MemoryMarshal.Read<int>(body) != 0);
                    return true;

                case SpaType.Id:
                    value = new SpaId(SpaIdValue.FromRaw(MemoryMarshal.Read<uint>(body)));
                    return true;

                case SpaType.Int:
                    value = new SpaInt(MemoryMarshal.Read<int>(body));
                    return true;

                case SpaType.Long:
                    value = new SpaLong(MemoryMarshal.Read<long>(body));
                    return true;

                case SpaType.Float:
                    value = new SpaFloat(MemoryMarshal.Read<float>(body));
                    return true;

                case SpaType.Double:
                    value = new SpaDouble(MemoryMarshal.Read<double>(body));
                    return true;

                case SpaType.String:
                {
                    // Cut at the first NUL, not just the last byte. The size counts the terminator, but
                    // a padded or fixed-length producer can send several - trimming one then leaves
                    // embedded NULs in a C# string, which breaks equality and every later comparison.
                    int end = body.IndexOf((byte)0);
                    ReadOnlySpan<byte> text = end >= 0 ? body[..end] : body;
                    value = new SpaString(Encoding.UTF8.GetString(text));
                    return true;
                }

                case SpaType.Bytes:
                    value = new SpaBytes([.. body]);
                    return true;

                case SpaType.Rectangle:
                    value = new SpaRectangle(
                        MemoryMarshal.Read<uint>(body),
                        MemoryMarshal.Read<uint>(body[4..])
                    );
                    return true;

                case SpaType.Fraction:
                    value = new SpaFraction(
                        MemoryMarshal.Read<uint>(body),
                        MemoryMarshal.Read<uint>(body[4..])
                    );
                    return true;

                case SpaType.Bitmap:
                    value = new SpaBitmap([.. body]);
                    return true;

                case SpaType.Fd:
                    value = new SpaFd(MemoryMarshal.Read<long>(body));
                    return true;

                case SpaType.Pointer:
                {
                    // [uint32 type][uint32 padding][pointer], the pointer being native-word sized.
                    var pointerType = (SpaType)MemoryMarshal.Read<uint>(body);
                    ulong address =
                        IntPtr.Size == 8
                            ? MemoryMarshal.Read<ulong>(body[8..])
                            : MemoryMarshal.Read<uint>(body[8..]);
                    value = new SpaPointer(pointerType, address);
                    return true;
                }

                case SpaType.Array
                or SpaType.Struct
                or SpaType.Object
                or SpaType.Choice
                or SpaType.Sequence
                or SpaType.Pod:
                    return TryParseContainer(type, body, depth, out value);

                default:
                    // Deliberately not a failure: a newer daemon may send a type this version predates,
                    // and rejecting it would discard the whole enclosing object.
                    value = new SpaUnknown(type, [.. body]);
                    return true;
            }
        }
    }

    private static bool TryParseContainer(
        SpaType type,
        ReadOnlySpan<byte> body,
        int depth,
        out SpaValue? value
    )
    {
        switch (type)
        {
            case SpaType.Array:
                return TryParseArray(body, depth, out value);

            case SpaType.Struct:
                return TryParseStruct(body, depth, out value);

            case SpaType.Object:
                return TryParseObject(body, depth, out value);

            case SpaType.Choice:
                return TryParseChoice(body, depth, out value);

            case SpaType.Sequence:
                return TryParseSequence(body, depth, out value);

            default:
                value =
                    TryParseValue(body, depth + 1, out SpaValue? inner, out _) && inner is not null
                        ? new SpaNestedPod(inner)
                        : null;
                return value is not null;
        }
    }

    private static bool TryParseArray(ReadOnlySpan<byte> body, int depth, out SpaValue? value)
    {
        value = null;
        if (body.Length < 8)
        {
            return false;
        }

        unsafe
        {
            uint childSize = MemoryMarshal.Read<uint>(body);
            var childType = (SpaType)MemoryMarshal.Read<uint>(body[4..]);
            if (
                !TryParseChildren(
                    body[8..],
                    childSize,
                    childType,
                    required: 0,
                    depth,
                    out ImmutableArray<SpaValue> items
                )
            )
            {
                return false;
            }

            value = new SpaArray(childType, items);
        }

        return true;
    }

    private static bool TryParseChoice(ReadOnlySpan<byte> body, int depth, out SpaValue? value)
    {
        value = null;
        if (body.Length < 16)
        {
            return false;
        }

        unsafe
        {
            var kind = (SpaChoiceType)MemoryMarshal.Read<uint>(body);
            uint childSize = MemoryMarshal.Read<uint>(body[8..]);
            var childType = (SpaType)MemoryMarshal.Read<uint>(body[12..]);

            // The kind says how to read the positions: a Range is default, min and max. More values than it needs are
            // legal, and only the first ones count: spa_pod_choice_body_get_values clamps to the kind's maximum, and
            // spa_pod_object_fixate turns a choice into None by changing its type alone, so a settled format arrives as
            // None choices with all of the alternatives.
            if (
                !TryParseChildren(
                    body[16..],
                    childSize,
                    childType,
                    SpaChoice.RequiredCount(kind),
                    depth,
                    out ImmutableArray<SpaValue> alternatives
                )
            )
            {
                return false;
            }

            value = new SpaChoice(kind, childType, alternatives);
        }

        return true;
    }

    /// <summary>The values of an array or a choice, which follow each other without headers.</summary>
    /// <param name="body">The values.</param>
    /// <param name="childSize">The size the producer gives for each.</param>
    /// <param name="childType">The type the producer gives for all.</param>
    /// <param name="required">How many are needed and read, zero for all there are.</param>
    /// <param name="depth">How deep the array or choice is nested.</param>
    /// <param name="children">The values.</param>
    /// <returns>False when bytes are left over that are not a whole number of values of that type, or there are too few.</returns>
    private static bool TryParseChildren(
        ReadOnlySpan<byte> body,
        uint childSize,
        SpaType childType,
        int required,
        int depth,
        out ImmutableArray<SpaValue> children
    )
    {
        children = [];
        if (body.IsEmpty)
        {
            return true;
        }

        // All of this comes before the array is allocated: its length is what the producer implies.
        if (
            childSize == 0
            || childSize > (uint)body.Length
            || (uint)body.Length % childSize != 0
            || (SpaPodLayout.FixedBodySize(childType) is { } size && childSize != (uint)size)
        )
        {
            return false;
        }

        int count = body.Length / (int)childSize;
        if (count < required)
        {
            return false;
        }

        var parsed = new SpaValue[required > 0 ? required : count];
        for (int i = 0; i < parsed.Length; i++)
        {
            ReadOnlySpan<byte> item = body.Slice(i * (int)childSize, (int)childSize);
            if (!TryParseBody(childType, item, depth + 1, out SpaValue? child) || child is null)
            {
                return false;
            }

            parsed[i] = child;
        }

        children = ImmutableCollectionsMarshal.AsImmutableArray(parsed);
        return true;
    }

    private static bool TryParseStruct(ReadOnlySpan<byte> body, int depth, out SpaValue? value)
    {
        value = null;
        var fields = ImmutableArray.CreateBuilder<SpaValue>();

        int offset = 0;
        while (offset + 8 <= body.Length)
        {
            if (
                !TryParseValue(body[offset..], depth + 1, out SpaValue? field, out int consumed)
                || field is null
            )
                return false;
            if (consumed <= 0)
                return false;
            fields.Add(field);
            offset += consumed;
        }

        // Same rule as an object: the loop stops when fewer than a header remains, so a remainder is
        // a body that ended mid-field. Accepting it dropped the tail and reported success, which
        // reads downstream as a producer that simply sent fewer fields.
        if (offset != body.Length)
            return false;

        value = new SpaStruct(fields.ToImmutable());
        return true;
    }

    private static bool TryParseObject(ReadOnlySpan<byte> body, int depth, out SpaValue? value)
    {
        value = null;
        if (body.Length < 8)
            return false;

        unsafe
        {
            var objectType = (SpaType)MemoryMarshal.Read<uint>(body);
            var objectId = (SpaParamType)MemoryMarshal.Read<uint>(body[4..]);

            var properties = ImmutableArray.CreateBuilder<SpaPodProperty>();
            int offset = 8;
            while (offset + 16 <= body.Length)
            {
                uint key = MemoryMarshal.Read<uint>(body[offset..]);
                var flags = (SpaPodPropFlags)MemoryMarshal.Read<uint>(body[(offset + 4)..]);

                if (
                    !TryParseValue(
                        body[(offset + 8)..],
                        depth + 1,
                        out SpaValue? propertyValue,
                        out int consumed
                    )
                    || propertyValue is null
                    || consumed <= 0
                )
                {
                    return false;
                }

                properties.Add(new SpaPodProperty(SpaKey.FromRaw(key), flags, propertyValue));
                offset += 8 + consumed;
            }

            // The loop stops as soon as fewer than a property header remains, so anything left over is
            // a body that ended mid-property. Accepting it returned an object missing its last property
            // and reported success, which reads downstream as a producer that simply did not offer it.
            if (offset != body.Length)
                return false;

            value = new SpaObject(objectType, objectId, properties.ToImmutable());
        }

        return true;
    }

    private static bool TryParseSequence(ReadOnlySpan<byte> body, int depth, out SpaValue? value)
    {
        value = null;
        if (body.Length < 8)
            return false;

        unsafe
        {
            uint unit = MemoryMarshal.Read<uint>(body);
            var controls = ImmutableArray.CreateBuilder<SpaControl>();

            int offset = 8;
            while (offset + 16 <= body.Length)
            {
                uint controlOffset = MemoryMarshal.Read<uint>(body[offset..]);
                uint controlType = MemoryMarshal.Read<uint>(body[(offset + 4)..]);

                if (
                    !TryParseValue(
                        body[(offset + 8)..],
                        depth + 1,
                        out SpaValue? controlValue,
                        out int consumed
                    )
                    || controlValue is null
                    || consumed <= 0
                )
                {
                    return false;
                }

                controls.Add(
                    new SpaControl(controlOffset, (SpaControlType)controlType, controlValue)
                );
                offset += 8 + consumed;
            }

            if (offset != body.Length)
                return false;

            value = new SpaSequence(unit, controls.ToImmutable());
        }

        return true;
    }
}
