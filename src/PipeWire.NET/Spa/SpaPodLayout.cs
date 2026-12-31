namespace PipeWire.NET.Spa;

/// <summary>The sizes in the wire format of pods.</summary>
internal static class SpaPodLayout
{
    /// <summary>The size a pod takes with the padding after it.</summary>
    /// <param name="size">The size without.</param>
    internal static int Pad(int size) => checked(size + 7) & ~7;

    /// <summary>The size of the body of a type whose values all have the same, null for the others.</summary>
    /// <param name="type">The type.</param>
    internal static int? FixedBodySize(SpaType type) =>
        type switch
        {
            SpaType.None => 0,
            SpaType.Bool or SpaType.Id or SpaType.Int or SpaType.Float => 4,
            SpaType.Long or SpaType.Double or SpaType.Fd or SpaType.Rectangle or SpaType.Fraction =>
                8,
            _ => null,
        };

    /// <summary>The bytes a value of a type has at least.</summary>
    /// <param name="type">The type.</param>
    internal static int SmallestBody(SpaType type) =>
        type == SpaType.Pointer ? 8 + IntPtr.Size : FixedBodySize(type) ?? 0;
}
