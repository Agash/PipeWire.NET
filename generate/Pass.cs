// One run of ClangSharp: the headers it reads and what it makes of them.
sealed record Pass(string Name, string ClassName, string[] Headers)
{
    // The headers to parse, where they are not the ones to generate from: glibc's own parts refuse to be included.
    public string[] Entry { get; init; } = [];

    // Declaration-name allow list (--include, with globs); empty means everything in the headers.
    public string[] Includes { get; init; } = [];

    public string[] Excludes { get; init; } = [];

    // C type names and their names here (--remap-type).
    public Dictionary<string, string> Types { get; init; } = [];

    // The library of an import, where it is not the one of the pass (--with-library-path).
    public Dictionary<string, string> Libraries { get; init; } = [];

    // Macros come through as constants. ClangSharp reports every macro it cannot translate, so a pass with
    // macros tolerates those reports and the pass for the ABI, which has none, tolerates nothing.
    public bool Macros { get; init; }
}
