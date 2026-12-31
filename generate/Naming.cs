using System.Text;
using System.Text.RegularExpressions;

// One C enum as ClangSharp emits it before it has a C# name.
sealed record NativeEnum(string Name, string[] Members);

// The C# names of the C enums. A struct is the shape of the ABI and keeps its C name, and so do its fields.
static partial class Naming
{
    // The enums of libpipewire a caller sees, beside the types that hand them out. SPA's are all in
    // PipeWire.NET.Spa; every other enum stays with the ABI.
    private static readonly Dictionary<string, string> PublicEnums = new(StringComparer.Ordinal)
    {
        ["PipeWireFilterFlags"] = "PipeWire.NET.Graph",
        ["PipeWireFilterState"] = "PipeWire.NET.Graph",
        ["PipeWireLinkState"] = "PipeWire.NET.Graph",
        ["PipeWireNodeState"] = "PipeWire.NET.Graph",
        ["PipeWireStreamState"] = "PipeWire.NET.Media",
    };

    // Enums of SPA that say nothing to a caller: the library writes and reads them itself.
    private static readonly HashSet<string> Internal =
    [
        "SpaCommandNode",
        "SpaIoPositionState",
        "SpaMetaVideotransformValue",
        "SpaPeerParam",
    ];

    // Type names the rules below get wrong.
    private static readonly Dictionary<string, string> TypeExceptions = new(StringComparer.Ordinal)
    {
        ["spa_param_bitorder"] = "SpaParamBitOrder",
    };

