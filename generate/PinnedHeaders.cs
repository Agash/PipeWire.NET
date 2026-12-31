using System.Diagnostics;

// The native headers the bindings come from, at the commits inputs.json pins. A commit's id is the hash of everything in
// it and git checks it, while the archives a forge makes of a commit change with the forge.
static class PinnedHeaders
{
    public static async Task<string> FetchAsync(
        string cacheDir,
        string name,
        string repository,
        string commit
    )
    {
        string dir = Path.Combine(cacheDir, name);
        string marker = Path.Combine(dir, ".commit");
        if (File.Exists(marker) && (await File.ReadAllTextAsync(marker)).Trim() == commit)
        {
            return dir;
        }

        Folders.Delete(dir);
        Directory.CreateDirectory(dir);
        await GitAsync(dir, "init", "--quiet");
        await GitAsync(dir, "fetch", "--quiet", "--depth", "1", repository, commit);
        await GitAsync(dir, "checkout", "--quiet", "--detach", commit);
        await File.WriteAllTextAsync(marker, commit);
        return dir;
    }

    // pipewire/version.h is written by meson from version.h.in; the numbers are the pinned release's.
    public static void WritePipeWireVersion(string sourceRoot, string version)
    {
        string directory = Path.Combine(sourceRoot, "src", "pipewire");
        string[] parts = version.Split('.');
        string header = File.ReadAllText(Path.Combine(directory, "version.h.in"))
            .Replace("@PIPEWIRE_VERSION_MAJOR@", parts[0], StringComparison.Ordinal)
            .Replace("@PIPEWIRE_VERSION_MINOR@", parts[1], StringComparison.Ordinal)
            .Replace("@PIPEWIRE_VERSION_MICRO@", parts[2], StringComparison.Ordinal)
            .Replace("@PIPEWIRE_API_VERSION@", "\"0.3\"", StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(directory, "version.h"), header);
    }

    private static async Task GitAsync(string dir, params string[] arguments)
    {
        using Process git = Process.Start(
            new ProcessStartInfo("git", arguments) { WorkingDirectory = dir }
        )!;
        await git.WaitForExitAsync();
        if (git.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"git {string.Join(' ', arguments)} ended with {git.ExitCode}."
            );
        }
    }
}
