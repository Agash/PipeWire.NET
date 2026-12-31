#!/usr/bin/env dotnet
// The whole suite on a Linux machine with a desktop session, and what the run left behind.
//
//   dotnet run eng/Verify.cs                         every test, in every session it belongs in
//   dotnet run eng/Verify.cs -- --filter <filter>    the tests a filter selects, in a private session
//
//   --framework <name>   net10.0 or net11.0 (default both)
//   --output <folder>    logs and dumps (default artifacts/verify, emptied first)
//   --stock-desktop      leave the desktop session on the PipeWire it runs
//
// For each framework:
//
//   private       a session of its own without the sound cards, compared before and after: a node, link, client or
//                 descriptor more is a leak
//   pen           the PenTest category, whose churn would fail what shares its session
//   permissions   the KillsTheDaemon category, which a stock daemon does not survive
//   desktop       the same suite among the user's real devices and programs
//
// A failure, a skip, a test no leg ran, a leak and a daemon error no test explains each fail the run.
//
// The patched PipeWire comes from eng/PatchPipeWire.cs. Released versions up to 1.6.12 destroy objects while walking them
// when a client's permissions change (libpipewire-permissions.patch), and lose a metadata change made while another
// client binds the store (module-metadata.patch).
//
// Where logind ends a user's processes with their ssh session, start it with systemd-run --user.

#:property PublishAot=false
#:property GenerateDocumentationFile=false
#:include session/Commands.cs
#:include session/LinuxOnly.cs
#:include session/PrivateSession.cs
#:include session/Report.cs
#:include session/SessionOptions.cs
#:include verify/DaemonErrors.cs
#:include verify/DesktopSession.cs
#:include verify/Evidence.cs
#:include verify/ExpectedError.cs
#:include verify/PatchedPipeWire.cs
#:include verify/SessionSnapshot.cs
#:include verify/TestSuite.cs
#:include verify/TestTrace.cs
#:include verify/TimeOfDay.cs

using System.Text.RegularExpressions;

// The tests that change a real sound card.
string[] cardTests =
[
    "ReapplyingTheActiveRoute_IsAcceptedAndChangesNothing",
    "SwitchingACardProfileAndPuttingItBack_ReplacesItsNodesBothTimes",
    "ADevicesRoutes_CarryTheirOwnVolumeAndSurviveBeingReadBack",
    "ADevicesProfiles_AreEnumerableAndTheCurrentOneIsAmongThem",
    "SettingARouteVolumeAndRestoringIt_ChangesTheHardwareMixer",
    "ADevice_ReportsTheProfilesAndRoutesItsCardOffers",
    "ADeviceDescribesItsOwnParameters_Too",
    "ADeviceItsNodesAndTheDefaultSink_AgreeWithEachOther",
];

// The regression test of the metadata change a stock daemon loses.
const string patchedMetadataTest = "AChangeWhileAnotherClientBinds_ReachesTheConsumersAlreadyBound";

string? filter = null;
string output = Path.Combine("artifacts", "verify");
string[] frameworks = ["net10.0", "net11.0"];
bool stockDesktop = false;
Queue<string> given = new(args);
while (given.TryDequeue(out string? option))
{
    switch (option)
    {
        case "--filter" when given.TryDequeue(out string? text):
            filter = text;
            break;
        case "--framework" when given.TryDequeue(out string? framework):
            frameworks = [framework];
            break;
        case "--output" when given.TryDequeue(out string? folder):
            output = folder;
            break;
        case "--stock-desktop":
            stockDesktop = true;
            break;
        default:
            Console.Error.WriteLine($"'{option}' is not an option, or its value is missing.");
            return 2;
    }
}

output = Path.GetFullPath(output);
string dumps = Path.Combine(output, "dumps");
if (Directory.Exists(output))
{
    // Only what an earlier run made is emptied.
    if (!Directory.Exists(dumps) && Directory.EnumerateFileSystemEntries(output).Any())
    {
        Console.Error.WriteLine($"{output} holds something else than the output of a run.");
        return 2;
    }

    Directory.Delete(output, recursive: true);
}

Directory.CreateDirectory(dumps);
Evidence evidence = new(dumps);

// The camera tests load a virtual camera and leave it. Loaded now, it is in the first snapshot already.
if (!File.Exists("/dev/video42"))
{
    CommandOutput camera = await Commands.CaptureAsync([
        "sudo",
        "-n",
        "modprobe",
        "v4l2loopback",
        "devices=1",
        "video_nr=42",
        "card_label=pwnet-virtual-cam",
        "exclusive_caps=0",
    ]);
    Console.WriteLine(
        camera.Succeeded ? "virtual camera loaded" : $"no virtual camera: {camera.Errors}"
    );
}

if (await Commands.RunAsync("dotnet", "build", "PipeWire.NET.slnx", "-v", "q", "--nologo") != 0)
{
    return 1;
}

string installed = Regex
    .Match((await Commands.CaptureAsync(["pipewire", "--version"])).Text, @"\d+\.\d+\.\d+")
    .Value;
PatchedPipeWire? patched = PatchedPipeWire.Find(PatchedPipeWire.DefaultRoot, installed);
Console.WriteLine(
    $"PipeWire {installed}, {(patched is null ? "no patched build" : "patched build found")}"
);

