using System.Diagnostics;
using System.Runtime.InteropServices;

// Runs ClangSharpPInvokeGenerator, the local tool of this repository.
sealed class ClangSharp(string repoRoot, string workDir, Dictionary<string, string[]> includeRoots)
{
    // The libclang packages and the clang whose builtin headers it reads have to share a major: a libclang given
    // another major's headers parses less and still reports success.
    private const string PackageVersion = "23.1.5";
    private static readonly string Major = PackageVersion.Split('.')[0];

    // What a pass with macros may report: macros that take arguments, and glibc's __attribute_const__, a hint for
    // the optimiser.
    private static readonly string[] Tolerated =
    [
        "Function like macro definition records are not supported",
        "Unsupported attribute: 'Const'",
    ];

    private readonly string _resourceDirectory = FindResourceDirectory();
    private readonly string _nativeLibraries = FindNativeLibraries();

    // Generates a pass into a folder of its own and returns the folder.
    public async Task<string> RunAsync(Pass pass, string step, IReadOnlyList<string> naming)
    {
        string output = Path.Combine(workDir, step);
        Folders.Delete(output);
        Directory.CreateDirectory(output);

        // ClangSharp emits only what was parsed, and reports nothing for a header that was not.
        string root = Path.Combine(workDir, $"{step}.h");
        await File.WriteAllTextAsync(
            root,
            string.Concat(
                (
                    pass.Entry is [] ? pass.Headers.Select(static h => h.Split(':')[1]) : pass.Entry
                ).Select(static h => $"#include <{h}>\n")
            )
        );

        string responseFile = Path.Combine(workDir, $"{step}.rsp");
        await File.WriteAllLinesAsync(responseFile, [.. Options(pass), .. naming]);
        (int exitCode, string log) = await StartAsync(
            $"@{responseFile}",
            "--file",
            root,
            "--resource-directory",
            _resourceDirectory,
            "--output",
            output
        );
        await File.WriteAllTextAsync(Path.Combine(workDir, $"{step}.log"), log);

        // The exit code counts the reports, so it says nothing the log does not.
        List<string> unexpected =
        [
            .. log.Split('\n')
                .Select(static l => l.Trim())
                .Where(static l =>
                    l.StartsWith("Error", StringComparison.OrdinalIgnoreCase)
                    || l.StartsWith("Warning", StringComparison.OrdinalIgnoreCase)
                    || l.Contains(" error: ", StringComparison.Ordinal)
                    || l.Contains("anonymous enum", StringComparison.Ordinal)
                )
                .Where(l =>
                    !pass.Macros
                    || !Tolerated.Any(t => l.Contains(t, StringComparison.OrdinalIgnoreCase))
                ),
        ];
        return
            exitCode >= 0
            && unexpected.Count == 0
            && File.Exists(Path.Combine(output, $"{pass.ClassName}.cs"))
            ? output
            : throw new InvalidOperationException(
                $"{step}: exit {exitCode}, {unexpected.Count} unexpected report(s)\n{string.Join('\n', unexpected.Take(40))}"
            );
    }

    public string Locate(string header)
    {
        string[] parts = header.Split(':');
        return includeRoots[parts[0]]
            .Select(r => Path.Combine(r, parts[1]))
            .FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException($"{header} is in none of its include directories.");
    }

    private IEnumerable<string> Options(Pass pass)
    {
        List<string> options =
        [
            "--config",
            "file=multi",
            "codegen=preview",
            "types=unix",
            "--generate",
            "file-scoped-namespaces",
            "--language",
            "c",
            "--namespace",
            Passes.Namespace,
            "--method-class-name",
            pass.ClassName,
            "--library-path",
            Passes.Library,
            "--with-access-specifier",
            "*=Internal",
        ];
        options.InsertRange(
            options.IndexOf("--language"),
            pass.Macros
                ? ["macro-bindings"]
                : ["disable-runtime-marshalling", "helper-types", "funcs-with-body=false"]
        );

        void Add(string option, IEnumerable<string> values)
        {
            foreach (string value in values)
            {
                options.Add(option);
                options.Add(value);
            }
        }

        Add("--include-directory", includeRoots.Values.SelectMany(static r => r));
        Add("--traverse", pass.Headers.Select(Locate));
        Add("--include", pass.Includes);
        Add("--exclude", pass.Excludes);
        Add("--remap-type", pass.Types.Select(static t => $"{t.Key}={t.Value}"));
        Add("--with-library-path", pass.Libraries.Select(static l => $"{l.Key}={l.Value}"));
        return options;
    }

    private async Task<(int ExitCode, string Log)> StartAsync(params string[] arguments)
    {
        ProcessStartInfo start = new(
            "dotnet",
            ["tool", "run", "ClangSharpPInvokeGenerator", "--", .. arguments]
        )
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = repoRoot,
        };
        start.Environment["LD_LIBRARY_PATH"] =
            $"{_nativeLibraries}:{Environment.GetEnvironmentVariable("LD_LIBRARY_PATH")}";
        using Process process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start ClangSharp.");
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await output + await error);
    }

    private static string FindResourceDirectory() =>
        new[]
        {
            $"/usr/lib/llvm-{Major}/lib/clang/{Major}",
            $"/usr/lib/clang/{Major}",
        }.FirstOrDefault(static c => File.Exists(Path.Combine(c, "include", "stddef.h")))
        ?? throw new InvalidOperationException($"clang {Major} is not installed.");

    private static string FindNativeLibraries()
    {
        string packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES")
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".nuget",
                "packages"
            );
        string rid = RuntimeInformation.RuntimeIdentifier;
        return string.Join(
            ':',
            new[] { "libclang", "libclangsharp" }.Select(p =>
                Path.Combine(
                    packages,
                    $"{p}.runtime.{rid}",
                    PackageVersion,
                    "runtimes",
                    rid,
                    "native"
                )
            )
        );
    }
}
