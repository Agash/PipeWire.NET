using System.Text;
using System.Text.RegularExpressions;

// A family of macros that are the bits of one field.
sealed record FlagFamily(string Prefix, string Name, string Type, bool IsPublic, string Field)
{
    public string Namespace { get; init; } = "PipeWire.NET.Spa";

    // Members by the end of their macro, where the rule for names does not find them.
    public Dictionary<string, string> Names { get; init; } = [];

    // Macros of the family that are no bits.
    public string[] Excludes { get; init; } = [];
}

// The C# forms of the macro constants: property keys and interface names as strings, and an enum per family of
// flags. ClangSharp has no option for either. The values are taken from its constants, never written again.
static partial class Constants
{
    private static readonly FlagFamily[] Families =
    [
        new("SPA_NODE_FLAG_", "SpaNodeFlags", "ulong", false, "spa_node_info.flags"),
        new("SPA_NODE_CHANGE_MASK_", "SpaNodeChanges", "ulong", false, "spa_node_info.change_mask"),
        new("SPA_PORT_FLAG_", "SpaPortFlags", "ulong", false, "spa_port_info.flags"),
        new("SPA_PORT_CHANGE_MASK_", "SpaPortChanges", "ulong", false, "spa_port_info.change_mask"),
        new("SPA_PARAM_INFO_", "SpaParamInfoFlags", "uint", true, "spa_param_info.flags")
        {
            Names = { ["READWRITE"] = "ReadWrite" },
        },
        new("SPA_POD_PROP_FLAG_", "SpaPodPropFlags", "uint", true, "spa_pod_prop.flags"),
        new("SPA_DATA_FLAG_", "SpaDataFlags", "uint", false, "spa_data.flags")
        {
            Names = { ["READWRITE"] = "ReadWrite" },
        },
        new("SPA_CHUNK_FLAG_", "SpaChunkFlags", "int", false, "spa_chunk.flags"),
        new("SPA_META_HEADER_FLAG_", "SpaMetaHeaderFlags", "uint", false, "spa_meta_header.flags"),
        new(
            "SPA_META_SYNC_TIMELINE_",
            "SpaMetaSyncTimelineFlags",
            "uint",
            false,
            "spa_meta_sync_timeline.flags"
        ),
        new(
            "SPA_DEVICE_CHANGE_MASK_",
            "SpaDeviceChanges",
            "ulong",
            false,
            "spa_device_info.change_mask"
        ),
        new(
            "SPA_DEVICE_OBJECT_CHANGE_MASK_",
            "SpaDeviceObjectChanges",
            "ulong",
            false,
            "spa_device_object_info.change_mask"
        ),
        new("SPA_IO_CLOCK_FLAG_", "SpaIoClockFlags", "uint", false, "spa_io_clock.flags"),
        new("SPA_IO_VIDEO_SIZE_", "SpaIoVideoSizeFlags", "uint", false, "spa_io_video_size.flags"),
        new("SPA_IO_SEGMENT_FLAG_", "SpaIoSegmentFlags", "uint", false, "spa_io_segment.flags"),
        new(
            "SPA_IO_SEGMENT_BAR_FLAG_",
            "SpaIoSegmentBarFlags",
            "uint",
            false,
            "spa_io_segment_bar.flags"
        ),
        new(
            "SPA_IO_SEGMENT_VIDEO_FLAG_",
            "SpaIoSegmentVideoFlags",
            "uint",
            false,
            "spa_io_segment_video.flags"
        ),
        new("SPA_STATUS_", "SpaStatus", "int", false, "spa_io_buffers.status"),
        new("PW_PERM_", "PipeWirePermissions", "uint", true, "pw_permission.permissions")
        {
            Namespace = "PipeWire.NET.Graph",
            Names =
            {
                ["R"] = "Read",
                ["W"] = "Write",
                ["X"] = "Execute",
                ["M"] = "Metadata",
                ["L"] = "Link",
                // PW_PERM_ALL leaves out the right to link, so the name goes to the macro with every bit.
                ["RWXML"] = "All",
            },
            Excludes =
            [
                "PW_PERM_INVALID",
                "PW_PERM_RW",
                "PW_PERM_RWX",
                "PW_PERM_RWXM",
                "PW_PERM_ALL",
            ],
        },
    ];

