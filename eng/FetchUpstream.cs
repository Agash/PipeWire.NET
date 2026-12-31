#!/usr/bin/env dotnet
// Clones the sources this library is written against into external/, to read: what the daemon does is answered by its
// source. Nothing there is built or shipped, and git ignores the folder.
//
//   dotnet run eng/FetchUpstream.cs
//
// Where to look:
//
//   pipewire/src/pipewire/      the client library and the daemon's objects
//   pipewire/src/modules/       the export types: metadata, client-node, client-device, protocol-native
//   pipewire/spa/include/spa/   the SPA headers the pod layer mirrors
//   pipewire/src/tools/         pw-cli, pw-dump, pw-link and pw-cat as reference consumers
//   pipewire/src/gst/           pipewiresrc and pipewiresink, the reference stream users
//   wireplumber/lib/wp/         the session manager's wrapper over the same API
//   gstreamer/subprojects/      how a large consumer drives negotiation

#:property PublishAot=false
#:property GenerateDocumentationFile=false

using System.Diagnostics;
using System.Text.Json.Nodes;

string repository = Path.GetDirectoryName(Path.GetDirectoryName(SourcePath()))!;
string external = Path.Combine(repository, "external");
Directory.CreateDirectory(external);

// The release the bindings are generated from.
JsonNode inputs = JsonNode.Parse(
    await File.ReadAllTextAsync(Path.Combine(repository, "generate", "inputs.json"))
)!;
(string Name, string Group, string Version)[] sources =
[
    ("pipewire", "pipewire", inputs["pipewire"]!["version"]!.GetValue<string>()),
    ("wireplumber", "pipewire", "0.5.21"),
    ("gstreamer", "gstreamer", "1.28.10"),
];
foreach ((string name, string group, string version) in sources)
{
    string folder = Path.Combine(external, name);
    if (Directory.Exists(folder))
    {
        Console.WriteLine($"{name}: already there");
        continue;
    }

    using Process git = Process.Start(
        "git",
        [
            "clone",
            "--depth",
            "1",
            "--branch",
            version,
            $"https://gitlab.freedesktop.org/{group}/{name}.git",
            folder,
        ]
    );
    await git.WaitForExitAsync();
    if (git.ExitCode != 0)
    {
        return git.ExitCode;
    }
}

return 0;

static string SourcePath([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
