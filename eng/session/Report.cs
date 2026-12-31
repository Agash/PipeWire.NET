// What a run says on the console, in the form GitHub's log also folds and annotates.
static class Report
{
    // Whether an error was reported.
    public static bool Failed { get; private set; }

    public static void Error(string message)
    {
        Failed = true;
        Console.WriteLine($"::error::{message}");
    }

    public static void Warning(string message) => Console.WriteLine($"::warning::{message}");

    public static void Section(string title) => Console.WriteLine($"########## {title} ##########");

    public static void Group(string title, IEnumerable<string> lines)
    {
        Console.WriteLine($"::group::{title}");
        foreach (string line in lines)
        {
            Console.WriteLine(line);
        }

        Console.WriteLine("::endgroup::");
    }

    // The last lines of a log, or a note that there is none.
    public static void Tail(string path, int lines) =>
        Group(
            Path.GetFileName(path),
            File.Exists(path) ? File.ReadLines(path).TakeLast(lines) : ["(not written)"]
        );
}
