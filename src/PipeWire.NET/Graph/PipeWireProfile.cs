using System.Collections.Immutable;

namespace PipeWire.NET.Graph;

/// <summary>A configuration of a device, such as "Analog Stereo Duplex" or "Pro Audio" of a sound card.</summary>
/// <remarks>The chosen profile decides which nodes the device has in the graph.</remarks>
public sealed class PipeWireProfile
{
    /// <summary>The number the device knows the profile by.</summary>
    public required int Index { get; init; }

    /// <summary>The name, which stays the same across sessions while the index may not.</summary>
    public string? Name { get; init; }

    /// <summary>The name to show to a person.</summary>
    public string? Description { get; init; }

    /// <summary>How much a session manager prefers the profile; the highest available one is its default.</summary>
    public int Priority { get; init; }

    /// <summary>Whether the profile can be used now. Nothing plugged in makes one unavailable.</summary>
    public SpaParamAvailability Availability { get; init; }

    /// <summary>The nodes the profile puts into the graph.</summary>
    public ImmutableArray<PipeWireProfileNodes> Nodes { get; init; } = [];

    /// <summary>What else the device tells about the profile.</summary>
    public IReadOnlyDictionary<string, string> Properties { get; init; } =
        ImmutableDictionary<string, string>.Empty;

    /// <summary>Whether the session manager remembers the choice for the device.</summary>
    public bool IsSaved { get; init; }

    /// <summary>Reads a profile out of a <c>Profile</c> or <c>EnumProfile</c> parameter.</summary>
    /// <param name="parameter">The parameter.</param>
    /// <returns>The profile, or <see langword="null"/> when the parameter is none.</returns>
    public static PipeWireProfile? From(SpaObject? parameter) =>
        parameter is { ObjectType: SpaType.ObjectParamProfile }
        && parameter.Int(SpaParamProfile.Index) is { } index
            ? new PipeWireProfile
            {
                Index = index,
                Name = parameter.Text(SpaParamProfile.Name),
                Description = parameter.Text(SpaParamProfile.Description),
                Priority = parameter.Int(SpaParamProfile.Priority) ?? 0,
                Availability = parameter.Id<SpaParamAvailability>(SpaParamProfile.Available) ?? 0,
                Nodes = ReadNodes(parameter[SpaParamProfile.Classes] as SpaStruct),
                Properties = parameter.Info(SpaParamProfile.Info),
                IsSaved = parameter.Bool(SpaParamProfile.Save) ?? false,
            }
            : null;

    /// <summary>The profile as a parameter, for a <see cref="PipeWireDeviceProvider"/> to offer.</summary>
    /// <param name="parameterId">
    /// <see cref="SpaParamType.EnumProfile"/> for one the device offers, <see cref="SpaParamType.Profile"/> for the one
    /// it uses.
    /// </param>
    /// <returns>The parameter.</returns>
    public SpaObject ToParameter(SpaParamType parameterId = SpaParamType.EnumProfile)
    {
        var members = ImmutableArray.CreateBuilder<SpaPodProperty>();
        members.Add(new SpaPodProperty(SpaParamProfile.Index, 0, new SpaInt(Index)));
        if (Name is not null)
            members.Add(new SpaPodProperty(SpaParamProfile.Name, 0, new SpaString(Name)));
        if (Description is not null)
        {
            members.Add(
                new SpaPodProperty(SpaParamProfile.Description, 0, new SpaString(Description))
            );
        }

        members.Add(new SpaPodProperty(SpaParamProfile.Priority, 0, new SpaInt(Priority)));
        members.Add(new SpaPodProperty(SpaParamProfile.Available, 0, new SpaId(Availability)));
        if (Properties.Count > 0)
        {
            members.Add(
                new SpaPodProperty(SpaParamProfile.Info, 0, SpaObjectValues.Info(Properties))
            );
        }

        if (!Nodes.IsDefaultOrEmpty)
            members.Add(new SpaPodProperty(SpaParamProfile.Classes, 0, WriteNodes(Nodes)));
        if (IsSaved)
            members.Add(new SpaPodProperty(SpaParamProfile.Save, 0, new SpaBool(true)));
        return new SpaObject(SpaType.ObjectParamProfile, parameterId, members.ToImmutable());
    }

    // A count, then per media class: its name, the number of nodes, "card.profile.devices" and the device of each.
    private static ImmutableArray<PipeWireProfileNodes> ReadNodes(SpaStruct? classes)
    {
        if (classes is not { Fields: { IsDefaultOrEmpty: false } fields })
            return [];

        return
        [
            .. fields
                .OfType<SpaStruct>()
                .Where(static entry => entry.Fields is [SpaString, SpaInt, ..])
                .Select(static entry => new PipeWireProfileNodes(
                    ((SpaString)entry.Fields[0]).Value,
                    ((SpaInt)entry.Fields[1]).Value,
                    SpaObjectValues.Ints(entry.Fields.OfType<SpaArray>().FirstOrDefault())
                )),
        ];
    }

    private static SpaStruct WriteNodes(ImmutableArray<PipeWireProfileNodes> nodes) =>
        new([
            new SpaInt(nodes.Length),
            .. nodes.Select(static entry => new SpaStruct([
                new SpaString(entry.MediaClass),
                new SpaInt(entry.Count),
                new SpaString("card.profile.devices"),
                SpaObjectValues.Array(entry.Devices),
            ])),
        ]);
}
