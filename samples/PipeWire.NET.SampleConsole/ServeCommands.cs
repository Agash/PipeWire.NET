#pragma warning disable CA2016 // A message is written to its end, whatever was cancelled.
#pragma warning disable CA1303 // The texts of a sample are English only.
using System.Runtime.Versioning;
using PipeWire.NET.Graph;

namespace PipeWire.NET.SampleConsole;

// A virtual source that stays published until Ctrl+C.
[SupportedOSPlatform("linux")]
internal static class ServeCommands
{
    public static async Task<int> ServeAsync(CancellationToken cancellationToken)
    {
        // Runs until interrupted, so it wants to know if the daemon goes away rather than holding
        // a node nobody can see any more.
        using var lost = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        await using Session session = await Session
            .ConnectAsync("sample-serve", lost, cancellationToken)
            .ConfigureAwait(false);

        PipeWireNode node = await session
            .Registry.CreateVirtualSourceAsync(
                "Sample virtual source",
                new() { Name = "sample_source" },
                cancellationToken
            )
            .ConfigureAwait(false);

        Console.WriteLine($"Serving virtual source [{node.Id}] 'sample_source'. Ctrl+C stops.");

        try
        {
            // The linked token, so a daemon that goes away ends this as cleanly as Ctrl+C does.
            await Task.Delay(
                    TimeSpan.FromMilliseconds(Timeout.Infinite),
                    TimeProvider.System,
                    lost.Token
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C is the normal exit, not an error.
        }

        if (session.Context.ConnectionFault is not null)
        {
            await Console.Error.WriteLineAsync(
                "The node went with the connection; nothing to withdraw."
            );
            return Program.NothingToDo;
        }

        await session.Registry.DestroyAsync(node.Id).ConfigureAwait(false);
        Console.WriteLine("Withdrawn.");
        return 0;
    }
}
