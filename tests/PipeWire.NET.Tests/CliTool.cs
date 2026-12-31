using System.Diagnostics;
using System.Runtime.Versioning;

namespace PipeWire.NET.Tests;

/// <summary>
/// One external command-line program, resolved and run.
/// </summary>
/// <remarks>
/// Resolution is through PATH with an environment override rather than a hardcoded prefix,
/// because /usr/bin is one distribution's layout and CI images do not all share it.
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed class CliTool
{
    private CliTool(string name, string path)
    {
        Name = name;
        Path = path;
    }

    /// <summary>Gets the program name, as it would be typed.</summary>
    public string Name { get; }

    /// <summary>Gets its resolved absolute path.</summary>
    public string Path { get; }

    /// <summary>Resolves a tool, or returns null when it is not installed.</summary>
    public static CliTool? Find(string name)
    {
        string envKey = "PWNET_TEST_" + name.Replace('-', '_').ToUpperInvariant();
        if (Environment.GetEnvironmentVariable(envKey) is { Length: > 0 } overridden)
        {
            return File.Exists(overridden) ? new CliTool(name, overridden) : null;
        }

        foreach (
            string dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(
                System.IO.Path.PathSeparator,
                StringSplitOptions.RemoveEmptyEntries
            )
        )
        {
            string candidate = System.IO.Path.Combine(dir, name);
            if (File.Exists(candidate))
            {
                return new CliTool(name, candidate);
            }
        }

        return null;
    }

    /// <summary>Resolves a tool, or skips the calling test when it is not installed.</summary>
    public static CliTool Require(string name) => Find(name) ?? SkipBecauseMissing(name);

    /// <summary>Runs the tool to completion and captures both streams.</summary>
    /// <exception cref="TimeoutException">It did not exit within <paramref name="timeout"/>, or the test was over before.</exception>
    public async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(
        string[] args,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string>? environment = null
    )
    {
        var psi = new ProcessStartInfo(Path)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string a in args)
        {
            psi.ArgumentList.Add(a);
        }

        foreach ((string key, string value) in environment ?? new Dictionary<string, string>())
        {
            psi.Environment[key] = value;
        }

        using Process proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"failed to start {Path}");

        // Read to the end whatever happens: what a tool said before it hung is the only account of why.
        Task<string> stdout = proc.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> stderr = proc.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timer = new CancellationTokenSource(
            timeout ?? TimeSpan.FromSeconds(15),
            TimeProvider.System
        );
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timer.Token
        );
        try
        {
            await proc.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException exception)
        {
            // Killed on any cancellation, not only the timeout: a child left running outlives the
            // test and interferes with every one after it.
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            { /* already gone */
            }

            string said = (await stdout) + (await stderr);
            throw new TimeoutException(
                $"{Name} did not exit; the end of its output: {said[Math.Max(0, said.Length - 6000)..]}",
                exception
            );
        }

        return (proc.ExitCode, await stdout, await stderr);
    }

    /// <summary>Starts the tool and leaves it running under the caller's control.</summary>
    public Process Start(params string[] args)
    {
        var psi = new ProcessStartInfo(Path)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string a in args)
        {
            psi.ArgumentList.Add(a);
        }

        return Process.Start(psi) ?? throw new InvalidOperationException($"failed to start {Path}");
    }

    private static CliTool SkipBecauseMissing(string name)
    {
        // Skipping is right on a developer machine that has no wpctl: the rest of the suite still
        // runs. It is wrong on a build image that is supposed to have one, where a whole category
        // would stop testing and the run would stay green. PWNET_REQUIRE_TOOLS=1 is how CI says
        // the tools are part of the image.
        if (Environment.GetEnvironmentVariable("PWNET_REQUIRE_TOOLS") is "1" or "true")
        {
            Assert.Fail(
                $"{name} is not installed, and PWNET_REQUIRE_TOOLS is set. Either install it in the "
                    + "image or drop the variable, but do not let this category stop running unnoticed."
            );
        }

        Assert.Inconclusive($"{name} is not installed.");
        throw new InvalidOperationException("unreachable");
    }
}
