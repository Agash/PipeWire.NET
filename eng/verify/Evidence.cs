using System.Diagnostics;
using System.Globalization;

// What a hung or crashed process was doing, read from its dump: a dump needs no right to attach to the process.
sealed class Evidence(string folder)
{
    // Where the test hosts of this run write a dump when they crash.
    public IReadOnlyDictionary<string, string> CrashDumps { get; } =
        new Dictionary<string, string>
        {
            ["DOTNET_DbgEnableMiniDump"] = "1",
            ["DOTNET_DbgMiniDumpType"] = "4",
            ["DOTNET_DbgMiniDumpName"] = Path.Combine(folder, "crash.%p.dmp"),
        };

    // Dumps a test host that stopped making progress, then ends it so the run goes on.
    public async Task EndHungAsync(Process host)
    {
        string dump = Path.Combine(folder, $"hang.{host.Id}.dmp");
        CommandOutput collected = await Commands.CaptureAsync(
            ["dotnet-dump", "collect", "-p", Text(host.Id), "-o", dump, "--type", "Full"],
            limit: TimeSpan.FromMinutes(5)
        );
        string program = host.MainModule!.FileName;
        if (File.Exists(dump))
        {
            await ReadAsync(dump, program, managed: true);
        }
        else
        {
            Console.WriteLine($"  no dump: {collected.Errors}");
        }

        host.Kill();
        await host.WaitForExitAsync();
    }

    // Reads the dumps written since the last call.
    public async Task ReadCrashesAsync(string program)
    {
        foreach (string dump in Directory.EnumerateFiles(folder, "crash.*.dmp").ToArray())
        {
            if (!File.Exists($"{dump}.native.txt"))
            {
                await ReadAsync(dump, program, managed: true);
            }
        }
    }

    // Reads the core systemd kept of a daemon that died.
    public async Task ReadDaemonAsync(int processId)
    {
        string core = Path.Combine(folder, $"daemon.{processId}.core");
        CommandOutput kept = await Commands.CaptureAsync(
            ["coredumpctl", "dump", Text(processId), "-o", core],
            limit: TimeSpan.FromMinutes(2)
        );
        if (kept.Succeeded)
        {
            await ReadAsync(core, "/usr/bin/pipewire", managed: false);
        }
        else
        {
            Console.WriteLine($"  no core of the daemon: {kept.Errors}");
        }
    }

    private static async Task ReadAsync(string dump, string program, bool managed)
    {
        TimeSpan limit = TimeSpan.FromMinutes(10);
        if (managed)
        {
            CommandOutput stacks = await Commands.CaptureAsync(
                [
                    "dotnet-dump",
                    "analyze",
                    dump,
                    "-c",
                    "clrthreads",
                    "-c",
                    "pe -lines",
                    "-c",
                    "clrstack -all",
                    "-c",
                    "exit",
                ],
                limit: limit
            );
            await File.WriteAllTextAsync($"{dump}.managed.txt", stacks.Text + stacks.Errors);
        }

        // Arch and CachyOS serve the symbols of the libraries they ship.
        CommandOutput native = await Commands.CaptureAsync(
            [
                "gdb",
                "-batch",
                "-q",
                "-iex",
                "set debuginfod enabled on",
                "-ex",
                "set pagination off",
                "-ex",
                "thread apply all bt 25",
                program,
                dump,
            ],
            new Dictionary<string, string>
            {
                ["DEBUGINFOD_URLS"] =
                    "https://debuginfod.archlinux.org https://debuginfod.cachyos.org",
            },
            limit
        );
        await File.WriteAllTextAsync($"{dump}.native.txt", native.Text + native.Errors);
        Console.WriteLine($"  stacks: {dump}.*.txt");
    }

    private static string Text(int number) => number.ToString(CultureInfo.InvariantCulture);
}
