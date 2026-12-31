using System.Collections.Immutable;

namespace PipeWire.NET.Spa;

/// <summary>Reads the plain values of a parameter object, null when a member is missing or of another type.</summary>
internal static class SpaObjectValues
{
    /// <summary>The value of a member, or the one a choice in its place prefers.</summary>
    internal static SpaValue? Preferred(this SpaObject from, SpaKey key) =>
        from[key] is SpaChoice choice ? choice.Default : from[key];

    internal static bool? Bool(this SpaObject from, SpaKey key) =>
        (from.Preferred(key) as SpaBool)?.Value;

    internal static TEnum? Id<TEnum>(this SpaObject from, SpaKey key)
        where TEnum : unmanaged, Enum => (from.Preferred(key) as SpaId)?.Value.As<TEnum>();

    internal static int? Int(this SpaObject from, SpaKey key) =>
        (from.Preferred(key) as SpaInt)?.Value;

    internal static long? Long(this SpaObject from, SpaKey key) =>
        (from.Preferred(key) as SpaLong)?.Value;

    internal static float? Float(this SpaObject from, SpaKey key) =>
        (from.Preferred(key) as SpaFloat)?.Value;

    internal static string? Text(this SpaObject from, SpaKey key) =>
        (from.Preferred(key) as SpaString)?.Value;

    internal static ImmutableArray<int> Ints(this SpaObject from, SpaKey key) =>
        Ints(from[key] as SpaArray);

    internal static ImmutableArray<int> Ints(SpaArray? array) =>
        array is null ? [] : [.. array.Items.OfType<SpaInt>().Select(static item => item.Value)];

    internal static ImmutableArray<TEnum> Ids<TEnum>(this SpaObject from, SpaKey key)
        where TEnum : unmanaged, Enum =>
        from[key] is SpaArray array
            ? [.. array.Items.OfType<SpaId>().Select(static item => item.Value.As<TEnum>())]
            : [];

    internal static ImmutableArray<float> Floats(this SpaObject from, SpaKey key) =>
        from[key] is SpaArray array
            ? [.. array.Items.OfType<SpaFloat>().Select(static item => item.Value)]
            : [];

    /// <summary>Reads the <c>info</c> of a profile or route: a count, then keys and values in turn.</summary>
    internal static ImmutableDictionary<string, string> Info(this SpaObject from, SpaKey key)
    {
        if (from[key] is not SpaStruct { Fields: { IsDefaultOrEmpty: false } fields })
            return ImmutableDictionary<string, string>.Empty;

        var info = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        for (int i = 1; i + 1 < fields.Length; i += 2)
        {
            if (fields[i] is SpaString name && fields[i + 1] is SpaString value)
                info[name.Value] = value.Value;
        }

        return info.ToImmutable();
    }

    internal static SpaStruct Info(IReadOnlyDictionary<string, string> info)
    {
        var fields = ImmutableArray.CreateBuilder<SpaValue>((info.Count * 2) + 1);
        fields.Add(new SpaInt(info.Count));
        foreach ((string key, string value) in info)
        {
            fields.Add(new SpaString(key));
            fields.Add(new SpaString(value));
        }

        return new SpaStruct(fields.MoveToImmutable());
    }

    internal static SpaArray Array(ImmutableArray<int> values) =>
        new(SpaType.Int, [.. values.Select(static value => new SpaInt(value))]);

    internal static SpaArray Array(ReadOnlySpan<float> values)
    {
        var items = ImmutableArray.CreateBuilder<SpaValue>(values.Length);
        foreach (float value in values)
            items.Add(new SpaFloat(value));
        return new SpaArray(SpaType.Float, items.MoveToImmutable());
    }
}
