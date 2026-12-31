#!/usr/bin/env dotnet
// Builds the PipeWire release the machine runs with the fixes in eng/patches, for eng/Verify.cs. Run it again after a
// PipeWire upgrade: a build of another version is not used.
//
//   dotnet run eng/PatchPipeWire.cs -- [folder]
//
// Needs git, meson, ninja and a C compiler.

#:property PublishAot=false
#:property GenerateDocumentationFile=false
#:include session/Commands.cs
#:include session/LinuxOnly.cs
#:include verify/PatchedPipeWire.cs

using System.Text.RegularExpressions;

string root = args is [string named] ? Path.GetFullPath(named) : PatchedPipeWire.DefaultRoot;
PatchedPipeWire result = new(root);
string patches = Path.Combine(Path.GetDirectoryName(SourcePath())!, "patches");
CommandOutput installed = await Commands.CaptureAsync(["pipewire", "--version"]);
string version = Regex.Match(installed.Text, @"\d+\.\d+\.\d+").Value;
Console.WriteLine($"installed: PipeWire {version}");

// Nothing half built may pass for a patched build.
foreach (string folder in (string[])[result.Modules, result.Libraries])
{
    if (Directory.Exists(folder))
    {
        Directory.Delete(folder, recursive: true);
    }
}

string work = Directory.CreateTempSubdirectory("patched-pipewire-").FullName;
try
{
    string source = Path.Combine(work, "source");
    string build = Path.Combine(work, "build");
    await RequireAsync(
        "git",
        "clone",
        "--quiet",
        "--depth",
        "1",
        "--branch",
        version,
        "https://gitlab.freedesktop.org/pipewire/pipewire.git",
        source
    );
    foreach (
        string patch in Directory.EnumerateFiles(patches, "*.patch").Order(StringComparer.Ordinal)
    )
    {
        await RequireAsync("git", "-C", source, "apply", patch);
        Console.WriteLine($"applied {Path.GetFileName(patch)}");
    }

    await RequireAsync(
        "meson",
        "setup",
        build,
        source,
        "-Dauto_features=disabled",
        "-Dexamples=disabled",
        "-Dtests=disabled",
        "-Dman=disabled",
        "-Ddocs=disabled",
        "-Dsession-managers=[]",
        "-Dprefix=/usr",
        "-Dlibdir=lib",
        "-Dsysconfdir=/etc",
        "-Dlocalstatedir=/var"
    );
    await RequireAsync("ninja", "-C", build, "--quiet");
    Copy(Path.Combine(build, "src", "modules"), "libpipewire-module-*.so", result.Modules);
    Copy(Path.Combine(build, "src", "pipewire"), "libpipewire-0.3.so.0", result.Libraries);
}
finally
{
    Directory.Delete(work, recursive: true);
}

if (PatchedPipeWire.Find(root, version) is null)
{
    Console.Error.WriteLine($"The build in {root} does not carry version {version}.");
    return 1;
}

Console.WriteLine($"built into {root}");
return 0;

static async Task RequireAsync(params string[] command)
{
    int exit = await Commands.RunAsync(command);
    if (exit != 0)
    {
        throw new InvalidOperationException($"{string.Join(' ', command)} ended with {exit}.");
    }
}

static void Copy(string from, string pattern, string to)
{
    Directory.CreateDirectory(to);
    foreach (string file in Directory.EnumerateFiles(from, pattern))
    {
        File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
    }
}

static string SourcePath([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
