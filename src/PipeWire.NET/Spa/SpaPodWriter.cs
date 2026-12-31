using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;

namespace PipeWire.NET.Spa;

/// <summary>Writes a <see cref="SpaValue"/> as the bytes of a pod.</summary>
internal static class SpaPodWriter
{
    // SAFETY: the number is copied as bytes, into a span that is checked to have room.
    // The size and the type.
    private const int Header = 2 * sizeof(uint);

    /// <summary>The bytes a value takes with its header and its padding.</summary>
    /// <param name="value">The value.</param>
    internal static int Measure(SpaValue value) =>
        SpaPodLayout.Pad(checked(Header + MeasureBody(value)));

    /// <summary>Writes a value with its header and its padding.</summary>
    /// <param name="value">The value.</param>
    /// <param name="destination">Cleared memory with room for it (<see cref="Measure"/>).</param>
    /// <returns>The bytes it took.</returns>
    internal static int Write(SpaValue value, Span<byte> destination)
    {
        int size = WriteBody(value, destination[Header..]);
        Put(destination, 0, (uint)size);
        Put(destination, 4, (uint)value.Type);
        return SpaPodLayout.Pad(Header + size);
    }

    // Checked: a tree parsed from a large pod can multiply an item count by a size past int.MaxValue.
    private static int MeasureBody(SpaValue value) =>
        checked(
            value switch
            {
                SpaString text => Encoding.UTF8.GetByteCount(text.Value) + 1,
                SpaBytes bytes => bytes.Value.Length,
                SpaBitmap bitmap => bitmap.Bits.Length,
                SpaPointer => 8 + IntPtr.Size,
                SpaArray array => 8
                    + (array.Items.Length * MeasureChild(array.ChildType, array.Items)),
                SpaChoice choice => 16
                    + (
                        choice.Alternatives.Length
                        * MeasureChild(choice.ChildType, choice.Alternatives)
                    ),
                SpaStruct fields => Sum(fields.Fields, Measure),
                SpaObject described => 8
                    + Sum(described.Properties, property => 8 + Measure(property.Value)),
                SpaSequence sequence => 8
                    + Sum(sequence.Controls, control => 8 + Measure(control.Value)),
                SpaNestedPod nested => Measure(nested.Value),
                SpaUnknown unknown => unknown.Body.Length,
                _ => SpaPodLayout.FixedBodySize(value.Type)
                    ?? throw new NotSupportedException($"No size for a {value.Type} value."),
            }
        );

    private static int Sum<T>(ImmutableArray<T> items, Func<T, int> measure)
    {
        int total = 0;
        foreach (T item in items)
        {
            total = checked(total + measure(item));
        }

        return total;
    }

    // Arrays and choices give one size for all of their values, also when they have none.
    private static int MeasureChild(SpaType type, ImmutableArray<SpaValue> children)
    {
        if (SpaPodLayout.FixedBodySize(type) is { } size)
        {
            return size;
        }

        int largest = 0;
        foreach (SpaValue child in children)
        {
            largest = Math.Max(largest, MeasureBody(child));
        }

        return largest;
    }

    /// <summary>Writes what follows the header, and returns its size without padding.</summary>
    private static int WriteBody(SpaValue value, Span<byte> body)
    {
        switch (value)
        {
            case SpaNone:
                return 0;
            case SpaBool flag:
                return Put(body, 0, flag.Value ? 1 : 0);
            case SpaId id:
                return Put(body, 0, id.Value.Value);
            case SpaInt number:
                return Put(body, 0, number.Value);
            case SpaLong number:
                return Put(body, 0, number.Value);
            case SpaFloat number:
                return Put(body, 0, number.Value);
            case SpaDouble number:
                return Put(body, 0, number.Value);
            case SpaFd descriptor:
                return Put(body, 0, descriptor.Value);
            case SpaRectangle rectangle:
                Put(body, 0, rectangle.Width);
                return Put(body, 4, rectangle.Height);
            case SpaFraction fraction:
                Put(body, 0, fraction.Numerator);
                return Put(body, 4, fraction.Denominator);
            case SpaPointer pointer:
                Put(body, 0, (uint)pointer.PointerType);
                return Put(body, 8, (nuint)pointer.Address);
            case SpaString text:
                // The memory was cleared, so the NUL is there.
                return Encoding.UTF8.GetBytes(text.Value, body) + 1;
            case SpaBytes bytes:
                return Copy(bytes.Value, body);
            case SpaBitmap bitmap:
                return Copy(bitmap.Bits, body);
            case SpaUnknown unknown:
                return Copy(unknown.Body, body);
            default:
                return WriteContainer(value, body);
        }
    }

    private static int WriteContainer(SpaValue value, Span<byte> body)
    {
        int end;
        switch (value)
        {
            case SpaArray array:
                return WriteChildren(array.ChildType, array.Items, body, start: 0);

            case SpaChoice choice:
                // The kind, and flags that upstream has none of.
                Put(body, 0, (uint)choice.Kind);
                return WriteChildren(choice.ChildType, choice.Alternatives, body, start: 8);

            case SpaStruct fields:
                end = 0;
                foreach (SpaValue field in fields.Fields)
                {
                    end += Write(field, body[end..]);
                }

                return end;

            case SpaObject described:
                Put(body, 0, (uint)described.ObjectType);
                end = Put(body, 4, (uint)described.ObjectId);
                foreach (SpaPodProperty property in described.Properties)
                {
                    Put(body, end, property.Key.Value);
                    end = Put(body, end + 4, (uint)property.Flags);
                    end += Write(property.Value, body[end..]);
                }

                return end;

            case SpaSequence sequence:
                // The unit, and padding.
                Put(body, 0, sequence.Unit);
                end = 8;
                foreach (SpaControl control in sequence.Controls)
                {
                    Put(body, end, control.Offset);
                    end = Put(body, end + 4, (uint)control.Type);
                    end += Write(control.Value, body[end..]);
                }

                return end;

            case SpaNestedPod nested:
                return Write(nested.Value, body);

            default:
                throw new NotSupportedException($"No writer for a {value.Type} value.");
        }
    }

    // The size and the type of the values, then the values without headers.
    private static int WriteChildren(
        SpaType type,
        ImmutableArray<SpaValue> children,
        Span<byte> body,
        int start
    )
    {
        int size = MeasureChild(type, children);
        Put(body, start, (uint)size);
        int end = Put(body, start + 4, (uint)type);
        foreach (SpaValue child in children)
        {
            WriteBody(child, body.Slice(end, size));
            end += size;
        }

        return end;
    }

    private static int Copy(ImmutableArray<byte> bytes, Span<byte> body)
    {
        bytes.AsSpan().CopyTo(body);
        return bytes.Length;
    }

    /// <summary>Writes a number in the byte order of the machine, which is that of the protocol.</summary>
    /// <returns>Where it ends.</returns>
    private static int Put<T>(Span<byte> destination, int offset, T value)
        where T : unmanaged
    {
        unsafe
        {
            MemoryMarshal.Write(destination[offset..], in value);
            return offset + sizeof(T);
        }
    }
}
