#pragma warning disable CA2016 // A message is written to its end, whatever was cancelled.
#pragma warning disable CA1303 // The texts of a sample are English only.
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;

namespace PipeWire.NET.SampleConsole;

// Read-only graph exploration plus the two safe control reads. Volume writes need --set/--mute
// spelled out; nothing here changes state by default.
[SupportedOSPlatform("linux")]
internal static class GraphCommands
{
    public static async Task<int> ListAsync(CancellationToken cancellationToken)
    {
        await using Session session = await Session
            .ConnectAsync("sample-list", cancellationToken)
            .ConfigureAwait(false);
        PipeWireGraphSnapshot graph = session.Registry.Current;

        Console.WriteLine(
            string.Create(CultureInfo.InvariantCulture, $"Graph version {graph.Version}: ")
                + $"{graph.Nodes.Length} nodes, {graph.Ports.Length} ports, "
                + $"{graph.Links.Length} links, {graph.Devices.Length} devices, "
                + $"{graph.Clients.Length} clients."
        );

        Console.WriteLine("Nodes:");
        foreach (PipeWireNode node in graph.Nodes)
        {
            int ports = 0;
            foreach (PipeWirePort _ in graph.GetPortsForNode(node.Id))
            {
                ports++;
            }

            Console.WriteLine($"  [{node.Id, 4}] {node.Description ?? node.Name ?? "<no name>"}");
            Console.WriteLine(
                $"           class={node.MediaClass ?? "?"} "
                    + string.Create(
                        CultureInfo.InvariantCulture,
                        $"media={node.Media} flow={node.Flow} ports={ports}"
                    )
            );
        }

        if (graph.Devices.Length > 0)
        {
            Console.WriteLine("Devices:");
            foreach (PipeWireDevice device in graph.Devices)
            {
                Console.WriteLine(
                    $"  [{device.Id, 4}] {device.Description ?? device.Name} "
                        + $"({device.Api ?? "?"})"
                );
            }
        }

        if (graph.Links.Length > 0)
        {
            Console.WriteLine("Links:");
            foreach (PipeWireLink link in graph.Links)
            {
                (PipeWirePort? output, PipeWirePort? input) = graph.GetEndpoints(link);
                Console.WriteLine(
                    $"  [{link.Id, 4}] "
                        + $"{output?.NodeId}:{output?.Name ?? "?"} -> "
                        + $"{input?.NodeId}:{input?.Name ?? "?"}"
                );
            }
        }

        foreach (PipeWireMetadata metadata in graph.Metadata)
        {
            Console.WriteLine($"Metadata [{metadata.Id}] {metadata.Name ?? "?"}");
        }

        return 0;
    }

    public static async Task<int> MonitorAsync(CancellationToken cancellationToken)
    {
        // Runs until interrupted, so it wants to know if the daemon goes away rather than watching
        // a graph that can no longer change.
        using var lost = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        await using Session session = await Session
            .ConnectAsync("sample-monitor", lost, cancellationToken)
            .ConfigureAwait(false);

        Console.WriteLine("Watching the graph; Ctrl+C stops.");

        // A watcher hears about every global going away. A proxy hears about its own object only,
        // which is the signal you get when you hold one object and never built a snapshot. Bound
        // here against whatever sink is present so the sample shows both in one run.
        PipeWireNode? watched = session.Registry.Current.Nodes.FirstOrDefault(n =>
            n.MediaClass == "Audio/Sink"
        );

        PipeWireNodeProxy? proxy = null;
        if (watched is not null)
        {
            proxy = await session.Registry.BindAsync(watched, cancellationToken);
            proxy.Removed += (_, _) =>
                Console.WriteLine($"  the daemon destroyed node {watched.Id} ('{watched.Name}')");

            Console.WriteLine($"Also watching node {watched.Id} ('{watched.Name}') for removal.");
        }

        try
        {
            await foreach (
                PipeWireGraphSnapshot graph in session
                    .Registry.WatchAsync(lost.Token)
                    .ConfigureAwait(false)
            )
            {
                Console.WriteLine(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"[{graph.Version}] nodes={graph.Nodes.Length} "
                    )
                        + $"ports={graph.Ports.Length} links={graph.Links.Length} "
                        + $"devices={graph.Devices.Length} clients={graph.Clients.Length}"
                );
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Ctrl+C is the normal exit, not an error.
        }
        finally
        {
            if (proxy is not null)
            {
                if (proxy.IsRemoved)
                {
                    Console.WriteLine("  the watched node is gone.");
                }

                await proxy.DisposeAsync().ConfigureAwait(false);
            }
        }

        return 0;
    }

