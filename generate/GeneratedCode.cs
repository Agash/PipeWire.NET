using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

// What ClangSharp writes, as this library takes it.
static partial class GeneratedCode
{
    private const string NoValue = "Invalid";

    // The enums whose values are combined. C does not say which are, so a new one is looked at before it is
    // added here.
    private static readonly string[] Combined =
    [
        "PipeWireFilterFlags",
        "PipeWireFilterPortFlags",
        "PipeWireMemblockFlags",
        "PipeWireMemmapFlags",
        "PipeWireStreamFlags",
        "SpaVideoChromaSite",
        "SpaVideoFlags",
        "SpaVideoMultiviewFlags",
    ];

    // The namespaces every file of the project has.
    private static readonly string[] ProjectUsings =
    [
        "System",
        "PipeWire.NET.Graph",
        "PipeWire.NET.Interop",
        "PipeWire.NET.Spa",
    ];

    public static string Adapt(string text)
    {
        // Several headers forward-declare the same opaque struct, and each gives an empty declaration.
        HashSet<string> declared = [];
        text = OpaqueStruct()
            .Replace(text, m =>
                declared.Add(m.Groups["name"].Value)
                    ? $"{m.Groups["declaration"].Value};\n\n"
                    : string.Empty
            );
        text = text.TrimEnd('\n') + "\n";
        text = Extern()
            .Replace(text, static m =>
            {
                string signature = m.Groups["signature"].Value;
                string obligation = signature.Contains('*', StringComparison.Ordinal)
                    ? "Every pointer is one the header's documentation of the function allows, and stays valid for the call."
                    : "The function takes no pointer.";
                return $"    /// <safety>{obligation}</safety>\n{m.Groups["attributes"].Value}    internal static extern unsafe {signature.Replace(" __", " ", StringComparison.Ordinal)}";
            });
        text = UnsafeType().Replace(text, "${modifiers}");

        // C# 15 marks the member that has a pointer, and C# 14 needs the same mark to declare one.
        text = PointerMember().Replace(text, "${modifiers}unsafe ");
        text = Constant()
            .Replace(text, static m =>
                m.Groups["declaration"].Value + WithoutOctal(m.Groups["value"].Value)
            );
        if (Constant().IsMatch(text))
        {
            text = ConstantValues.Evaluate(text);
        }

        return AddUsings(MarkFlags(text));
    }

    // Documents a public enum from the headers.
    public static string Document(
        string text,
        HeaderDocs docs,
        IReadOnlyDictionary<string, string> nativeNames
    )
    {
        Match match = PublicEnum().Match(text);
        if (!match.Success)
        {
            return text;
        }

        string members = Member()
            .Replace(WithoutMarkers(match, nativeNames), m =>
                m.Groups["name"].Value == NoValue
                && !nativeNames.ContainsKey($"{match.Groups["name"].Value}.{NoValue}")
                    ? $"    /// <summary>No value.</summary>\n{m.Value}\n"
                    : $"{docs.Summary(nativeNames[$"{match.Groups["name"].Value}.{m.Groups["name"].Value}"])}{m.Value}\n"
            );
        return text[..match.Index]
                .Replace($"using {Passes.Namespace};\n", string.Empty, StringComparison.Ordinal)
                .TrimStart('\n')
            + docs.TypeSummary(nativeNames[match.Groups["name"].Value])
            + NativeName().Replace(match.Groups["head"].Value, string.Empty)
            + members.TrimEnd('\n')
            + "\n"
            + text[(match.Index + match.Length)..];
    }

    // The headers mark where a range of keys begins and ends with members of their own, which no property has. The first
    // value after one is counted from it, so it gets its number; one at zero stays as the value nothing has.
    private static string WithoutMarkers(
        Match declaration,
        IReadOnlyDictionary<string, string> nativeNames
    )
    {
        StringBuilder members = new();
        string? marker = null;
        Dictionary<string, string> markers = new(StringComparer.Ordinal);
        foreach (Match member in Member().Matches(declaration.Groups["body"].Value))
        {
            string name = member.Groups["name"].Value;
            string value = member.Groups["value"].Value;
            if (Marker().IsMatch(nativeNames[$"{declaration.Groups["name"].Value}.{name}"]))
            {
                bool isZero = value.Length == 0 ? members.Length == 0 : Number(value) == 0;
                if (isZero)
                {
                    members.Append(CultureInfo.InvariantCulture, $"    {NoValue},\n");
                }

                marker = isZero ? null : name;
                markers[name] = value;
                continue;
            }

            if (marker is not null && value.Length == 0)
            {
                value = $"0x{Number(markers[marker]) + 1:x}";
            }
            else if (markers.TryGetValue(value, out string? start))
            {
                value = start;
            }

            marker = null;
            members.Append(
                CultureInfo.InvariantCulture,
                $"    {name}{(value.Length == 0 ? string.Empty : $" = {value}")},\n"
            );
        }

        return members.ToString();
    }

