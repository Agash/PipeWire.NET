using System.Collections.Immutable;

namespace PipeWire.NET.Spa;

/// <summary>
/// A served parameter narrowed by a peer's filter, transcribed from upstream <c>spa/pod/filter.h</c>.
/// </summary>
/// <remarks>
/// <para>
/// This is the intersection that decides a negotiation. A port that can do 44100 or 48000, filtered
/// by a peer that can do 48000 or 96000, must answer 48000 - and when several values survive, which
/// one leads matters just as much, because fixation takes the first. Upstream's
/// <c>spa_pod_filter</c> settles both, and this follows it case for case: the same table of
/// None/Enum/Range/Step/Flags combinations, the same preference for the <em>filter's</em> values
/// (the peer's), the same property-flag rules for <c>MANDATORY</c> and <c>DROP</c>.
/// </para>
/// <para>
/// It is hand-transcribed rather than generated because the C is <c>static inline</c> over the pod
/// builder, and translating it through ClangSharp drags in the builder's closure. Being hand-written is exactly why each branch below names the
/// lines of <c>filter.h</c> it follows: a transcription that drifts produces a negotiation that
/// silently agrees on the wrong format.
/// </para>
/// <para>
/// One representational difference, deliberately: upstream wraps a single surviving value in a
/// choice of kind None, which <c>spa_pod_get_values</c> then unwraps; here it is the bare value.
/// The two are read identically, and the bare value is what the rest of the managed model expects.
/// </para>
/// </remarks>
internal static class SpaPodProjection
{
    /// <summary>
    /// <c>spa_pod_filter</c> over two objects: the candidate narrowed by the filter, or null when the
    /// filter rules it out.
    /// </summary>
    /// <remarks>
    /// <c>spa_pod_filter_part</c>, object case (filter.h 285-317). Each candidate property is
    /// intersected with the filter's property of the same key. A candidate property the filter does
    /// not mention fails if it is mandatory, is dropped if it is marked drop, and is otherwise kept.
    /// A filter property the candidate does not have fails if mandatory, is dropped if marked drop,
    /// and is otherwise <em>added</em> - the peer's constraint travels into the answer.
    /// </remarks>
    internal static SpaObject? Project(SpaObject candidate, SpaObject filter)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(filter);

        var result = ImmutableArray.CreateBuilder<SpaPodProperty>(candidate.Properties.Length);

        foreach (SpaPodProperty p1 in candidate.Properties)
        {
            SpaPodProperty? p2 = filter.Find(p1.Key);
            if (p2 is not null)
            {
                if (FilterProp(p1, p2) is not { } narrowed)
                    return null;
                result.Add(narrowed);
            }
            else if ((p1.Flags & SpaPodPropFlags.Mandatory) != 0)
            {
                return null;
            }
            else if ((p1.Flags & SpaPodPropFlags.Drop) == 0)
            {
                result.Add(p1);
            }
        }

        foreach (SpaPodProperty p2 in filter.Properties)
        {
            if (candidate.Find(p2.Key) is not null)
                continue;
            if ((p2.Flags & SpaPodPropFlags.Mandatory) != 0)
                return null;
            if ((p2.Flags & SpaPodPropFlags.Drop) == 0)
                result.Add(p2);
        }

