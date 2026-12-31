using System.Diagnostics;
using System.Text.RegularExpressions;

// The built test suite for one framework: runs parts of it, watches them, and keeps account of what ran.
sealed partial class TestSuite(string framework, string output, Evidence evidence)
{
    private static readonly TimeSpan HangAfter = TimeSpan.FromMinutes(4);

    private readonly HashSet<string> _ran = new(StringComparer.Ordinal);

    public string Framework => framework;

    public string LogOf(string leg) => Path.Combine(output, $"{framework}-{leg}.log");

    // Runs the tests a filter selects in a session and reports failures, skips, hangs and crashes. A session that stops
    // answering ends the leg: every later test would only wait out its own limit.
    public async Task<TestTrace> RunAsync(
        string leg,
        string filter,
        IReadOnlyDictionary<string, string> session,
        TimeSpan budget
    )
    {
        string log = LogOf(leg);
        string tracePath = Path.ChangeExtension(log, ".trace");
        await File.WriteAllTextAsync(tracePath, "");
        ProcessStartInfo start = Commands.Describe(
            [
                "dotnet",
                "test",
                "--solution",
                "PipeWire.NET.slnx",
                "--no-build",
                "-f",
                framework,
                "--output",
                "Detailed",
                "--filter",
                filter,
            ],
            session
        );
        start.Environment["PWNET_TEST_TRACE"] = tracePath;
        start.Environment["PIPEWIRE_DEBUG"] = "2";
        start.Environment["PIPEWIRE_LOG"] = Path.ChangeExtension(log, ".client.log");
        foreach ((string name, string value) in evidence.CrashDumps)
        {
            start.Environment[name] = value;
        }

        using var file = File.OpenHandle(
            log,
            FileMode.Create,
            FileAccess.Write,
            FileShare.ReadWrite
        );
        start.StandardOutputHandle = file;
        start.StandardErrorHandle = file;
        using Process run = Process.Start(start)!;
        await WatchAsync(run, leg, tracePath, session, budget);

        // An exit code of a signal: the counts in the log are of a part of the tests.
        if (run.ExitCode >= 128)
        {
            Report.Error(
                $"{framework} {leg}: the test host crashed ({run.ExitCode}); running: {new TestTrace(tracePath).Running}"
            );
        }

        await evidence.ReadCrashesAsync(
            Path.GetFullPath($"tests/PipeWire.NET.Tests/bin/Debug/{framework}/PipeWire.NET.Tests")
        );
        Summarize(leg, run.ExitCode);
        return new(tracePath);
    }

    // Reports the tests no leg selected: a run without failures says nothing about them.
    public async Task ReportNeverRunAsync()
    {
        CommandOutput list = await Commands.CaptureAsync(
            [
                "dotnet",
                "test",
                "--solution",
                "PipeWire.NET.slnx",
                "--no-build",
                "-f",
                framework,
                "--list-tests",
            ],
            limit: TimeSpan.FromMinutes(2)
        );
        string[] known =
        [
            .. list
                .Text.Split('\n')
                .Where(static line => line.StartsWith("  ", StringComparison.Ordinal))
                .Select(static line => line[2..].TrimEnd())
                .Distinct(StringComparer.Ordinal),
        ];
        string[] never = [.. known.Except(_ran, StringComparer.Ordinal)];
        Console.WriteLine($"{framework}: {known.Length} tests, {never.Length} without a result");
        if (known.Length == 0 || never.Length > 0)
        {
            Report.Error($"{framework}: tests that ran in no leg: {string.Join(", ", never)}");
        }
    }

    private async Task WatchAsync(
        Process run,
        string leg,
        string trace,
        IReadOnlyDictionary<string, string> session,
        TimeSpan budget
    )
    {
        var total = Stopwatch.StartNew();
        var still = Stopwatch.StartNew();
        long size = 0;
        int unanswered = 0;
        Task ended = run.WaitForExitAsync();
        using PeriodicTimer look = new(TimeSpan.FromSeconds(15));
        while (await Task.WhenAny(ended, look.WaitForNextTickAsync().AsTask()) != ended)
        {
            long now = new FileInfo(LogOf(leg)).Length + new FileInfo(trace).Length;
            if (now != size)
            {
                size = now;
                still.Restart();
            }

            bool answers = (
                await Commands.CaptureAsync(["wpctl", "status"], session, TimeSpan.FromSeconds(5))
            ).Succeeded;
            unanswered = answers ? 0 : unanswered + 1;
            string? problem =
                unanswered == 4 ? "the session stopped answering"
                : still.Elapsed > HangAfter ? "no test made progress"
                : total.Elapsed > budget ? "the leg took too long"
                : null;
            if (problem is null)
            {
                continue;
            }

            Report.Error($"{framework} {leg}: {problem}; running: {new TestTrace(trace).Running}");
            foreach (Process host in Process.GetProcessesByName("PipeWire.NET.Tests"))
            {
                using (host)
                {
                    await evidence.EndHungAsync(host);
                }
            }

            still.Restart();
            total.Restart();
            unanswered = 0;
        }

        await ended;
    }

    private void Summarize(string leg, int exitCode)
    {
        string[] lines = [.. File.ReadLines(LogOf(leg)).Select(static line => line.TrimEnd())];
        Dictionary<string, int> outcomes = new(StringComparer.Ordinal);
        for (int i = 0; i < lines.Length; i++)
        {
            Match result = Result().Match(lines[i]);
            if (!result.Success)
            {
                continue;
            }

            string outcome = result.Groups["outcome"].Value;
            _ran.Add(result.Groups["test"].Value);
            outcomes[outcome] = outcomes.GetValueOrDefault(outcome) + 1;
            if (outcome != "passed")
            {
                // The reason is on the next line. A skipped test checked nothing here, so it fails the run as well.
                Report.Error(
                    $"{framework} {leg}: {lines[i]}: {lines.ElementAtOrDefault(i + 1)?.Trim()}"
                );
            }
        }

        Console.WriteLine(
            $"{framework} {leg}: {string.Join(", ", outcomes.Select(static o => $"{o.Value} {o.Key}"))}"
        );
        if (outcomes.Count == 0 || (exitCode != 0 && !Report.Failed))
        {
            Report.Error(
                $"{framework} {leg}: dotnet test ended with {exitCode} and {outcomes.Count} kinds of results"
            );
        }
    }

    [GeneratedRegex(
        @"^(?<outcome>passed|failed|skipped) (?<test>.+?)(?: \((?:\d+h )?(?:\d+m )?(?:\d+s )?\d+ms\))?$"
    )]
    private static partial Regex Result();
}
