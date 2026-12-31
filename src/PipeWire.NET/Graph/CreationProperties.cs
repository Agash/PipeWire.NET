using System.Collections.Immutable;

namespace PipeWire.NET.Graph;

/// <summary>Adds a caller's own properties to those a new object is created with.</summary>
internal static class CreationProperties
{
    /// <summary>The properties with the caller's, which win.</summary>
    /// <param name="defaults">What the options say.</param>
    /// <param name="own">The caller's.</param>
    /// <param name="reserved">The keys that decide what is created, which the caller may not set.</param>
    internal static ImmutableDictionary<string, string> With(
        this ImmutableDictionary<string, string>.Builder defaults,
        IReadOnlyDictionary<string, string> own,
        ReadOnlySpan<string> reserved
    )
    {
        foreach ((string key, string value) in own)
        {
            if (key.Length == 0 || reserved.Contains(key))
            {
                throw new ArgumentException(
                    key.Length == 0
                        ? "A property needs a name."
                        : $"'{key}' decides what is created and cannot be set.",
                    nameof(own)
                );
            }

            defaults[key] = value
                ?? throw new ArgumentException($"'{key}' has no value.", nameof(own));
        }

        return defaults.ToImmutable();
    }
}