    public static string Keys(string constants) =>
        Strings(
            constants,
            ["PW_KEY_", "SPA_KEY_"],
            "PipeWireKeys",
            "The keys of the properties PipeWire's objects carry."
        );

    public static string Interfaces(string constants) =>
        Strings(
            constants,
            ["PW_TYPE_INTERFACE_"],
            "PipeWireInterfaces",
            "The names of the types an object in the graph can have."
        );

    // One file per enum.
    public static IEnumerable<(string Name, string Text)> Flags(string constants, HeaderDocs docs)
    {
        foreach (FlagFamily family in Families)
        {
            List<(string Name, string Macro, string Value)> members =
            [
                .. NumberConstant()
                    .Matches(constants)
                    .Select(static m =>
                        (Macro: m.Groups["name"].Value, Value: m.Groups["value"].Value)
                    )
                    .Where(c => c.Macro.StartsWith(family.Prefix, StringComparison.Ordinal))
                    .Where(c => !family.Excludes.Contains(c.Macro))
                    .Select(c =>
                        (
                            family.Names.GetValueOrDefault(c.Macro[family.Prefix.Length..])
                                ?? Naming.Pascal(c.Macro[family.Prefix.Length..]),
                            c.Macro,
                            c.Value
                        )
                    ),
            ];
            if (members.Count == 0)
            {
                throw new InvalidOperationException($"No constant starts with {family.Prefix}.");
            }

            StringBuilder text = new(
                $$"""
                namespace {{family.Namespace}};

                /// <summary>The bits of <c>{{family.Field}}</c>.</summary>
                [Flags]
                {{(family.IsPublic ? "public" : "internal")}} enum {{family.Name}}{{(
                    family.Type is "int" ? string.Empty : $" : {family.Type}"
                )}}
                {

                """
            );
            if (!members.Exists(static m => m.Value is "0"))
            {
                text.Append("    /// <summary>No bit is set.</summary>\n    None = 0,\n\n");
            }

            text.AppendJoin(
                "\n",
                members.Select(m => $"{docs.Summary(m.Macro)}    {m.Name} = {m.Value},\n")
            );
            text.Append("}\n");
            yield return (family.Name, text.ToString());
        }
    }

    private static string Strings(string constants, string[] prefixes, string type, string summary)
    {
        SortedDictionary<string, string> values = new(StringComparer.Ordinal);
        foreach (Match match in StringConstant().Matches(constants))
        {
            (string macro, string value) = (
                match.Groups["name"].Value,
                match.Groups["value"].Value
            );
            if (
                Array.Find(prefixes, p => macro.StartsWith(p, StringComparison.Ordinal))
                is not { } prefix
            )
            {
                continue;
            }

            // PipeWire repeats some of SPA's keys.
            string name = Naming.Pascal(macro[prefix.Length..]);
            if (!values.TryAdd(name, value) && values[name] != value)
            {
                throw new InvalidOperationException(
                    $"{type}.{name} is both {values[name]} and {value}."
                );
            }
        }

        return $"namespace PipeWire.NET.Graph;\n\n/// <summary>{summary}</summary>\npublic static class {type}\n{{\n"
            + string.Join(
                "\n",
                values.Select(static v =>
                    $"    /// <summary><c>{v.Value}</c>.</summary>\n    public const string {v.Key} = \"{v.Value}\";\n"
                )
            )
            + "}\n";
    }

    [GeneratedRegex(@"ReadOnlySpan<byte> (?<name>\w+) => ""(?<value>[^""]*)""u8;")]
    private static partial Regex StringConstant();

    [GeneratedRegex(@"public const \w+ (?<name>\w+) = (?<value>[^;]+);")]
    private static partial Regex NumberConstant();
}
