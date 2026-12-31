using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

// The PipeWire eng/PatchPipeWire.cs builds: the installed release with the fixes in eng/patches.
sealed partial record PatchedPipeWire(string Root)
{
    public static string DefaultRoot =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".cache",
            "pipewire-net",
            "patched"
        );

    public string Modules => Path.Combine(Root, "modules");

    public string Libraries => Path.Combine(Root, "lib");

    public string MetadataModule => Path.Combine(Modules, "libpipewire-module-metadata.so");

    public string Library => Path.Combine(Libraries, "libpipewire-0.3.so.0");

    // Null when there is no build of the version the machine runs.
    public static PatchedPipeWire? Find(string root, string installedVersion)
    {
        PatchedPipeWire build = new(root);
        return new[] { build.MetadataModule, build.Library }.All(file =>
            VersionOf(file) == installedVersion
        )
            ? build
            : null;
    }

    // Whether a process loaded a file of this build.
    public static bool IsLoaded(int processId, string file)
    {
        using var process = Process.GetProcessById(processId);
        string resolved = File.ResolveLinkTarget(file, returnFinalTarget: true)?.FullName ?? file;
        return process
            .Modules.Cast<ProcessModule>()
            .Any(module => module.FileName == file || module.FileName == resolved);
    }

    // A PipeWire library holds the release it was built as.
    private static string? VersionOf(string file) =>
        File.Exists(file)
            ? Version().Match(Encoding.Latin1.GetString(File.ReadAllBytes(file))).Groups[1].Value
            : null;

    [GeneratedRegex(@"\0(\d+\.\d+\.\d+)\0")]
    private static partial Regex Version();
}