string withoutCards = string.Join(
    '&',
    cardTests.Select(static test => $"FullyQualifiedName!~{test}")
);
TestSuite[] suites =
[
    .. frameworks.Select(framework => new TestSuite(framework, output, evidence)),
];
foreach (TestSuite suite in suites)
{
    if (filter is not null)
    {
        await PrivateLegAsync(
            suite,
            "private",
            $"({filter})&TestCategory!=KillsTheDaemon&{withoutCards}",
            false
        );
        continue;
    }

    await PrivateLegAsync(
        suite,
        "private",
        $"TestCategory!=KillsTheDaemon&TestCategory!=PenTest&{withoutCards}",
        false
    );
    await PrivateLegAsync(suite, "pen", "TestCategory=PenTest", false);
    if (patched is null)
    {
        Report.Error(
            $"KillsTheDaemon needs the patched PipeWire {installed}: dotnet run eng/PatchPipeWire.cs"
        );
    }
    else
    {
        await PrivateLegAsync(suite, "permissions", "TestCategory=KillsTheDaemon", true);
    }
}

if (filter is null)
{
    await DesktopLegsAsync();
    foreach (TestSuite suite in suites)
    {
        await suite.ReportNeverRunAsync();
    }
}

Console.WriteLine(Report.Failed ? "The run failed." : "Everything passed.");
return Report.Failed ? 1 : 0;

async Task PrivateLegAsync(TestSuite suite, string leg, string selected, bool patchedLibrary)
{
    Report.Section($"{suite.Framework} {leg}");
    await using PrivateSession? session = await PrivateSession.StartAsync(
        new()
        {
            LogFolder = Path.Combine(output, $"{suite.Framework}-{leg}-session"),
            WithoutHardware = true,
            NullAudio = true,
            ModuleFolder = patched?.Modules,
            LibraryFolder = patchedLibrary ? patched?.Libraries : null,
        }
    );
    if (session is null)
    {
        return;
    }

    // WirePlumber is still making its own objects for a moment.
    await Task.Delay(TimeSpan.FromSeconds(3));
    if (patchedLibrary && !PatchedPipeWire.IsLoaded(session.DaemonId, patched!.Library))
    {
        Report.Error("The daemon runs the installed library.");
        return;
    }

    SessionSnapshot before = await SessionSnapshot.TakeAsync(
        session.Environment,
        session.DaemonId,
        session.ManagerId
    );
    TestTrace trace = await suite.RunAsync(
        leg,
        selected,
        session.Environment,
        TimeSpan.FromMinutes(45)
    );
    if (session.DaemonIsRunning)
    {
        await Task.Delay(TimeSpan.FromSeconds(2));
        SessionSnapshot after = await SessionSnapshot.TakeAsync(
            session.Environment,
            session.DaemonId,
            session.ManagerId
        );
        after.ReportLeaksSince(before, descriptorSlack: 16);
    }
    else
    {
        Report.Error($"The daemon did not survive {suite.Framework} {leg}.");
        await evidence.ReadDaemonAsync(session.DaemonId);
    }

    DaemonErrors.Report($"{suite.Framework} {leg}", File.ReadLines(session.DaemonLog), trace);
}

async Task DesktopLegsAsync()
{
    await using DesktopSession? desktop = DesktopSession.Find();
    if (desktop is null)
    {
        Report.Error("Nobody is signed in, so the tests that need the sound cards did not run.");
        return;
    }

    bool runsPatched = !stockDesktop && patched is not null && await desktop.PatchAsync(patched);
    Console.WriteLine(
        $"the desktop session runs {(runsPatched ? "the patched" : "its installed")} PipeWire"
    );
    string selected = runsPatched
        ? "TestCategory!=PenTest"
        : $"TestCategory!=PenTest&TestCategory!=KillsTheDaemon&FullyQualifiedName!~{patchedMetadataTest}";
    foreach (TestSuite suite in suites)
    {
        await DesktopLegAsync(desktop, suite, "desktop", selected);
        await DesktopLegAsync(desktop, suite, "desktop-pen", "TestCategory=PenTest");
    }
}

async Task DesktopLegAsync(DesktopSession desktop, TestSuite suite, string leg, string selected)
{
    Report.Section($"{suite.Framework} {leg}");
    DateTimeOffset started = TimeProvider.System.GetUtcNow();
    int daemon = desktop.DaemonId;
    SessionSnapshot before = await SessionSnapshot.TakeAsync(
        desktop.Environment,
        daemon,
        desktop.ManagerId
    );
    TestTrace trace = await suite.RunAsync(
        leg,
        selected,
        desktop.Environment,
        TimeSpan.FromMinutes(45)
    );
    if (desktop.DaemonId != daemon)
    {
        Report.Error($"The desktop's daemon did not survive {suite.Framework} {leg}.");
        await evidence.ReadDaemonAsync(daemon);
    }
    else if (!await desktop.AnswersAsync())
    {
        Report.Error($"The desktop session stopped answering during {suite.Framework} {leg}.");
        await desktop.RestartAsync();
    }
    else
    {
        // Resuming a sound card opens descriptors the session manager keeps.
        await Task.Delay(TimeSpan.FromSeconds(2));
        SessionSnapshot after = await SessionSnapshot.TakeAsync(
            desktop.Environment,
            daemon,
            desktop.ManagerId
        );
        after.ReportLeaksSince(before, descriptorSlack: 64);
    }

    DaemonErrors.Report($"{suite.Framework} {leg}", await desktop.ErrorsSinceAsync(started), trace);
}
