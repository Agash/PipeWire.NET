using System.Globalization;
using System.Text.Json.Nodes;

// The objects of a session and the open descriptors of its daemons.
//
// Taken before a run and after its test hosts ended, two of them show what the run left behind.
sealed class SessionSnapshot
{
    // Everything else, such as a factory loaded on demand, may settle at a new count.
    private static readonly HashSet<string> Kinds =
    [
        "Node",
        "Port",
        "Link",
        "Client",
        "Device",
        "Metadata",
    ];

    // The programs a run starts. The desktop's own come and go while it runs.
    private static readonly HashSet<string> Programs =
    [
        "dotnet",
        "PipeWire.NET.Tests",
        "gst-launch-1.0",
        "pw-cat",
        "pw-play",
        "pw-record",
        "pw-loopback",
        "pw-metadata",
        "pw-cli",
        "pw-link",
        "pw-dump",
        "pw-top",
        "pactl",
        "wpctl",
    ];

    private readonly Dictionary<string, SessionObject> _objects = [];
    private readonly Dictionary<string, int> _counts = [];
    private readonly Dictionary<string, int?> _descriptors = [];

    public static async Task<SessionSnapshot> TakeAsync(
        IReadOnlyDictionary<string, string> session,
        int daemonId,
        int managerId
    )
    {
        // A daemon that just restarted answers only once it has probed the sound cards.
        CommandOutput dump = await Commands.CaptureAsync(
            ["pw-dump"],
            session,
            TimeSpan.FromMinutes(2)
        );
        if (!dump.Succeeded)
        {
            throw new InvalidOperationException($"The session cannot be read: {dump.Errors}");
        }

        SessionSnapshot snapshot = new();
        JsonNode[] all = [.. JsonNode.Parse(dump.Text)!.AsArray().OfType<JsonNode>()];
        Dictionary<string, (string Program, int? Process)> clients = all.Where(static o =>
                Kind(o) == "Client"
            )
            .ToDictionary(
                static o => o["id"]!.ToString(),
                static o =>
                    (
                        Property(o, "application.process.binary") ?? "?",
                        ProcessId(
                            Property(o, "application.process.id") ?? Property(o, "pipewire.sec.pid")
                        )
                    )
            );
        foreach (JsonNode o in all)
        {
            string kind = Kind(o);
            snapshot._counts[kind] = snapshot._counts.GetValueOrDefault(kind) + 1;
            if (!Kinds.Contains(kind))
            {
                continue;
            }

            string id = o["id"]!.ToString();
            string? owner = kind == "Client" ? id : Property(o, "client.id");
            (string program, int? process) = owner is null
                ? ("?", null)
                : clients.GetValueOrDefault(owner, ("?", null));
            string name = Property(o, "node.name")
                ?? Property(o, "metadata.name")
                ?? Property(o, "application.name")
                ?? "";

            // An id is given out again once its object is gone, a serial never.
            snapshot._objects[Property(o, "object.serial") ?? $"id {id}"] = new(
                kind,
                id,
                name,
                program,
                process
            );
        }

        snapshot._descriptors["pipewire"] = Descriptors(daemonId);
        snapshot._descriptors["wireplumber"] = Descriptors(managerId);
        return snapshot;
    }

    // Reports what is there now and was not before, of what a run made. The slack is how many more descriptors a daemon
    // may hold after a busy run: a leak in every test is hundreds.
    public void ReportLeaksSince(SessionSnapshot before, int descriptorSlack)
    {
        foreach (
            string kind in _counts.Keys.Union(before._counts.Keys).Order(StringComparer.Ordinal)
        )
        {
            Console.WriteLine(
                $"  {kind, -16} {before._counts.GetValueOrDefault(kind), 5} -> {_counts.GetValueOrDefault(kind), 5}"
            );
        }

        foreach ((string serial, SessionObject o) in _objects)
        {
            if (before._objects.ContainsKey(serial))
            {
                continue;
            }

            // The snapshot's own connection, and what belongs to the daemon or the session manager.
            if (o.Program is "pw-dump" or "?" || o.Process is not { } process)
            {
                Console.WriteLine($"  new, the session's own: {o}");
            }
            else if (Programs.Contains(o.Program) || !Directory.Exists($"/proc/{process}"))
            {
                Report.Error($"left behind: {o}");
            }
            else
            {
                Console.WriteLine($"  new, another program's: {o}");
            }
        }

        foreach ((string daemon, int? now) in _descriptors)
        {
            int? then = before._descriptors[daemon];
            Console.WriteLine($"  {daemon} descriptors {then} -> {now}");
            if (now is null || then is null)
            {
                Report.Error($"{daemon} was gone at a snapshot");
            }
            else if (now - then > descriptorSlack)
            {
                Report.Error($"{daemon} holds {now - then} more descriptors");
            }
        }
    }

    private static string Kind(JsonNode o) => o["type"]?.ToString().Split(':')[^1] ?? "?";

    private static string? Property(JsonNode o, string name) =>
        (o["info"]?["props"]?[name] ?? o["props"]?[name])?.ToString();

    private static int? ProcessId(string? text) =>
        int.TryParse(text, CultureInfo.InvariantCulture, out int id) ? id : null;

    private static int? Descriptors(int process)
    {
        string folder = $"/proc/{process}/fd";
        return Directory.Exists(folder)
            ? Directory.EnumerateFileSystemEntries(folder).Count()
            : null;
    }

    private sealed record SessionObject(
        string Kind,
        string Id,
        string Name,
        string Program,
        int? Process
    );
}
