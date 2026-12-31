#!/usr/bin/env dotnet
// Runs one command in a PipeWire session of its own and shows what the session was doing when the command fails.
//
//   dotnet run eng/Session.cs -- [options] -- <command> [arguments]
//
//   --without-hardware   leave the sound cards to the machine's desktop session
//   --null-audio         give the session null devices to play to and record from
//   --logs <folder>      where the daemons' logs go (default artifacts/session)
//   --limit <seconds>    show the stacks of a command that takes longer, and end it with 124
//
// The exit code is the command's own.

#:property PublishAot=false
#:property GenerateDocumentationFile=false
#:include session/Commands.cs
#:include session/LinuxOnly.cs
#:include session/PrivateSession.cs
#:include session/Report.cs
#:include session/SessionOptions.cs

using System.Diagnostics;
using System.Globalization;

int separator = Array.IndexOf(args, "--");
if (separator < 0 || separator == args.Length - 1)
{
    Console.Error.WriteLine("Name the command after --.");
    return 2;
}

SessionOptions options = new() { LogFolder = Path.Combine("artifacts", "session") };
TimeSpan limit = Timeout.InfiniteTimeSpan;
Queue<string> given = new(args[..separator]);
while (given.TryDequeue(out string? option))
{
    switch (option)
    {
        case "--without-hardware":
            options = options with { WithoutHardware = true };
            break;
        case "--null-audio":
            options = options with { NullAudio = true };
            break;
        case "--logs" when given.TryDequeue(out string? folder):
            options = options with { LogFolder = folder };
            break;
        case "--limit" when given.TryDequeue(out string? seconds):
            limit = TimeSpan.FromSeconds(int.Parse(seconds, CultureInfo.InvariantCulture));
            break;
        default:
            Console.Error.WriteLine($"'{option}' is not an option, or its value is missing.");
            return 2;
    }
}

await using PrivateSession? session = await PrivateSession.StartAsync(options);
if (session is null)
{
    return 1;
}

int exit = await RunAsync(args[(separator + 1)..]);
if (!await session.AnswersAsync())
{
    // Every test after the point it went fails with the same connect error.
    Report.Error(
        "The session did not survive the command: failures after that point are one failure."
    );
    exit = exit == 0 ? 1 : exit;
}

if (exit != 0)
{
    session.ShowLogs();
    await session.ShowStateAsync();
}

return exit;

async Task<int> RunAsync(string[] command)
{
    using Process process = Process.Start(Commands.Describe(command, session.Environment))!;
    using CancellationTokenSource over = new(limit);
    try
    {
        await process.WaitForExitAsync(over.Token);
        return process.ExitCode;
    }
    catch (OperationCanceledException)
    {
        // Only root may read the stacks of a process that is not the reader's own child.
        CommandOutput stacks = await Commands.CaptureAsync([
            "sudo",
            "-n",
            "eu-stack",
            "-p",
            process.Id.ToString(CultureInfo.InvariantCulture),
        ]);
        Report.Group("stacks of the command", [stacks.Text, stacks.Errors]);
        Report.Error($"{command[0]} was still running after {limit.TotalSeconds} s.");
        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync();
        return 124;
    }
}