        return candidate with
        {
            Properties = result.ToImmutable(),
        };
    }

    /// <summary>
    /// <c>spa_pod_filter_prop</c>: one property narrowed by another of the same key, or null when the
    /// two share nothing.
    /// </summary>
    /// <remarks>
    /// The result's flags are the AND of both sides' (filter.h 98), so a property is mandatory in the
    /// answer only if both said so.
    /// </remarks>
    internal static SpaPodProperty? FilterProp(SpaPodProperty p1, SpaPodProperty p2)
    {
        ArgumentNullException.ThrowIfNull(p1);
        ArgumentNullException.ThrowIfNull(p2);

        return FilterValues(p1.Value, p2.Value) is { } value
            ? new SpaPodProperty(p1.Key, p1.Flags & p2.Flags, value)
            : null;
    }

    /// <summary>
    /// The value half of <c>spa_pod_filter_prop</c> (filter.h 82-260): the candidate's choice narrowed
    /// by the filter's, or null when no value survives or the combination is not supported.
    /// </summary>
    internal static SpaValue? FilterValues(SpaValue candidate, SpaValue filter)
    {
        (SpaChoiceType p1c, ImmutableArray<SpaValue> alt1, SpaType childType) = Values(candidate);
        (SpaChoiceType p2c, ImmutableArray<SpaValue> alt2, _) = Values(filter);

        // filter.h 85-86: an empty choice is invalid.
        if (alt1.IsDefaultOrEmpty || alt2.IsDefaultOrEmpty)
            return null;

        // filter.h 94-96: incompatible property types.
        if (!SpaPodCompare.SameType(alt1[0], alt2[0]))
            return null;

        // filter.h 110-116: prefer the filter's values, but only if the filter's own default is
        // valid for its own choice; otherwise the roles swap and the candidate's lead.
        if (!SpaPodCompare.IsValidChoice(alt2[0], alt2, p2c))
        {
            (alt1, alt2) = (alt2, alt1);
            (p1c, p2c) = (p2c, p1c);
        }

        bool list1 = p1c is SpaChoiceType.None or SpaChoiceType.Enum;
        bool list2 = p2c is SpaChoiceType.None or SpaChoiceType.Enum;
        bool range1 = p1c is SpaChoiceType.Range or SpaChoiceType.Step;
        bool range2 = p2c is SpaChoiceType.Range or SpaChoiceType.Step;
        return (list1, range1, list2, range2) switch
        {
            (true, _, true, _) => Answer(Common(alt1, alt2), childType),
            (true, _, _, true) => Answer(
                CandidatesInRange(alt1, alt2, p2c == SpaChoiceType.Step),
                childType
            ),
            (_, true, true, _) => Answer(
                WantedInRange(alt1, p1c == SpaChoiceType.Step, alt2),
                childType
            ),
            (_, true, _, true) => Overlap(alt1, alt2, childType),
            _ => CommonFlags(p1c, alt1[0], p2c, alt2[0], childType),
        };
    }

    /// <summary>How many values survived decides the shape of the answer (filter.h 246-257).</summary>
    /// <param name="survivors">The default, then every value; one entry more than there are values.</param>
    /// <param name="childType">The type of a value.</param>
    /// <returns>Null for none, the value for one, a choice for several.</returns>
    private static SpaValue? Answer(ImmutableArray<SpaValue> survivors, SpaType childType) =>
        survivors switch
        {
            [] or [_] => null,
            [var only, _] => only,
            _ => new SpaChoice(SpaChoiceType.Enum, childType, survivors),
        };

    /// <summary>The values two lists have in common (filter.h 118-131).</summary>
    /// <remarks>
    /// The filter's side is walked first, so that its order, and so its default, leads. The first value found is written
    /// twice, as the default and as a member. Both loops include the defaults, as upstream's do: a value that is a default
    /// and a member is copied more than once.
    /// </remarks>
    private static ImmutableArray<SpaValue> Common(
        ImmutableArray<SpaValue> candidates,
        ImmutableArray<SpaValue> wanted
    )
    {
        var copied = ImmutableArray.CreateBuilder<SpaValue>();
        foreach (SpaValue value in wanted)
        {
            foreach (SpaValue candidate in candidates)
            {
                if (SpaPodCompare.CompareValue(candidate, value) != 0)
                {
                    continue;
                }

                if (copied.Count == 0)
                {
                    copied.Add(candidate);
                }

                copied.Add(candidate);
            }
        }

        return copied.ToImmutable();
    }

    /// <summary>The candidate's values inside the filter's range (filter.h 133-163).</summary>
    /// <remarks>The default of the filter's range leads when it is in range itself and one of the candidate's.</remarks>
    private static ImmutableArray<SpaValue> CandidatesInRange(
        ImmutableArray<SpaValue> candidates,
        ImmutableArray<SpaValue> range,
        bool hasStep
    )
    {
        if (range.Length < (hasStep ? 4 : 3))
        {
            return [];
        }

        (SpaValue preferred, SpaValue min, SpaValue max) = (range[0], range[1], range[2]);
        var copied = ImmutableArray.CreateBuilder<SpaValue>();
        if (
            SpaPodCompare.CompareValue(preferred, min) >= 0
            && SpaPodCompare.CompareValue(preferred, max) <= 0
            && candidates.FirstOrDefault(c => SpaPodCompare.CompareValue(c, preferred) == 0)
                is { } leading
        )
        {
            copied.Add(leading);
        }

        return AddInRange(copied, candidates, min, max, hasStep ? range[3] : null);
    }

    /// <summary>
    /// The filter's values inside the candidate's range, in the filter's order, which is how its preference wins
    /// (filter.h 165-183).
    /// </summary>
    private static ImmutableArray<SpaValue> WantedInRange(
        ImmutableArray<SpaValue> range,
        bool hasStep,
        ImmutableArray<SpaValue> wanted
    ) =>
        range.Length < (hasStep ? 4 : 3)
            ? []
            : AddInRange(
                ImmutableArray.CreateBuilder<SpaValue>(),
                wanted,
                range[1],
                range[2],
                hasStep ? range[3] : null
            );

    /// <summary>Adds the values inside a range, the first of them twice when there is no default yet.</summary>
    /// <returns>The default and the values, or nothing when a value cannot be compared with the range.</returns>
    private static ImmutableArray<SpaValue> AddInRange(
        ImmutableArray<SpaValue>.Builder copied,
        ImmutableArray<SpaValue> values,
        SpaValue min,
        SpaValue max,
        SpaValue? step
    )
    {
        foreach (SpaValue value in values)
        {
            int inRange = SpaPodCompare.IsInRange(value, min, max, step);
            if (inRange < 0)
            {
                return [];
            }

            if (inRange == 0)
            {
                continue;
            }

            if (copied.Count == 0)
            {
                copied.Add(value);
            }

            copied.Add(value);
        }

        return copied.ToImmutable();
    }

    /// <summary>The overlap of two ranges (filter.h 185-223).</summary>
    /// <remarks>
    /// The default is the filter's if it lands in the overlap, else the candidate's, else the overlap's minimum. The answer is
    /// always a plain range: upstream writes default, minimum and maximum and marks it Range even when a side was a Step.
    /// </remarks>
    private static SpaChoice? Overlap(
        ImmutableArray<SpaValue> candidate,
        ImmutableArray<SpaValue> wanted,
        SpaType childType
    )
    {
        if (candidate.Length < 3 || wanted.Length < 3)
        {
            return null;
        }

        SpaValue min =
            SpaPodCompare.CompareValue(candidate[1], wanted[1]) < 0 ? wanted[1] : candidate[1];
        SpaValue max =
            SpaPodCompare.CompareValue(wanted[2], candidate[2]) < 0 ? wanted[2] : candidate[2];
        if (SpaPodCompare.CompareValue(max, min) < 0)
        {
            return null;
        }

        foreach (SpaValue preferred in (ReadOnlySpan<SpaValue>)[wanted[0], candidate[0], min])
        {
            int inRange = SpaPodCompare.IsInRange(preferred, min, max, step: null);
            if (inRange < 0)
            {
                return null;
            }

            if (inRange > 0)
            {
                return new SpaChoice(SpaChoiceType.Range, childType, [preferred, min, max]);
            }
        }

        return null;
    }

    /// <summary>
    /// The flags two sets share (filter.h 225-232); nothing in common is a refusal, and so are flags against a range, a step or
    /// an enumeration (filter.h 233-244).
    /// </summary>
    private static SpaChoice? CommonFlags(
        SpaChoiceType candidateKind,
        SpaValue candidate,
        SpaChoiceType wantedKind,
        SpaValue wanted,
        SpaType childType
    ) =>
        candidateKind is SpaChoiceType.None or SpaChoiceType.Flags
        && wantedKind is SpaChoiceType.None or SpaChoiceType.Flags
        && SpaPodCompare.AndFlags(candidate, wanted) is { } flags
            ? new SpaChoice(SpaChoiceType.Flags, childType, [flags])
            : null;

    /// <summary><c>spa_pod_get_values</c>: a value's alternatives, choice kind and child type.</summary>
    /// <remarks>A bare value is a choice of kind None with itself as the one alternative.</remarks>
    private static (SpaChoiceType Kind, ImmutableArray<SpaValue> Alts, SpaType ChildType) Values(
        SpaValue value
    ) =>
        value is SpaChoice choice
            ? (choice.Kind, choice.Alternatives, choice.ChildType)
            : (SpaChoiceType.None, [value], value.Type);
}
