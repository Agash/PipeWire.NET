#pragma warning disable MSTEST0058 // What the machine lacks shows only as this exception.

namespace PipeWire.NET.Tests;

/// <summary>
/// A count raised from callbacks and awaited without polling: <see cref="AtLeast"/> completes when
/// the count reaches a target.
/// </summary>
internal sealed class Tally
{
    private readonly Lock _gate = new();
    private readonly List<(int Target, TaskCompletionSource Reached)> _waiters = [];
    private int _value;

    public int Value => Volatile.Read(ref _value);

    public static implicit operator int(Tally tally) => tally.Value;

    public override string ToString() =>
        Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public int Increment() => Add(1);

    public int Add(int amount)
    {
        int value = Interlocked.Add(ref _value, amount);
        lock (_gate)
        {
            for (int i = _waiters.Count - 1; i >= 0; i--)
            {
                if (value >= _waiters[i].Target)
                {
                    _waiters[i].Reached.TrySetResult();
                    _waiters.RemoveAt(i);
                }
            }
        }

        return value;
    }

    public Task AtLeast(int target)
    {
        lock (_gate)
        {
            if (Value >= target)
            {
                return Task.CompletedTask;
            }

            var reached = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            _waiters.Add((target, reached));
            return reached.Task;
        }
    }
}
