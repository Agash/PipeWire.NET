using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>The objects a registry created: waits for them to appear in the graph, and holds their proxies.</summary>
/// <remarks>
/// An object lives in the daemon as long as its proxy, unless it lingers. <c>pw_proxy_destroy</c> may be called once,
/// so a proxy leaves this list together with whoever is to dispose it.
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed class CreatedObjects : IDisposable
{
    private readonly PipeWireContext _context;
    private readonly GraphStore _graph;
    private readonly CancellationTokenRegistration _shutdown;
    private readonly Lock _gate = new();
    private readonly Dictionary<uint, CreatedObject> _byId = [];

    // Why no object will appear any more. Null while the connection is up.
    private Exception? _ended;
    private bool _disposed;

    internal CreatedObjects(PipeWireContext context, GraphStore graph)
    {
        _context = context;
        _graph = graph;
        context.ConnectionLost += OnConnectionLost;
        _shutdown = context.Shutdown.UnsafeRegister(
            static self =>
                ((CreatedObjects)self!).End(
                    new ObjectDisposedException(
                        nameof(PipeWireContext),
                        "the context was disposed while an object was being created."
                    )
                ),
            this
        );
    }

    /// <summary>How many proxies are held.</summary>
    internal int Count
    {
        get
        {
            lock (_gate)
                return _byId.Values.Count(static created => created.Proxy is not null);
        }
    }

    /// <summary>The ids of the objects that outlive their proxies, lowest first.</summary>
    internal uint[] LingeringIds
    {
        get
        {
            lock (_gate)
            {
                return
                [
                    .. _byId
                        .Values.Where(static created =>
                            created.Lingers && created.Proxy is not null
                        )
                        .Select(static created => created.Id)
                        .Order(),
                ];
            }
        }
    }

    /// <summary>Creates a node and waits until the graph has it.</summary>
    internal Task<PipeWireNode> CreateNodeAsync(
        ImmutableDictionary<string, string> properties,
        CancellationToken cancellationToken
    ) =>
        CreateAsync<PipeWireNode>(
            onBound =>
                ObjectCreation.CreateAsync(
                    _context,
                    PipeWireValues.Adapter,
                    NativeConstants.PW_TYPE_INTERFACE_Node,
                    NativeConstants.PW_VERSION_NODE,
                    properties,
                    onBound,
                    cancellationToken
                ),
            Lingering(properties),
            cancellationToken
        );

    /// <summary>Creates a link and waits until the graph has it.</summary>
    internal Task<PipeWireLink> CreateLinkAsync(
        ImmutableDictionary<string, string> properties,
        CancellationToken cancellationToken
    ) =>
        CreateAsync<PipeWireLink>(
            onBound =>
                ObjectCreation.CreateAsync(
                    _context,
                    PipeWireValues.LinkFactory,
                    NativeConstants.PW_TYPE_INTERFACE_Link,
                    NativeConstants.PW_VERSION_LINK,
                    properties,
                    onBound,
                    cancellationToken
                ),
            Lingering(properties),
            cancellationToken
        );

    /// <summary>Creates an object and waits until the graph has it.</summary>
    /// <typeparam name="T">What is created.</typeparam>
    /// <param name="create">
    /// Asks the daemon for the object. It passes the id on as soon as the daemon assigned it, on the loop thread, so
    /// that nothing the daemon says about the object afterwards is missed.
    /// </param>
    /// <param name="lingers">Whether the object outlives its proxy.</param>
    /// <param name="cancellationToken">Abandons the wait and destroys the object.</param>
    internal async Task<T> CreateAsync<T>(
        Func<Action<uint>, Task<(uint Id, PipeWireProxyHandle Proxy)>> create,
        bool lingers,
        CancellationToken cancellationToken
    )
        where T : PipeWireObject
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), typeof(PipeWireRegistry));
        CreatedObject? created = null;
        PipeWireProxyHandle? proxy = null;
        try
        {
            (uint id, proxy) = await create(assigned => created = Expect(assigned, lingers))
                .ConfigureAwait(false);
            PipeWireObject published = await created!
                .Published.Task.WaitAsync(cancellationToken)
                .ConfigureAwait(false);

            // The object can be destroyed and its id given to another one before the graph hears of either.
            if (published is not T result)
            {
                throw new PipeWireException(
                    "create",
                    -NativeLibc.ENOENT,
                    id,
                    $"global {id} is a {published.GetType().Name} and no {typeof(T).Name}: the id was given away again"
                );
            }

            if (!TryHold(created, proxy))
                proxy.Dispose();
            return result;
        }
        catch
        {
            if (created is not null)
                Forget(created);
            proxy?.Dispose();
            throw;
        }
    }

    /// <summary>Hands a new object of the graph to the creation that waits for it.</summary>
    internal void Publish(PipeWireObject published)
    {
        if (Find(published.Id) is { } created)
            created.Published.TrySetResult(published);
    }

    /// <summary>Fails the creation of an object the graph could not take.</summary>
    internal void Refuse(uint id, string reason)
    {
        if (Find(id) is { } created)
        {
            created.Published.TrySetException(
                new PipeWireInteropException("bind", -NativeLibc.EINVAL, id, reason)
            );
        }
    }

    /// <summary>Lets go of an object the daemon removed.</summary>
    internal void Remove(uint id)
    {
        CreatedObject? removed;
        lock (_gate)
            _byId.Remove(id, out removed);

        removed?.Abandon(
            new PipeWireInteropException(
                "bind",
                -NativeLibc.EINVAL,
                id,
                "it was destroyed before it reached the registry"
            )
        );
    }

    /// <summary>Takes out the proxy that destroys an object when it is disposed.</summary>
    /// <returns>False when there is none: somebody else created the object, or it lingers.</returns>
    internal bool TryTake(uint id, [NotNullWhen(true)] out PipeWireProxyHandle? proxy)
    {
        lock (_gate)
        {
            if (_byId.TryGetValue(id, out CreatedObject? created) && !created.Lingers)
            {
                proxy = created.Proxy;
                return proxy is not null && _byId.Remove(id);
            }

            proxy = null;
            return false;
        }
    }

    /// <summary>Fails what is being created and destroys what does not linger.</summary>
    public void Dispose()
    {
        _context.ConnectionLost -= OnConnectionLost;
        _shutdown.Unregister();

        var disposed = new ObjectDisposedException(nameof(PipeWireRegistry));
        CreatedObject[] all;
        lock (_gate)
        {
            _disposed = true;
            _ended = disposed;
            all = [.. _byId.Values];
            _byId.Clear();
        }

        foreach (CreatedObject created in all)
            created.Abandon(disposed);
    }

    private static bool Lingering(ImmutableDictionary<string, string> properties) =>
        properties.GetValueOrDefault(PipeWireKeys.ObjectLinger) is "true" or "1";

    private void OnConnectionLost(object? sender, PipeWireConnectionClosedException fault) =>
        End(fault);

    private void End(Exception reason)
    {
        CreatedObject[] all;
        lock (_gate)
        {
            _ended ??= reason;
            all = [.. _byId.Values];
        }

        foreach (CreatedObject created in all)
            created.Published.TrySetException(reason);
    }

    private CreatedObject Expect(uint id, bool lingers)
    {
        var created = new CreatedObject(id, lingers);
        CreatedObject? previous;
        lock (_gate)
        {
            _byId.Remove(id, out previous);
            if (!_disposed)
                _byId.Add(id, created);
            if (_ended is { } ended)
                created.Published.TrySetException(ended);
        }

        previous?.Abandon(
            new PipeWireInteropException(
                "bind",
                -NativeLibc.ENOENT,
                id,
                "it is gone, and its id was given to another object"
            )
        );

        if (_graph.Find(id) is { } published)
            created.Published.TrySetResult(published);
        return created;
    }

    private bool TryHold(CreatedObject created, PipeWireProxyHandle proxy)
    {
        lock (_gate)
        {
            if (_byId.GetValueOrDefault(created.Id) != created)
                return false;

            created.Proxy = proxy;
            return true;
        }
    }

    private void Forget(CreatedObject created)
    {
        lock (_gate)
        {
            if (_byId.GetValueOrDefault(created.Id) == created)
                _byId.Remove(created.Id);
        }

        // Read, so that the failure of a wait nobody got to does not count as unobserved.
        _ = created.Published.Task.Exception;
    }

    private CreatedObject? Find(uint id)
    {
        lock (_gate)
            return _byId.GetValueOrDefault(id);
    }

    private sealed class CreatedObject(uint id, bool lingers)
    {
        internal uint Id { get; } = id;

        internal bool Lingers { get; } = lingers;

        internal TaskCompletionSource<PipeWireObject> Published { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Null until the creation is complete.
        internal PipeWireProxyHandle? Proxy { get; set; }

        internal void Abandon(Exception reason)
        {
            Published.TrySetException(reason);
            Proxy?.Dispose();
        }
    }
}
