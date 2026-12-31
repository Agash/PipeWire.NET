// The start and outcome of every test of a run, as the suite writes them to PWNET_TEST_TRACE:
// "<time> <elapsed>ms <outcome> <name>".
sealed class TestTrace
{
    private readonly List<(TimeSpan Time, string Test)> _starts = [];
    private readonly HashSet<string> _running = new(StringComparer.Ordinal);

    public TestTrace(string path)
    {
        TimeOfDay clock = new();
        foreach (string line in File.Exists(path) ? File.ReadLines(path) : [])
        {
            if (
                line.Split(' ', 4, StringSplitOptions.RemoveEmptyEntries)
                is not [var time, _, var outcome, var test]
            )
            {
                continue;
            }

            if (outcome == "START")
            {
                _starts.Add((clock.Read(time), test));
                _running.Add(test);
            }
            else
            {
                _running.Remove(test);
            }
        }
    }

    // The tests without an outcome: what hung, or took the test host down.
    public string Running => _running.Count == 0 ? "none" : string.Join(", ", _running);

    // The last test that started before a time.
    public string TestAt(TimeSpan time) =>
        _starts.FindLast(start => start.Time <= time).Test ?? "(before any test)";
}