    // Names the rules below get wrong.
    private static readonly Dictionary<string, string> Exceptions = new(StringComparer.Ordinal)
    {
        ["SPA_VIDEO_COLOR_RANGE_0_255"] = "Full",
        ["SPA_VIDEO_COLOR_RANGE_16_235"] = "Limited",
        ["SPA_META_TRANSFORMATION_90"] = "Rotate90",
        ["SPA_META_TRANSFORMATION_180"] = "Rotate180",
        ["SPA_META_TRANSFORMATION_270"] = "Rotate270",
        ["SPA_AUDIO_FORMAT_ALAW"] = "ALaw",
        ["SPA_AUDIO_FORMAT_ULAW"] = "MuLaw",
        ["SPA_FORMAT_AUDIO_bitorder"] = "AudioBitOrder",
        ["SPA_FORMAT_AUDIO_bitrate"] = "AudioBitRate",
        ["SPA_FORMAT_VIDEO_framerate"] = "VideoFrameRate",
        ["SPA_FORMAT_VIDEO_maxFramerate"] = "VideoMaxFrameRate",
        ["SPA_MEDIA_SUBTYPE_mpegh"] = "MpegH",
        ["SPA_MEDIA_SUBTYPE_mpegts"] = "MpegTs",
        ["SPA_MEDIA_SUBTYPE_truehd"] = "TrueHd",
        ["SPA_PROP_latencyOffsetNsec"] = "LatencyOffsetNanoseconds",
        ["SPA_VIDEO_COLOR_PRIMARIES_ADOBERGB"] = "AdobeRgb",
        ["SPA_VIDEO_COLOR_PRIMARIES_SMPTEEG432"] = "SmpteEg432",
        ["SPA_VIDEO_COLOR_PRIMARIES_SMPTERP431"] = "SmpteRp431",
        ["SPA_VIDEO_COLOR_PRIMARIES_SMPTEST428"] = "SmpteSt428",
        ["SPA_VIDEO_TRANSFER_ADOBERGB"] = "AdobeRgb",
        ["SPA_VIDEO_FORMAT_xBGR"] = "Xbgr",
        ["SPA_VIDEO_FORMAT_xBGR_210LE"] = "Xbgr210Le",
        ["SPA_VIDEO_FORMAT_xRGB"] = "Xrgb",
        ["SPA_VIDEO_FORMAT_xRGB_210LE"] = "Xrgb210Le",

        // PipeWire has only the abbreviations.
        ["SPA_AUDIO_CHANNEL_NA"] = "Silent",
        ["SPA_AUDIO_CHANNEL_MONO"] = "Mono",
        ["SPA_AUDIO_CHANNEL_FL"] = "FrontLeft",
        ["SPA_AUDIO_CHANNEL_FR"] = "FrontRight",
        ["SPA_AUDIO_CHANNEL_FC"] = "FrontCenter",
        ["SPA_AUDIO_CHANNEL_LFE"] = "LowFrequency",
        ["SPA_AUDIO_CHANNEL_SL"] = "SideLeft",
        ["SPA_AUDIO_CHANNEL_SR"] = "SideRight",
        ["SPA_AUDIO_CHANNEL_FLC"] = "FrontLeftCenter",
        ["SPA_AUDIO_CHANNEL_FRC"] = "FrontRightCenter",
        ["SPA_AUDIO_CHANNEL_RC"] = "RearCenter",
        ["SPA_AUDIO_CHANNEL_RL"] = "RearLeft",
        ["SPA_AUDIO_CHANNEL_RR"] = "RearRight",
        ["SPA_AUDIO_CHANNEL_TC"] = "TopCenter",
        ["SPA_AUDIO_CHANNEL_TFL"] = "TopFrontLeft",
        ["SPA_AUDIO_CHANNEL_TFC"] = "TopFrontCenter",
        ["SPA_AUDIO_CHANNEL_TFR"] = "TopFrontRight",
        ["SPA_AUDIO_CHANNEL_TRL"] = "TopRearLeft",
        ["SPA_AUDIO_CHANNEL_TRC"] = "TopRearCenter",
        ["SPA_AUDIO_CHANNEL_TRR"] = "TopRearRight",
        ["SPA_AUDIO_CHANNEL_RLC"] = "RearLeftCenter",
        ["SPA_AUDIO_CHANNEL_RRC"] = "RearRightCenter",
        ["SPA_AUDIO_CHANNEL_FLW"] = "FrontLeftWide",
        ["SPA_AUDIO_CHANNEL_FRW"] = "FrontRightWide",
        ["SPA_AUDIO_CHANNEL_LFE2"] = "LowFrequency2",
        ["SPA_AUDIO_CHANNEL_FLH"] = "FrontLeftHigh",
        ["SPA_AUDIO_CHANNEL_FCH"] = "FrontCenterHigh",
        ["SPA_AUDIO_CHANNEL_FRH"] = "FrontRightHigh",
        ["SPA_AUDIO_CHANNEL_TFLC"] = "TopFrontLeftCenter",
        ["SPA_AUDIO_CHANNEL_TFRC"] = "TopFrontRightCenter",
        ["SPA_AUDIO_CHANNEL_TSL"] = "TopSideLeft",
        ["SPA_AUDIO_CHANNEL_TSR"] = "TopSideRight",
        ["SPA_AUDIO_CHANNEL_LLFE"] = "LeftLowFrequency",
        ["SPA_AUDIO_CHANNEL_RLFE"] = "RightLowFrequency",
        ["SPA_AUDIO_CHANNEL_BC"] = "BottomCenter",
        ["SPA_AUDIO_CHANNEL_BLC"] = "BottomLeftCenter",
        ["SPA_AUDIO_CHANNEL_BRC"] = "BottomRightCenter",
    };

    public static string? NamespaceOf(string type) =>
        PublicEnums.TryGetValue(type, out string? ns) ? ns
        : type.StartsWith("Spa", StringComparison.Ordinal) && !Internal.Contains(type)
            ? "PipeWire.NET.Spa"
        : null;

    public static IEnumerable<string> NamespacesUsedIn(string text) =>
        PublicEnums
            .Where(e => Regex.IsMatch(text, $@"\b{e.Key}\b"))
            .Select(static e => e.Value)
            .Distinct();

