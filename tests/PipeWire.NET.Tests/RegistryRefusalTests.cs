using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// What the registry does with an id that is not in the graph, and after it has been disposed.
/// </summary>
/// <remarks>
/// <para>
/// Every id a caller has came from a snapshot, and a graph moves: the node read a moment ago can be
/// gone by the time it is bound. So "this id is not in the graph" is an ordinary runtime condition
/// rather than a programming error, and each entry point has to answer it the same documented way
/// instead of reaching into the daemon with an id it cannot resolve.
/// </para>
/// <para>
/// Binding an unknown id without this check is the interesting failure: the daemon would answer a
/// bind for an id it does not know by tearing down the connection, so the local refusal is what
/// keeps a stale id from costing the whole session.
/// </para>
/// </remarks>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[SupportedOSPlatform("linux")]
public sealed class RegistryRefusalTests : PipeWireTestBase
{
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(30);

    /// <summary>An object that is gone from the graph is refused by every method that takes one.</summary>
    /// <remarks>Its id may belong to another object by now, so the call must not reach the daemon.</remarks>
    [TestMethod]
    public async Task AnObjectThatIsGone_IsRefusedEverywhere()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-registry-refusal",
            cts.Token
        );
        PipeWireRegistry reg = session.Registry;

        const uint Gone = 0x7FFF_FFFF;
        PipeWireNode node = Announced.Node(Gone);
        PipeWirePort port = Announced.Port(Gone, 1, SpaDirection.Input);
        PipeWireLink link = Announced.Link(Gone, 1, 2, 3, 4);
        PipeWireDevice device = Announced.Device(Gone);
        PipeWireClient client = Announced.Client(Gone);
        PipeWireMetadata store = Announced.Metadata(Gone);
        PipeWireModule module = Announced.Module(Gone);

        await Assert.ThrowsExactlyAsync<PipeWireException>(() => reg.BindAsync(node, cts.Token));
        await Assert.ThrowsExactlyAsync<PipeWireException>(() => reg.BindAsync(port, cts.Token));
        await Assert.ThrowsExactlyAsync<PipeWireException>(() => reg.BindAsync(link, cts.Token));
        await Assert.ThrowsExactlyAsync<PipeWireException>(() => reg.BindAsync(device, cts.Token));
        await Assert.ThrowsExactlyAsync<PipeWireException>(() => reg.BindAsync(client, cts.Token));
        await Assert.ThrowsExactlyAsync<PipeWireException>(() => reg.BindAsync(store, cts.Token));
        await Assert.ThrowsExactlyAsync<PipeWireException>(() =>
            reg.ReadDetailsAsync(module, cts.Token)
        );

        // By name rather than by id: absent is null, because asking for a store that is simply not
        // running is a question with an answer, not a mistake.
        Assert.IsNull(
            await reg.BindMetadataAsync("pwnet-no-such-store", cts.Token),
            "a metadata store that does not exist was reported as bound"
        );

        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            reg.BindMetadataAsync(string.Empty, cts.Token)
        );
        // ! Refusing null is what is tested.
        await Assert.ThrowsExactlyAsync<ArgumentNullException>(() =>
            reg.BindMetadataAsync(null!, cts.Token)
        );
    }

    /// <summary>A disposed registry refuses every call rather than reading a torn-down graph.</summary>
    /// <remarks>
    /// The snapshot outlives the registry - it is an immutable value a caller may still hold - so
    /// the object being gone has to be reported by the registry itself. Its watch stream has to end
    /// too: a consumer that passed no cancellation token would otherwise wait on it for ever.
    /// </remarks>
    [TestMethod]
    public async Task ADisposedRegistry_RefusesEveryCallAndEndsItsWatch()
    {
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        await using var ctx = new PipeWireContext(
            "pwnet-registry-disposed",
            ConsoleTestLoggerFactory.Instance
        );
        await ctx.StartAsync(cts.Token);

        var reg = new PipeWireRegistry(ctx);
        await reg.ReadyAsync(cts.Token);

        await reg.DisposeAsync();
        await reg.DisposeAsync();

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() =>
            reg.BindAsync(Announced.Node(1), cts.Token)
        );
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() =>
            reg.BindMetadataAsync("settings", cts.Token)
        );

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () =>
            await reg.ReadyAsync(cts.Token)
        );

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () =>
            await reg.CreateVirtualSinkAsync("pwnet gone", cancellationToken: cts.Token)
        );

        int seen = 0;
        await foreach (PipeWireGraphSnapshot _ in reg.WatchAsync(cts.Token))
        {
            seen++;
            if (seen > 2)
            {
                break;
            }
        }

        Assert.AreEqual(
            0,
            seen,
            "a disposed registry kept yielding snapshots instead of ending its stream"
        );
    }
}
