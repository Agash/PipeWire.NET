using System.Net;
using System.Text.RegularExpressions;

// The documentation the C headers carry, by the C name it belongs to.
sealed partial class HeaderDocs
{
    private readonly Dictionary<string, string> _texts = new(StringComparer.Ordinal);

    public HeaderDocs(IEnumerable<string> headers)
    {
        foreach (string text in headers.Select(File.ReadAllText))
        {
            foreach (Match match in Trailing().Matches(text).Concat(Leading().Matches(text)))
            {
                string doc = Clean(match.Groups["doc"].Value);
                if (doc.Length > 0)
                {
                    _texts.TryAdd(match.Groups["name"].Value, doc);
                }
            }
        }
    }

    // A summary for the C# form of a C name: what the header says about it, and the C name to look it up by.
    public string Summary(string native) =>
        $"    /// <summary>{Describe(native) ?? $"<c>{native}</c>."}</summary>\n";

    public string TypeSummary(string native) =>
        $"/// <summary>{Describe(native) ?? $"The values of <c>{native}</c>."}</summary>\n";

    private string? Describe(string native) =>
        _texts.TryGetValue(native, out string? doc)
            ? $"{Direction().Replace(doc, "${name}, at ${azimuth}° azimuth and ${elevation}° elevation")} (<c>{native}</c>)."
            : null;

    private static string Clean(string comment)
    {
        string text = Whitespace().Replace(CommentMargin().Replace(comment, " "), " ").Trim();

        // Markup and lists of a longer comment say nothing in one sentence; its first paragraph does.
        int markup = text.IndexOf('\\', StringComparison.Ordinal);
        text = (markup < 0 ? text : text[..markup]).Trim().TrimEnd('.', ',', ':', ';');
        return text.Length == 0
            ? text
            : WebUtility
                .HtmlEncode(char.ToUpperInvariant(text[0]) + text[1..])
                .Replace("&#39;", "'", StringComparison.Ordinal)
                .Replace("&quot;", "\"", StringComparison.Ordinal);
    }

    // NAME = value,  /**< text */ of an enum member and #define NAME value /**< text */; some lack the arrow.
    [GeneratedRegex(
        @"^(?:#define[ \t]+|[ \t]+)(?<name>_?[A-Z][A-Za-z0-9_]*)\b[^\n;/]*/\*\*<?(?<doc>(?:(?!\*/).)*)\*/",
        RegexOptions.Multiline | RegexOptions.Singleline
    )]
    private static partial Regex Trailing();

    // /** text */ before an enum.
    [GeneratedRegex(
        @"/\*\*(?!<)(?<doc>(?:(?!\*/).)*)\*/\s*enum[ \t]+(?<name>\w+)[ \t]*\{",
        RegexOptions.Singleline
    )]
    private static partial Regex Leading();

    // A channel is followed by where its speaker stands: Front left 30 0.
    [GeneratedRegex(@"^(?<name>.+?) (?<azimuth>-?\d+(?:\.\d+)?) (?<elevation>-?\d+(?:\.\d+)?)$")]
    private static partial Regex Direction();

    [GeneratedRegex(@"\n\s*\*?")]
    private static partial Regex CommentMargin();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