    public static async Task<int> VolumeAsync(string[] args, CancellationToken cancellationToken)
    {
        string? target = args is [var first, ..] && first is not ['-', ..] ? first : null;
        string? setRaw = Program.OptionValue(args, "--set");
        bool mute = Program.HasFlag(args, "--mute");
        bool unmute = Program.HasFlag(args, "--unmute");

        float setLevel = 0;
        if (setRaw is not null)
        {
            if (
                !float.TryParse(
                    setRaw,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out setLevel
                )
                || float.IsNaN(setLevel)
                || setLevel < 0
                || setLevel > 1
            )
            {
                await Console.Error.WriteLineAsync(
                    $"--set takes a volume from 0 to 1, not '{setRaw}'."
                );
                return 2;
            }
        }

        if (mute && unmute)
        {
            await Console.Error.WriteLineAsync(
                "--mute and --unmute together make no sense; pick one."
            );
            return 2;
        }

        await using Session session = await Session
            .ConnectAsync("sample-volume", cancellationToken)
            .ConfigureAwait(false);

        PipeWireNode? node = target is null
            ? await DefaultSinkNodeAsync(session, cancellationToken).ConfigureAwait(false)
            : FindNode(session, target);
        if (node is null)
        {
            await Console.Error.WriteLineAsync(
                target is null
                    ? "No default sink in this session; name a node explicitly."
                    : $"No node matches '{target}'."
            );
            return Program.NothingToDo;
        }

        Console.WriteLine($"Node [{node.Id}] {node.Description ?? node.Name}:");

        await using PipeWireNodeProxy control = await session.Registry.BindAsync(
            node,
            cancellationToken
        );

        float? before = await control.GetVolumeAsync(cancellationToken).ConfigureAwait(false);
        bool? mutedBefore = await control.GetMutedAsync(cancellationToken).ConfigureAwait(false);
        Console.WriteLine($"  volume {Render(before)}, muted {Render(mutedBefore)}");

        if (setRaw is not null)
        {
            await control.SetVolumeAsync(setLevel, cancellationToken).ConfigureAwait(false);
            float? after = await control.GetVolumeAsync(cancellationToken).ConfigureAwait(false);
            Console.WriteLine($"  volume now {Render(after)}");
        }

        if (mute || unmute)
        {
            await control.SetMutedAsync(mute, cancellationToken).ConfigureAwait(false);
            bool? after = await control.GetMutedAsync(cancellationToken).ConfigureAwait(false);
            Console.WriteLine($"  muted now {Render(after)}");
        }

        return 0;
    }

    public static async Task<int> DefaultsAsync(CancellationToken cancellationToken)
    {
        await using Session session = await Session
            .ConnectAsync("sample-defaults", cancellationToken)
            .ConfigureAwait(false);

        PipeWireMetadataProxy? defaults = await session.Registry.BindMetadataAsync(
            "default",
            cancellationToken
        );
        if (defaults is null)
        {
            await Console.Error.WriteLineAsync(
                "No 'default' metadata store; this session has no session manager."
            );
            return Program.NothingToDo;
        }

        await using (defaults)
        {
            var devices = new PipeWireDefaultDevices(defaults);
            Console.WriteLine($"Default sink:   {devices.AudioSink ?? "<none>"}");
            Console.WriteLine($"Default source: {devices.AudioSource ?? "<none>"}");
        }

        PipeWireMetadataProxy? settings = await session.Registry.BindMetadataAsync(
            "settings",
            cancellationToken
        );
        if (settings is null)
        {
            return 0;
        }

        await using (settings)
        {
            var clock = new PipeWireClockSettings(settings);
            Console.WriteLine($"Clock rate:     {Render(clock.Rate)} Hz");
            Console.WriteLine($"Clock quantum:  {Render(clock.Quantum)}");
            Console.WriteLine(
                $"Quantum range:  {Render(clock.MinQuantum)}..{Render(clock.MaxQuantum)}"
            );
            Console.WriteLine($"Forced rate:    {Render(clock.ForcedRate)}");
            Console.WriteLine($"Forced quantum: {Render(clock.ForcedQuantum)}");
        }

        return 0;
    }

    // The default sink node: metadata names the node, the registry resolves it.
    internal static async Task<PipeWireNode?> DefaultSinkNodeAsync(
        Session session,
        CancellationToken cancellationToken
    )
    {
        PipeWireMetadataProxy? store = await session.Registry.BindMetadataAsync(
            "default",
            cancellationToken
        );
        if (store is null)
        {
            return null;
        }

        await using (store)
        {
            string? name = new PipeWireDefaultDevices(store).AudioSink;
            if (name is null)
            {
                return null;
            }

            return FindNode(session, name);
        }
    }

    // Numeric id first, then a case-insensitive fragment of the node or description.
    internal static PipeWireNode? FindNode(Session session, string target)
    {
        if (uint.TryParse(target, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint id))
        {
            foreach (PipeWireNode node in session.Registry.Nodes)
            {
                if (node.Id == id)
                {
                    return node;
                }
            }

            return null;
        }

        PipeWireNode? first = null;
        int matches = 0;
        foreach (PipeWireNode node in session.Registry.Nodes)
        {
            string haystack = $"{node.Name} {node.Description}";
            if (haystack.Contains(target, StringComparison.OrdinalIgnoreCase))
            {
                first ??= node;
                matches++;
            }
        }

        if (matches > 1)
        {
            // ! Checked above: there is at least one match.
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"  '{target}' matches {matches} nodes; using [{first!.Id}]."
                )
            );
        }

        return first;
    }

    private static string Render(float? value) =>
        value.HasValue ? value.Value.ToString("F2", CultureInfo.InvariantCulture) : "<unknown>";

    private static string Render(bool? value)
    {
        if (value.HasValue)
        {
            return value.Value ? "yes" : "no";
        }

        return "<unknown>";
    }

    private static string Render(int? value) =>
        value.HasValue ? value.Value.ToString(CultureInfo.InvariantCulture) : "<unset>";
}
