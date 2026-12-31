#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>The controls of a stream, as the daemon last reported them.</summary>
[SupportedOSPlatform("linux")]
internal sealed class StreamControls
{
    // SAFETY: the control is valid for the callback, which copies as many values as it has.
    // A control has one value or one per channel. A count far past that comes from a broken report and is cut here instead
    // of read past the array.
    private const uint MaxValues = 1024;

    private readonly ConcurrentDictionary<SpaKey, PipeWireStreamControl> _byKey = new();

    /// <summary>Gets every control.</summary>
    internal ImmutableArray<PipeWireStreamControl> All => [.. _byKey.Values];

    /// <summary>One control, null when the stream has not reported it.</summary>
    /// <param name="key">What it controls.</param>
    internal PipeWireStreamControl? Find(SpaKey key) => _byKey.GetValueOrDefault(key);

    /// <summary>Takes in a report.</summary>
    /// <param name="key">What it controls.</param>
    /// <param name="control">The control, null when it went away.</param>
    /// <safety>
    /// What the pointers lead to is valid for the length of the call, as it is in the callback this answers.
    /// </safety>
    internal unsafe void Update(SpaKey key, pw_stream_control* control)
    {
        unsafe
        {
            if (control is null)
            {
                _byKey.TryRemove(key, out _);
                return;
            }

            ReadOnlySpan<float> values = control->values is null
                ? []
                : new ReadOnlySpan<float>(
                    control->values,
                    (int)Math.Min(control->n_values, MaxValues)
                );
            _byKey[key] = new PipeWireStreamControl(
                key,
                DaemonText.String(control->name) ?? string.Empty,
                control->def,
                control->min,
                control->max,
                [.. values],
                (int)Math.Min(control->max_values, int.MaxValue)
            );
        }
    }
}
