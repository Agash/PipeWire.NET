using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

// The calls into the interfaces of PipeWire and SPA. The headers have them as inline functions around one macro, which
// names the interface, the method, the version of the table that has it first and the parameters. The table's struct
// has the types.
sealed partial class InterfaceCalls
{
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "event",
        "lock",
        "object",
        "params",
    };

    private readonly Dictionary<
        (string Interface, string Method),
        (int Version, string[] Names)
    > _calls = [];
    private readonly StringBuilder _written = new();

    public InterfaceCalls(IEnumerable<string> headers)
    {
        foreach (Match call in headers.SelectMany(static h => Call().Matches(File.ReadAllText(h))))
        {
            string[] arguments =
            [
                .. call.Groups["arguments"].Value.Split(',').Select(static a => a.Trim()),
            ];

            // A call with a result names the result's type and the value without one first.
            if (call.Groups["kind"].Value == "r")
            {
                arguments = arguments[2..];
            }

            _ = _calls.TryAdd(
                (arguments[0], arguments[2]),
                (int.Parse(arguments[3], CultureInfo.InvariantCulture), arguments[4..])
            );
        }
    }

    // Adds the calls of an interface from the struct of its methods.
    public void Add(string text)
    {
        Match table = Table().Match(text);
        if (!table.Success)
        {
            return;
        }

        string name = table.Groups["name"].Value;
        foreach (Match field in Field().Matches(text))
        {
            string method = field.Groups["name"].Value;
            if (!_calls.TryGetValue((name, method.TrimStart('@')), out (int, string[]) call))
            {
                continue;
            }

            Write(name, method, SplitTypes(field.Groups["types"].Value), call.Item1, call.Item2);
        }
    }

    public string Text() =>
        $"namespace {Passes.Namespace};\n\ninternal static partial class {Passes.Abi.ClassName}\n{{\n{_written.ToString().TrimEnd('\n')}\n}}\n";

    private void Write(string name, string method, List<string> types, int version, string[] names)
    {
        // The first type is the interface's data, the last one the result.
        string result = types[^1];
        string[] parameters = [.. types[1..^1]];
        if (parameters.Length != names.Length)
        {
            throw new InvalidOperationException(
                $"{name}_{method}: the header passes {names.Length} arguments and the table takes {parameters.Length}."
            );
        }

        names = [.. names.Select(static n => Keywords.Contains(n) ? $"@{n}" : n)];
        string signature = string.Concat(parameters.Zip(names, static (t, n) => $", {t} {n}"));
        string call =
            $"table->{method}(methods.data{string.Concat(names.Select(static n => $", {n}"))})";
        string exists =
            $"table is not null{(version == 0 ? string.Empty : $" && table->version >= {version}")} && table->{method} is not null";
        string body = result switch
        {
            "void" =>
                $"            if ({exists})\n            {{\n                {call};\n            }}\n",
            "int" =>
                $"            return {exists}\n                ? {call}\n                : -{Passes.Libc.ClassName}.EOPNOTSUPP;\n",
            _ when result.EndsWith('*') => $"            return {exists} ? {call} : null;\n",
            _ => throw new InvalidOperationException($"{name}_{method} returns {result}."),
        };
        _written.Append(
            CultureInfo.InvariantCulture,
            $$"""
                /// <safety>The object is alive, and every pointer is one the header's documentation of the method allows.</safety>
                internal static unsafe {{result}} {{name}}_{{method.TrimStart(
                '@'
            )}}({{name}}* @object{{signature}})
                {
                    unsafe
                    {
                        // SAFETY: the caller keeps to the obligation above, and a method the object does not have is not called.
                        spa_callbacks methods = ((spa_interface*)@object)->cb;
                        var table = ({{name}}_methods*)methods.funcs;
            {{body}}        }
                }


            """
        );
    }

    // The arguments of a function pointer type, which can be function pointers themselves.
    private static List<string> SplitTypes(string types)
    {
        List<string> split = [];
        int depth = 0;
        int start = 0;
        for (int i = 0; i < types.Length; i++)
        {
            switch (types[i])
            {
                case '<':
                    depth++;
                    break;
                case '>':
                    depth--;
                    break;
                case ',' when depth == 0:
                    split.Add(types[start..i].Trim());
                    start = i + 1;
                    break;
            }
        }

        split.Add(types[start..].Trim());
        return split;
    }

    [GeneratedRegex(
        @"\bspa_api_method(?:_fast)?_(?<kind>[rv])\((?<arguments>(?:[^();]|\([^()]*\))*)\);"
    )]
    private static partial Regex Call();

    [GeneratedRegex(@"^internal partial struct (?<name>\w+)_methods$", RegexOptions.Multiline)]
    private static partial Regex Table();

    [GeneratedRegex(
        @"^    public unsafe delegate\* unmanaged\[Cdecl\]<(?<types>.*)> (?<name>@?\w+);$",
        RegexOptions.Multiline
    )]
    private static partial Regex Field();
}
