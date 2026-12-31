using System.Text.RegularExpressions;

// The errors a daemon logged during a run, each with the test that was running.
static partial class DaemonErrors
{
    // Reads a daemon's own log and the journal's short-precise form alike, and reports what no test explains.
    public static void Report(string leg, IEnumerable<string> log, TestTrace trace)
    {
        TimeOfDay clock = new();
        List<(bool Expected, string Test, string Error)> errors = [];
        foreach (string line in log)
        {
            Match match = OwnLine().Match(line) is { Success: true } own
                ? own
                : JournalLine().Match(line);
            string message = match.Groups["message"].Value;

            // The pods PipeWire prints below a failed negotiation are indented.
            if (
                !match.Success
                || message.StartsWith(' ')
                || message.StartsWith("Object: size", StringComparison.Ordinal)
            )
            {
                continue;
            }

            string test = trace.TestAt(clock.Read(match.Groups["time"].Value));
            string error = $"{match.Groups["topic"].Value}: {message}";
            errors.Add((ExpectedError.All.Any(known => known.Covers(test, error)), test, error));
        }

        Console.WriteLine($"daemon errors ({leg}): {errors.Count}");
        foreach (
            var same in errors.CountBy(static e =>
                e with
                {
                    Error = Number().Replace(e.Error, "N"),
                }
            )
        )
        {
            Console.WriteLine(
                $"  {same.Value, 4} {(same.Key.Expected ? "expected" : "UNEXPECTED")} {same.Key.Test}: {same.Key.Error}"
            );
        }

        int unexpected = errors.Count(static error => !error.Expected);
        if (unexpected > 0)
        {
            global::Report.Error($"{unexpected} unexpected daemon errors during {leg}");
        }
    }

    // [E][12:34:56.123456] topic | [file.c: 123 function()] message
    [GeneratedRegex(@"^\[E\]\[(?<time>[\d:.]+)\] (?<topic>\S*)[^|]*\| \[[^\]]*\] (?<message>.*)$")]
    private static partial Regex OwnLine();

    // Dec 30 12:34:56.123456 host pipewire[123]: topic: message
    [GeneratedRegex(
        @"^\S+ +\d+ (?<time>[\d:.]+) \S+ \S+\[\d+\]: (?<topic>[a-z0-9.\-]+): (?<message>.*)$"
    )]
    private static partial Regex JournalLine();

    [GeneratedRegex(@"\d+")]
    private static partial Regex Number();
}
