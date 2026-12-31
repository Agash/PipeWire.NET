using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;

// The native headers the bindings come from, at the versions inputs.json pins.
static class PinnedHeaders
{
    public static async Task<string> FetchAsync(
        string cacheDir,
        string name,
        string url,
        string sha256
    )
    {
        string dir = Path.Combine(cacheDir, name);
        string archive = Path.Combine(cacheDir, $"{name}.tar.gz");
        string marker = Path.Combine(dir, ".sha256");
        if (File.Exists(marker) && (await File.ReadAllTextAsync(marker)).Trim() == sha256)
        {
            return SingleSubdirectory(dir);
        }

        Directory.CreateDirectory(cacheDir);
        using (HttpClient http = new())
        {
            await using Stream body = await http.GetStreamAsync(new Uri(url));
            await using FileStream file = File.Create(archive);
            await body.CopyToAsync(file);
        }

        string actual;
        await using (FileStream hashed = File.OpenRead(archive))
        {
            actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(hashed));
        }

        if (!string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"{name}: {url} hashed to {actual}, inputs.json pins {sha256}."
            );
        }

        Folders.Delete(dir);
        Directory.CreateDirectory(dir);
        await using (FileStream file = File.OpenRead(archive))
        await using (GZipStream gzip = new(file, CompressionMode.Decompress))
        {
            await TarFile.ExtractToDirectoryAsync(gzip, dir, overwriteFiles: true);
        }

        await File.WriteAllTextAsync(marker, sha256);
        File.Delete(archive);
        return SingleSubdirectory(dir);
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

    private static string SingleSubdirectory(string dir) =>
        Directory.GetDirectories(dir) is [string only]
            ? only
            : throw new InvalidDataException($"{dir} should hold one extracted root.");
}
