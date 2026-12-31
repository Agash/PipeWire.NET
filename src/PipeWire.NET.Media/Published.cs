namespace PipeWire.NET.Media;

/// <summary>
/// A value one thread replaces and others read. It is swapped whole behind a reference, so a reader never sees one field
/// of the old value beside another of the new one.
/// </summary>
/// <typeparam name="T">The value.</typeparam>
/// <param name="initial">The value to start with.</param>
internal sealed class Published<T>(T initial)
    where T : struct
{
    private Box _box = new(initial);

    /// <summary>Gets or sets the current value.</summary>
    internal T Value
    {
        get => Volatile.Read(ref _box).Value;
        set => Volatile.Write(ref _box, new Box(value));
    }

    private sealed class Box(T value)
    {
        internal T Value { get; } = value;
    }
}
