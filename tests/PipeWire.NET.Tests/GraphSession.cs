using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;

namespace PipeWire.NET.Tests;

/// <summary>A connection of its own to the daemon, with a registry that has read the graph.</summary>
[SupportedOSPlatform("linux")]
internal sealed class GraphSession : IAsyncDisposable
{
    private GraphSession(PipeWireContext context)
    {
        Context = context;
        Registry = new PipeWireRegistry(context);
    }

    /// <summary>Gets the connection.</summary>
    internal PipeWireContext Context { get; }

    /// <summary>Gets the graph as the connection sees it.</summary>
    internal PipeWireRegistry Registry { get; }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await Registry.DisposeAsync();
        await Context.DisposeAsync();
    }

    /// <summary>Connects and waits for the graph.</summary>
    /// <param name="name">The client's name.</param>
    /// <param name="cancellationToken">Gives up waiting.</param>
    internal static async Task<GraphSession> ConnectAsync(
        string name,
        CancellationToken cancellationToken
    )
    {
        var context = new PipeWireContext(name, ConsoleTestLoggerFactory.Instance);
        try
        {
            await context.StartAsync(cancellationToken);
            GraphSession session = new(context);
            await session.Registry.ReadyAsync(cancellationToken);
            return session;
        }
        catch
        {
            await context.DisposeAsync();
            throw;
        }
    }

    /// <summary>A name no other test and no other run uses.</summary>
    /// <param name="prefix">What it starts with.</param>
    internal static string UniqueName(string prefix) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{prefix}_{Environment.ProcessId}_{Random.Shared.Next():x}"
        );
}
