using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

// A PipeWire daemon and a WirePlumber of their own.
//
// WirePlumber keeps default nodes, routes and profiles in its state folder, so the session has folders of its own for
// configuration, state and data as well as for its socket: no run starts from what the last one, or the desktop, left.
sealed partial class PrivateSession : IAsyncDisposable
{
    private readonly string _folder = Directory
        .CreateTempSubdirectory("pipewire-session-")
        .FullName;
    private readonly Dictionary<string, string> _environment = [];
    private readonly SessionOptions _options;
    private Process? _bus;
    private Process? _daemon;
    private Process? _manager;

    private PrivateSession(SessionOptions options)
    {
        _options = options;
        foreach (string kind in new[] { "RUNTIME_DIR", "CONFIG_HOME", "STATE_HOME", "DATA_HOME" })
        {
            string path = Path.Combine(_folder, kind);
            Directory.CreateDirectory(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
            _environment[$"XDG_{kind}"] = path;
        }
    }

    // What a program needs to use this session.
    public IReadOnlyDictionary<string, string> Environment => _environment;

    public string DaemonLog => Path.Combine(_options.LogFolder, "pipewire.log");

    public string ManagerLog => Path.Combine(_options.LogFolder, "wireplumber.log");

    public int DaemonId => _daemon!.Id;

    public int ManagerId => _manager!.Id;

    public bool DaemonIsRunning => _daemon is { HasExited: false };

    // The session once both daemons answer, or null after saying why it did not come up.
    public static async Task<PrivateSession?> StartAsync(SessionOptions options)
    {
        Directory.CreateDirectory(options.LogFolder);
        PrivateSession session = new(options);
        try
        {
            if (await session.StartDaemonsAsync())
            {
                return session;
            }

            session.ShowLogs();
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }

        await session.DisposeAsync();
        return null;
    }

    // Whether the daemon and the session manager still answer a client.
    public async Task<bool> AnswersAsync() =>
        DaemonIsRunning
        && (
            await Commands.CaptureAsync(["wpctl", "status"], Environment, TimeSpan.FromSeconds(5))
        ).Succeeded;

    public void ShowLogs()
    {
        Report.Tail(DaemonLog, 300);
        Report.Tail(ManagerLog, 300);
    }

    // What is in the session, as PipeWire's own tools see it.
    public async Task ShowStateAsync()
    {
        string[][] questions =
        [
            ["pw-dump"],
            ["wpctl", "status"],
            ["pw-link", "-l", "-I"],
            ["pw-cli", "ls", "Client"],
            ["pw-metadata", "-n", "default"],
        ];
        foreach (string[] question in questions)
        {
            CommandOutput answer = await Commands.CaptureAsync(question, Environment);
            Report.Group(
                string.Join(' ', question),
                answer.Text.Split('\n').Take(400).Append(answer.Errors)
            );
        }
    }

    // What the daemon and the session manager are doing.
    public async Task ShowStacksAsync()
    {
        await Commands.ShowStacksAsync(DaemonId);
        await Commands.ShowStacksAsync(ManagerId);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (Process? process in new[] { _manager, _daemon, _bus })
        {
            if (process is null)
            {
                continue;
            }

            if (!process.HasExited)
            {
                process.Signal(PosixSignal.SIGTERM);
                using CancellationTokenSource patience = new(TimeSpan.FromSeconds(5));
                try
                {
                    await process.WaitForExitAsync(patience.Token);
                }
                catch (OperationCanceledException)
                {
                    process.Kill();
                    await process.WaitForExitAsync();
                }
            }

            process.Dispose();
        }

        Directory.Delete(_folder, recursive: true);
    }

    private async Task<bool> StartDaemonsAsync()
    {
        CommandOutput version = await Commands.CaptureAsync(["pipewire", "--version"]);
        if (!version.Succeeded)
        {
            Report.Error(version.Errors);
            return false;
        }

        // The daemon says its version only in the core's info, so the tests that depend on it are told here.
        _environment["PWNET_DAEMON_VERSION"] = VersionPattern().Match(version.Text).Value;
        if (_options.ModuleFolder is { } modules)
        {
            _environment["PIPEWIRE_MODULE_DIR"] = modules;
        }

        await StartBusAsync();
        Configure();

        _daemon = Start(DaemonLog, ["pipewire"], _options.LibraryFolder);
        if (
            !await AnsweredAsync(_daemon, "pipewire", async () =>
                (await Commands.CaptureAsync(["pw-cli", "info", "0"], Environment)).Succeeded
            )
        )
        {
            return false;
        }

        // Only now: WirePlumber ends when it finds no daemon to connect to.
        _manager = Start(
            ManagerLog,
            _options.WithoutHardware
                ? ["wireplumber", "--profile", "without-hardware"]
                : ["wireplumber"]
        );

        // The daemon answers for a session nobody manages too, so this waits for WirePlumber's own client. It adds the
        // profile to its name.
        return await AnsweredAsync(_manager, "wireplumber", async () =>
            (await Commands.CaptureAsync(["pw-dump"], Environment)).Text.Contains(
                "\"application.name\": \"WirePlumber",
                StringComparison.Ordinal
            )
        );
    }

    // WirePlumber 0.4 ends without a session bus, which a machine nobody is signed in to does not have.
    private async Task StartBusAsync()
    {
        const string address = "DBUS_SESSION_BUS_ADDRESS";
        if (System.Environment.GetEnvironmentVariable(address) is { Length: > 0 })
        {
            return;
        }

        ProcessStartInfo start = Commands.Describe(
            ["dbus-daemon", "--session", "--nofork", "--print-address"],
            Environment
        );
        start.RedirectStandardOutput = true;
        _bus = Process.Start(start)!;
        _environment[address] = await _bus.StandardOutput.ReadLineAsync()
            ?? throw new InvalidOperationException("dbus-daemon ended without an address.");
    }

    private void Configure()
    {
        string configuration = _environment["XDG_CONFIG_HOME"];
        if (_options.WithoutHardware)
        {
            string folder = Path.Combine(configuration, "wireplumber", "wireplumber.conf.d");
            Directory.CreateDirectory(folder);

            // Cameras stay: nothing holds one that is idle, and the camera tests bring a virtual one.
            File.WriteAllText(
                Path.Combine(folder, "50-without-hardware.conf"),
                """
                wireplumber.profiles = {
                  without-hardware = {
                    inherits = [ base ]
                    metadata.sm-settings = required
                    metadata.sm-objects = required
                    policy.standard = required
                    hardware.audio = disabled
                    hardware.bluetooth = disabled
                    hardware.video-capture = required
                  }
                }
                """
            );
        }

        if (_options.NullAudio)
        {
            string folder = Path.Combine(configuration, "pipewire", "pipewire.conf.d");
            Directory.CreateDirectory(folder);
            File.WriteAllText(
                Path.Combine(folder, "50-null-audio.conf"),
                """
                context.objects = [
                  { factory = adapter
                    args = {
                      factory.name   = support.null-audio-sink
                      node.name      = "pwnet-null-sink"
                      media.class    = Audio/Sink
                      object.linger  = true
                      audio.position = [ FL FR ]
                    }
                  }
                  { factory = adapter
                    args = {
                      factory.name   = support.null-audio-sink
                      node.name      = "pwnet-null-source"
                      media.class    = "Audio/Source/Virtual"
                      object.linger  = true
                      audio.position = [ FL FR ]
                    }
                  }
                ]
                """
            );
        }
    }

    // The daemons write into their logs from the first line on: what they say while starting is what explains a session
    // that does not come up.
    private Process Start(string log, string[] command, string? libraries = null)
    {
        ProcessStartInfo start = Commands.Describe(command, Environment);
        if (libraries is not null)
        {
            start.Environment["LD_LIBRARY_PATH"] = libraries;
        }

        using var output = File.OpenHandle(
            log,
            FileMode.Create,
            FileAccess.Write,
            FileShare.ReadWrite
        );
        start.StandardOutputHandle = output;
        start.StandardErrorHandle = output;
        return Process.Start(start)!;
    }

    private static async Task<bool> AnsweredAsync(
        Process process,
        string name,
        Func<Task<bool>> answers
    )
    {
        var watch = Stopwatch.StartNew();
        using PeriodicTimer retry = new(TimeSpan.FromMilliseconds(250));
        do
        {
            if (await answers())
            {
                Console.WriteLine($"{name} answered after {watch.Elapsed.TotalSeconds:0.0} s");
                return true;
            }

            if (process.HasExited)
            {
                Report.Error($"{name} ended with {process.ExitCode} while starting.");
                return false;
            }

            await retry.WaitForNextTickAsync();
        } while (watch.Elapsed < TimeSpan.FromSeconds(20));

        Report.Error($"{name} did not answer within 20 s.");
        return false;
    }

    [GeneratedRegex(@"\d+\.\d+\.\d+")]
    private static partial Regex VersionPattern();
}