    private static long Number(string value) =>
        value.StartsWith("0x", StringComparison.Ordinal)
            ? Convert.ToInt64(value, 16)
            : long.Parse(value, CultureInfo.InvariantCulture);

    // C reads 0400 as octal and C# as 400.
    private static string WithoutOctal(string value) =>
        Octal()
            .Replace(value, static m =>
                $"0x{Convert.ToInt32(m.Value, 8).ToString("x", CultureInfo.InvariantCulture)}"
            );

    private static string MarkFlags(string text)
    {
        Match declaration = EnumDeclaration().Match(text);
        if (!declaration.Success)
        {
            return text;
        }

        string name = declaration.Groups["name"].Value;
        bool shifts = ShiftedMember().Count(text) > 1;
        return shifts != Combined.Contains(name)
                ? throw new InvalidOperationException(
                    $"{name} {(shifts ? "has" : "no longer has")} members written as bits: look at whether its values are combined and correct the list."
                )
            : shifts ? text.Insert(declaration.Index, "[Flags]\n")
            : text;
    }

    // ClangSharp imports the namespace of a type it moved only in the file with the functions.
    private static string AddUsings(string text)
    {
        Match ns = Namespace().Match(text);
        if (!ns.Success)
        {
            return text;
        }

        HashSet<string> usings =
        [
            .. Using().Matches(text).Select(static m => m.Groups["name"].Value),
        ];
        usings.UnionWith(Naming.NamespacesUsedIn(text[ns.Index..]));
        usings.Remove(ns.Groups["name"].Value);
        usings.ExceptWith(ProjectUsings);
        string block = string.Concat(
            usings
                .OrderByDescending(static u => u.StartsWith("System", StringComparison.Ordinal))
                .ThenBy(static u => u, StringComparer.Ordinal)
                .Select(static u => $"using {u};\n")
        );
        return (block.Length > 0 ? block + "\n" : string.Empty) + text[ns.Index..];
    }

    [GeneratedRegex(
        @"^(?<declaration>(?:public|internal) partial struct (?<name>\w+))\n\{\n\}\n*",
        RegexOptions.Multiline
    )]
    private static partial Regex OpaqueStruct();

    [GeneratedRegex(
        @"^(?<attributes>(?:    \[[^\n]*\]\n)*)    public static extern (?<signature>[^\n]*)",
        RegexOptions.Multiline
    )]
    private static partial Regex Extern();

    [GeneratedRegex(
        @"^(?<modifiers>\s*(?:public|internal) (?:static |readonly )*)unsafe (?=(?:ref )?partial (?:struct|class) )",
        RegexOptions.Multiline
    )]
    private static partial Regex UnsafeType();

    [GeneratedRegex(
        @"^(?<modifiers>\s*(?:public|internal|private) (?>(?:static |const |readonly )*))(?!unsafe |extern )(?=[^=(\n]*\*)",
        RegexOptions.Multiline
    )]
    private static partial Regex PointerMember();

    [GeneratedRegex(
        @"^(?<declaration>\s*public const \w+ \w+ = )(?<value>.*)$",
        RegexOptions.Multiline
    )]
    private static partial Regex Constant();

    [GeneratedRegex(@"(?<![\w.])0[0-7]+(?![\w.])")]
    private static partial Regex Octal();

    [GeneratedRegex(@"^(?:public|internal) enum (?<name>\w+)", RegexOptions.Multiline)]
    private static partial Regex EnumDeclaration();

    [GeneratedRegex(@"^    \w+ = .*<<", RegexOptions.Multiline)]
    private static partial Regex ShiftedMember();

    [GeneratedRegex(@"^namespace (?<name>[\w.]+);", RegexOptions.Multiline)]
    private static partial Regex Namespace();

    [GeneratedRegex(@"^using (?<name>[\w.]+);\n", RegexOptions.Multiline)]
    private static partial Regex Using();

    [GeneratedRegex(
        @"^(?<head>(?:\[[^\n]*\n)*public enum (?<name>\w+)[^{]*\{\n)(?<body>[^}]*)(?=\})",
        RegexOptions.Multiline
    )]
    private static partial Regex PublicEnum();

    [GeneratedRegex(@"^\[NativeTypeName[^\n]*\n", RegexOptions.Multiline)]
    private static partial Regex NativeName();

    [GeneratedRegex(
        @"^    (?<name>[A-Za-z_@]\w*)(?: = (?<value>[^\n]*?))?,?\n",
        RegexOptions.Multiline
    )]
    private static partial Regex Member();

    [GeneratedRegex("_(?:START|END|LAST)(?:_|$)")]
    private static partial Regex Marker();
}
