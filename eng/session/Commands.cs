using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

// Runs other programs.
static class Commands
{
    public static ProcessStartInfo Describe(
        IReadOnlyList<string> command,
        IReadOnlyDictionary<string, string>? environment = null
    )
    {
        ProcessStartInfo start = new(command[0], command.Skip(1));
        foreach ((string name, string value) in environment ?? new Dictionary<string, string>())
        {
            start.Environment[name] = value;
        }

        return start;
    }

    // Runs a program with this console and returns its exit code.
    public static async Task<int> RunAsync(params string[] command)
    {
        using Process process = Process.Start(Describe(command))!;
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    // Everything a program wrote and how it ended; a program that is not installed or takes longer than its limit ends
    // with a message of its own.
    public static async Task<CommandOutput> CaptureAsync(
        IReadOnlyList<string> command,
        IReadOnlyDictionary<string, string>? environment = null,
        TimeSpan? limit = null
    )
    {
        ProcessStartInfo start = Describe(command, environment);
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        TimeSpan allowed = limit ?? TimeSpan.FromSeconds(30);
        using CancellationTokenSource timeout = new(allowed);
        try
        {
            ProcessTextOutput result = await Process.RunAndCaptureTextAsync(start, timeout.Token);
            return new(
                result.ExitStatus.ExitCode,
                result.StandardOutput,
                result.StandardError.Trim()
            );
        }
        catch (OperationCanceledException)
        {
            return new(124, "", $"{command[0]} did not finish within {allowed.TotalSeconds} s");
        }
        catch (Win32Exception missing)
        {
            return new(127, "", $"{command[0]}: {missing.Message}");
        }
    }

    // The stacks of a process and of everything it started.
    public static async Task ShowStacksAsync(int process)
    {
        string id = process.ToString(CultureInfo.InvariantCulture);
        string name = (await CaptureAsync(["ps", "-o", "args=", "-p", id])).Text.Trim();

        // Only root may read a process that is not the reader's own child.
        CommandOutput stacks = await CaptureAsync(["sudo", "-n", "eu-stack", "-p", id]);
        Report.Group($"stacks of {id}: {name}", [stacks.Text, stacks.Errors]);
        CommandOutput children = await CaptureAsync(["pgrep", "-P", id]);
        foreach (string child in children.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            await ShowStacksAsync(int.Parse(child, CultureInfo.InvariantCulture));
        }
    }
}

sealed record CommandOutput(int ExitCode, string Text, string Errors)
{
    public bool Succeeded => ExitCode == 0;
}
