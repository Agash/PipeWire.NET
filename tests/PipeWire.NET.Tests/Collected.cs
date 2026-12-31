#pragma warning disable MSTEST0058 // What the machine lacks shows only as this exception.

namespace PipeWire.NET.Tests;

/// <summary>
/// A list filled from callbacks, under whatever lock they take, whose growth tests await: each
/// <see cref="Add"/> advances a count that <see cref="Reaching"/> waits on.
/// </summary>
internal sealed class Collected<T> : List<T>
{
    private readonly Tally _added = new();

    public new void Add(T item)
    {
        base.Add(item);
        _ = _added.Increment();
    }

    /// <summary>Completes once <paramref name="count"/> items have been added.</summary>
    public Task Reaching(int count) => _added.AtLeast(count);
}