    // The type of the values is the one enum of type.h without a name, which ClangSharp calls by its position.
    public static string AnonymousTypes(string header) =>
        $"__AnonymousEnum_type_L{Array.FindIndex(File.ReadAllLines(header), static l => l == "enum {") + 1}_C1=SpaType";

    public static IEnumerable<NativeEnum> Read(string directory) =>
        from file in Directory.EnumerateFiles(directory, "*.cs").Order(StringComparer.Ordinal)
        let match = EnumDeclaration().Match(File.ReadAllText(file))
        where match.Success
        select new NativeEnum(
            match.Groups["name"].Value,
            [
                .. EnumMember()
                    .Matches(match.Groups["body"].Value)
                    .Select(static m => m.Groups["name"].Value),
            ]
        );

    // The options that give each enum its name, its namespace and the names of its members.
    public static List<string> Options(IEnumerable<NativeEnum> enums)
    {
        List<string> options = [];
        void Add(string option, string value) => options.AddRange([option, value]);

        foreach (NativeEnum native in enums)
        {
            string type = TypeName(native.Name);
            if (type != native.Name)
            {
                Add("--remap-type", $"{native.Name}={type}");
            }

            if (NamespaceOf(type) is { } ns)
            {
                Add("--with-namespace", $"{type}={ns}");
                Add("--without-access-specifier", type);
            }

            // A leading underscore marks the end of a range, never a value anything sends.
            foreach (string end in native.Members.Where(static m => m[0] == '_'))
            {
                Add("--exclude", end);
            }

            string[] members = [.. native.Members.Where(static m => m[0] != '_')];
            int prefix = SharedPrefix(members);
            Dictionary<string, string> taken = new(StringComparer.Ordinal);
            foreach (string member in members)
            {
                string name = MemberName(member, prefix);
                if (!taken.TryAdd(name, member))
                {
                    throw new InvalidOperationException(
                        $"{type}.{name} is both {taken[name]} and {member}: name one of them in Exceptions."
                    );
                }

                Add("--remap", $"{member}={name}");
            }
        }

        return options;
    }

    // The C name of every enum ("SpaChoiceType") and member ("SpaChoiceType.Range").
    public static Dictionary<string, string> NativeNames(IEnumerable<NativeEnum> enums)
    {
        Dictionary<string, string> names = new(StringComparer.Ordinal);
        foreach (NativeEnum native in enums)
        {
            string type = TypeName(native.Name);
            names[type] = native.Name;
            string[] members = [.. native.Members.Where(static m => m[0] != '_')];
            int prefix = SharedPrefix(members);
            foreach (string member in members)
            {
                names[$"{type}.{MemberName(member, prefix)}"] = member;
            }
        }

        return names;
    }

    // Capitalises each part between underscores and turns a run of capitals into a word (RGBA to Rgba), while a part
    // that already is one stays (MemPtr). An underscore between two digits stays: S24_32_LE is S24_32Le.
    public static string Pascal(string name)
    {
        StringBuilder result = new(name.Length);
        foreach (string part in name.Split('_', StringSplitOptions.RemoveEmptyEntries))
        {
            string word = Capitals()
                .Replace(part, static m => m.Value[0] + m.Value[1..].ToLowerInvariant());
            int letter =
                word.AsSpan().IndexOfAnyInRange('a', 'z') is var l
                && word.AsSpan().IndexOfAnyInRange('A', 'Z') is var u
                && u >= 0
                && (l < 0 || u < l)
                    ? u
                    : l;
            if (letter >= 0)
            {
                word =
                    $"{word[..letter]}{char.ToUpperInvariant(word[letter])}{word[(letter + 1)..]}";
            }

            if (result.Length > 0 && char.IsAsciiDigit(result[^1]) && char.IsAsciiDigit(word[0]))
            {
                result.Append('_');
            }

            result.Append(word);
        }

        return result.ToString();
    }

    private static string TypeName(string native) =>
        TypeExceptions.TryGetValue(native, out string? name) ? name
        : native.StartsWith("spa_", StringComparison.Ordinal) ? "Spa" + Pascal(native[4..])
        : native.StartsWith("pw_", StringComparison.Ordinal) ? "PipeWire" + Pascal(native[3..])
        : native;

    private static string MemberName(string member, int prefix) =>
        Exceptions.GetValueOrDefault(member) ?? Pascal(member[prefix..]);

    // Up to and including the last underscore all members have in common.
    private static int SharedPrefix(string[] members)
    {
        if (members.Length < 2)
        {
            return 0;
        }

        ReadOnlySpan<char> shared = members[0];
        foreach (string member in members)
        {
            shared = shared[..shared.CommonPrefixLength(member)];
        }

        return shared.LastIndexOf('_') + 1;
    }

    [GeneratedRegex(
        @"^(?:public|internal) enum (?<name>\w+)[^{]*\{(?<body>[^}]*)\}",
        RegexOptions.Multiline
    )]
    private static partial Regex EnumDeclaration();

    [GeneratedRegex(@"^    (?<name>[A-Za-z_]\w*)", RegexOptions.Multiline)]
    private static partial Regex EnumMember();

    [GeneratedRegex("[A-Z]{2,}")]
    private static partial Regex Capitals();
}
