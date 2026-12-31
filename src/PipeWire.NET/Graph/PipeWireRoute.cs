using System.Collections.Immutable;

namespace PipeWire.NET.Graph;

/// <summary>A way in or out of a device: a jack, a speaker, a microphone.</summary>
/// <remarks>
/// A route in use carries the mixer of the card itself: its <see cref="ChannelVolumes"/> are the hardware's, and a
/// node's own volume is applied in software on top.
/// </remarks>
public sealed class PipeWireRoute
{
    /// <summary>The number the device knows the route by.</summary>
    public required int Index { get; init; }

    /// <summary>Whether sound leaves the computer through it or enters.</summary>
    public SpaDirection Direction { get; init; }

    /// <summary>The name, which stays the same across sessions while the index may not.</summary>
    public string? Name { get; init; }

    /// <summary>The name to show to a person.</summary>
    public string? Description { get; init; }

    /// <summary>How much a session manager prefers the route; the highest available one is its default.</summary>
    public int Priority { get; init; }

    /// <summary>Whether something is plugged in, as far as the jack can tell.</summary>
    public SpaParamAvailability Availability { get; init; }

    /// <summary>The profiles, by index, the route can be used with.</summary>
    public ImmutableArray<int> Profiles { get; init; } = [];

    /// <summary>The card's devices the route can serve.</summary>
    public ImmutableArray<int> Devices { get; init; } = [];

    /// <summary>The card's device the route serves now, null for one that is only offered.</summary>
    public int? Device { get; init; }

    /// <summary>The profile, by index, the route is used with, null for one that is only offered.</summary>
    public int? Profile { get; init; }

    /// <summary>One linear amplitude per channel, empty for a route without a mixer or one that is only offered.</summary>
    public ImmutableArray<float> ChannelVolumes { get; init; } = [];

    /// <summary>The channel each of the <see cref="ChannelVolumes"/> is for.</summary>
    public ImmutableArray<SpaAudioChannel> Channels { get; init; } = [];

    /// <summary>Whether the route is muted, null for one without a mixer or one that is only offered.</summary>
    public bool? IsMuted { get; init; }

    /// <summary>What else the device tells about the route.</summary>
    public IReadOnlyDictionary<string, string> Properties { get; init; } =
        ImmutableDictionary<string, string>.Empty;

    /// <summary>Whether the session manager remembers the choice for the device.</summary>
    public bool IsSaved { get; init; }

    /// <summary>Reads a route out of a <c>Route</c> or <c>EnumRoute</c> parameter.</summary>
    /// <param name="parameter">The parameter.</param>
    /// <returns>The route, or <see langword="null"/> when the parameter is none.</returns>
    public static PipeWireRoute? From(SpaObject? parameter)
    {
        if (
            parameter is not { ObjectType: SpaType.ObjectParamRoute }
            || parameter.Int(SpaParamRoute.Index) is not { } index
        )
        {
            return null;
        }

        var mixer = parameter[SpaParamRoute.Props] as SpaObject;
        return new PipeWireRoute
        {
            Index = index,
            Direction = parameter.Id<SpaDirection>(SpaParamRoute.Direction) ?? 0,
            Name = parameter.Text(SpaParamRoute.Name),
            Description = parameter.Text(SpaParamRoute.Description),
            Priority = parameter.Int(SpaParamRoute.Priority) ?? 0,
            Availability = parameter.Id<SpaParamAvailability>(SpaParamRoute.Available) ?? 0,
            Profiles = parameter.Ints(SpaParamRoute.Profiles),
            Devices = parameter.Ints(SpaParamRoute.Devices),
            Device = parameter.Int(SpaParamRoute.Device),
            Profile = parameter.Int(SpaParamRoute.Profile),
            ChannelVolumes = mixer?.Floats(SpaProp.ChannelVolumes) ?? [],
            Channels = mixer?.Ids<SpaAudioChannel>(SpaProp.ChannelMap) ?? [],
            IsMuted = mixer?.Bool(SpaProp.Mute),
            Properties = parameter.Info(SpaParamRoute.Info),
            IsSaved = parameter.Bool(SpaParamRoute.Save) ?? false,
        };
    }

    /// <summary>The route as a parameter, for a <see cref="PipeWireDeviceProvider"/> to offer.</summary>
    /// <param name="parameterId">
    /// <see cref="SpaParamType.EnumRoute"/> for one the device offers, <see cref="SpaParamType.Route"/> for one it uses.
    /// </param>
    /// <returns>The parameter.</returns>
    public SpaObject ToParameter(SpaParamType parameterId = SpaParamType.EnumRoute)
    {
        var members = ImmutableArray.CreateBuilder<SpaPodProperty>();
        void Add(SpaParamRoute key, SpaValue? value)
        {
            if (value is not null)
                members.Add(new SpaPodProperty(key, 0, value));
        }

        Add(SpaParamRoute.Index, new SpaInt(Index));
        Add(SpaParamRoute.Direction, new SpaId(Direction));
        Add(SpaParamRoute.Device, Device is { } device ? new SpaInt(device) : null);
        Add(SpaParamRoute.Name, Name is null ? null : new SpaString(Name));
        Add(SpaParamRoute.Description, Description is null ? null : new SpaString(Description));
        Add(SpaParamRoute.Priority, new SpaInt(Priority));
        Add(SpaParamRoute.Available, new SpaId(Availability));
        Add(SpaParamRoute.Info, Properties.Count > 0 ? SpaObjectValues.Info(Properties) : null);
        Add(
            SpaParamRoute.Profiles,
            Profiles.IsDefaultOrEmpty ? null : SpaObjectValues.Array(Profiles)
        );
        Add(SpaParamRoute.Props, WriteMixer());
        Add(
            SpaParamRoute.Devices,
            Devices.IsDefaultOrEmpty ? null : SpaObjectValues.Array(Devices)
        );
        Add(SpaParamRoute.Profile, Profile is { } profile ? new SpaInt(profile) : null);
        Add(SpaParamRoute.Save, IsSaved ? new SpaBool(true) : null);
        return new SpaObject(SpaType.ObjectParamRoute, parameterId, members.ToImmutable());
    }

    private SpaObject? WriteMixer()
    {
        var members = ImmutableArray.CreateBuilder<SpaPodProperty>();
        if (IsMuted is { } muted)
            members.Add(new SpaPodProperty(SpaProp.Mute, 0, new SpaBool(muted)));
        if (!ChannelVolumes.IsDefaultOrEmpty)
        {
            members.Add(
                new SpaPodProperty(
                    SpaProp.ChannelVolumes,
                    0,
                    SpaObjectValues.Array(ChannelVolumes.AsSpan())
                )
            );
        }

        if (!Channels.IsDefaultOrEmpty)
        {
            members.Add(
                new SpaPodProperty(
                    SpaProp.ChannelMap,
                    0,
                    new SpaArray(
                        SpaType.Id,
                        [.. Channels.Select(static channel => new SpaId(channel))]
                    )
                )
            );
        }

        return members.Count == 0
            ? null
            : new SpaObject(SpaType.ObjectProps, SpaParamType.Route, members.ToImmutable());
    }
}
