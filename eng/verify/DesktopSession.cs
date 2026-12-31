using System.Diagnostics;

// The session of the signed-in user, run by systemd: the real sound cards and everything the desktop has open.
sealed class DesktopSession : IAsyncDisposable
{
    private static readonly string[] Services = ["pipewire", "pipewire-pulse", "wireplumber"];

    private bool _patched;

    private DesktopSession(string runtimeFolder) =>
        Environment = new Dictionary<string, string>
        {
            ["XDG_RUNTIME_DIR"] = runtimeFolder,
            ["DBUS_SESSION_BUS_ADDRESS"] = $"unix:path={runtimeFolder}/bus",
        };

    public IReadOnlyDictionary<string, string> Environment { get; }

    public int DaemonId => IdOf("pipewire");

    public int ManagerId => IdOf("wireplumber");

    // Null when nobody is signed in.
    public static DesktopSession? Find() =>
        System.Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } folder
        && File.Exists(Path.Combine(folder, "pipewire-0"))
            ? new(folder)
            : null;

    public async Task<bool> AnswersAsync() =>
        (
            await Commands.CaptureAsync(["wpctl", "status"], Environment, TimeSpan.FromSeconds(5))
        ).Succeeded;

    // Runs the session on a patched PipeWire until this is disposed.
    public async Task<bool> PatchAsync(PatchedPipeWire build)
    {
        _patched = true;
        await SystemctlAsync(
            "set-environment",
            $"PIPEWIRE_MODULE_DIR={build.Modules}",
            $"LD_LIBRARY_PATH={build.Libraries}"
        );
        await RestartAsync();
        return PatchedPipeWire.IsLoaded(DaemonId, build.Library)
            && PatchedPipeWire.IsLoaded(DaemonId, build.MetadataModule);
    }

    // It is the machine's sound, so a session that no longer answers is started again.
    public async Task RestartAsync()
    {
        await SystemctlAsync(["restart", .. Services]);
        var watch = Stopwatch.StartNew();
        using PeriodicTimer retry = new(TimeSpan.FromSeconds(1));
        while (!await AnswersAsync())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(30))
            {
                Report.Error("The desktop session did not come back.");
                return;
            }

            await retry.WaitForNextTickAsync();
        }
    }

    // The errors its daemons logged since a time.
    public async Task<string[]> ErrorsSinceAsync(DateTimeOffset start)
    {
        CommandOutput journal = await Commands.CaptureAsync(
            [
                "journalctl",
                "--user",
                "--since",
                $"@{start.ToUnixTimeSeconds()}",
                "-p",
                "err",
                "-u",
                "pipewire",
                "-u",
                "wireplumber",
                "--no-pager",
                "-q",
                "-o",
                "short-precise",
            ],
            Environment
        );
        return journal.Text.Split('\n');
    }

    public async ValueTask DisposeAsync()
    {
        if (_patched)
        {
            await SystemctlAsync("unset-environment", "PIPEWIRE_MODULE_DIR", "LD_LIBRARY_PATH");
            await RestartAsync();
        }
    }

    private async Task SystemctlAsync(params string[] arguments)
    {
        CommandOutput result = await Commands.CaptureAsync(
            ["systemctl", "--user", .. arguments],
            Environment
        );
        if (!result.Succeeded)
        {
            Report.Error($"systemctl {arguments[0]}: {result.Errors}");
        }
    }

    // systemd knows the service's own process; a private session has one of the same name.
    private int IdOf(string service)
    {
        using Process ask = Process.Start(
            new ProcessStartInfo(
                "systemctl",
                ["--user", "show", "--value", "--property=MainPID", service]
            )
            {
                RedirectStandardOutput = true,
            }
        )!;
        string text = ask.StandardOutput.ReadToEnd();
        return int.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
    }
}
