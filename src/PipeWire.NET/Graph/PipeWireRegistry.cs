using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Graph;

/// <summary>The live graph of the daemon: watches it, creates and destroys objects in it, and binds them.</summary>
/// <remarks>
/// <para>
/// The graph fills as the daemon announces its objects. Await <see cref="ReadyAsync"/> for those that existed already,
/// read <see cref="Current"/>, and follow changes with <see cref="WatchAsync"/> or the events, which are raised on the
/// PipeWire loop thread.
/// </para>
/// <para>
/// Dispose it. A registry that is dropped is collected and stops to report, without an error.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1003",
    Justification = "The event hands over one value, and EventHandler<T> takes any type: a class around it would only be unwrapped again."
)]
public sealed partial class PipeWireRegistry : IDisposable, IAsyncDisposable
{
    // SAFETY: the listener keeps the registry, and calls are made under the loop's lock.
    private readonly PipeWireContext _context;
    private readonly ILogger _logger;
    private readonly GraphStore _graph = new();
    private readonly CreatedObjects _created;
    private readonly GraphUpdates _updates;
    private readonly RegistryListener _listener;
    private readonly GraphWatchers _watchers;
    private volatile bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="PipeWireRegistry"/> class. Starts to listen to the graph.</summary>
    /// <param name="context">A <see cref="PipeWireContext"/> with <see cref="PipeWireContext.StartAsync(CancellationToken)"/> already called.</param>
    public PipeWireRegistry(PipeWireContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _logger = context.LoggerFactory.CreateLogger("PipeWire.NET.Registry");
        _watchers = new GraphWatchers(_graph);
        _created = new CreatedObjects(context, _graph);
        _updates = new GraphUpdates(this, _graph, _created, _logger);
        try
        {
            _listener = new RegistryListener(context, _updates);
        }
        catch
        {
            _created.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Raised after every graph change, carrying the snapshot that reflects it.
    /// </summary>
    /// <remarks>
    /// Raised after <see cref="Current"/> is updated, so a handler reading it always sees a graph at
    /// least as new as the change it was told about. Runs on the PipeWire loop thread; keep handlers
    /// short.
    /// </remarks>
    public event EventHandler<PipeWireGraphSnapshot>? GraphChanged;

    /// <summary>Raised when a new node appears in the graph.</summary>
    public event EventHandler<PipeWireNode>? NodeAdded;

    /// <summary>Raised when a node is removed (carries the global id of the removed node).</summary>
    public event EventHandler<uint>? NodeRemoved;

    /// <summary>Raised when a new port appears in the graph</summary>
    public event EventHandler<PipeWirePort>? PortAdded;

    /// <summary>Raised when a port is removed (carries the global id of the removed port).</summary>
    public event EventHandler<uint>? PortRemoved;

    /// <summary>Raised when a new link appears in the graph</summary>
    public event EventHandler<PipeWireLink>? LinkAdded;

    /// <summary>Raised when a link is removed (carries the global id of the removed link).</summary>
    public event EventHandler<uint>? LinkRemoved;

    /// <summary>
    /// Gets the graph as of the most recent change. Immutable and safe to hold; reading costs nothing.
    /// </summary>
    public PipeWireGraphSnapshot Current => _graph.Current;

    /// <summary>Gets the nodes of the <see cref="Current"/> graph.</summary>
    public ImmutableArray<PipeWireNode> Nodes => Current.Nodes;

    /// <summary>Gets the ids of the lingering objects this registry created that still exist, lowest first.</summary>
    /// <remarks>
    /// A lingering object survives the registry and the context. Destroy the ones that are no longer wanted with
    /// <see cref="DestroyAsync(uint, CancellationToken)"/>.
    /// </remarks>
    public ImmutableArray<uint> LingeringIds => [.. _created.LingeringIds];

    /// <summary>Gets a value indicating whether the registry is gone or going.</summary>
    internal bool IsDisposed => _disposed;

    /// <summary>Gets how many created objects this registry holds a proxy for.</summary>
    internal int OwnedProxyCount => _created.Count;

    /// <summary>
    /// Yields the graph as it changes, starting with the current snapshot.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A state stream, not an event log: the newest snapshot always wins, so a slow consumer skips
    /// intermediate ones rather than falling behind. Use the granular events when every transition
    /// matters, and <see cref="PipeWireGraphSnapshot.Version"/> to detect that a skip happened.
    /// </para>
    /// <para>
    /// The first snapshot yielded is the current one at enumeration time, not the one that was
    /// current when the enumerator was created. Changes between those two points are folded into it
    /// rather than reported, so a consumer cannot assume it has observed every transition since it
    /// subscribed. Disposing the registry ends the stream.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">Ends the enumeration with an <see cref="OperationCanceledException"/>.</param>
    public IAsyncEnumerable<PipeWireGraphSnapshot> WatchAsync(
        CancellationToken cancellationToken = default
    ) => _watchers.WatchAsync(cancellationToken);

    /// <summary>
    /// Completes once the graph satisfies a condition: at once when it already does, otherwise on the
    /// first change after which it does.
    /// </summary>
    /// <param name="condition">Evaluated against each snapshot, on the caller's continuation.</param>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <returns>The first snapshot the condition held for.</returns>
    /// <exception cref="ObjectDisposedException">The registry was disposed before the condition held.</exception>
    /// <remarks>
    /// Change-driven through <see cref="WatchAsync"/>, so a condition that holds only between two
    /// snapshots can be missed; wait for states, not transitions. Bound the wait with
    /// <paramref name="cancellationToken"/>: a condition that never holds waits for ever.
    /// </remarks>
    public async Task<PipeWireGraphSnapshot> WaitUntilAsync(
        Func<PipeWireGraphSnapshot, bool> condition,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(condition);
        return await WaitForAsync(graph => condition(graph) ? graph : null, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until something can be found in the graph and returns it: a node by name, the ports of
    /// a node once they are announced.
    /// </summary>
    /// <typeparam name="T">What is looked for.</typeparam>
    /// <param name="find">Returns what it looks for in a snapshot, or null while it is not there.</param>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <returns>The first non-null result.</returns>
    /// <exception cref="ObjectDisposedException">The registry was disposed before it was found.</exception>
    /// <example>
    /// <code>
    /// PipeWireNode mic = await registry.WaitForAsync(
    ///     g => g.Nodes.FirstOrDefault(n => n.Name == "alsa_input.usb-mic"),
    ///     ct);
    /// </code>
    /// </example>
    public async Task<T> WaitForAsync<T>(
        Func<PipeWireGraphSnapshot, T?> find,
        CancellationToken cancellationToken = default
    )
        where T : class
    {
        ArgumentNullException.ThrowIfNull(find);
        ObjectDisposedException.ThrowIf(_disposed, this);
        await foreach (
            PipeWireGraphSnapshot graph in WatchAsync(cancellationToken).ConfigureAwait(false)
        )
        {
            if (find(graph) is { } found)
            {
                return found;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new ObjectDisposedException(typeof(PipeWireRegistry).FullName);
    }

    /// <summary>
    /// Completes once the daemon has reported the objects that existed when the registry was
    /// created. Optional: events fire as the graph populates either way.
    /// </summary>
    /// <remarks>
    /// Uses a <c>pw_core_sync</c> round-trip rather than a timer. Because methods and events are
    /// delivered in order, the matching <c>done</c> proves the initial burst of <c>global</c> events
    /// has already been dispatched.
    /// </remarks>
    public Task ReadyAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return CoreSync.RoundTripAsync(_context, cancellationToken);
    }

    /// <summary>Creates a virtual speaker: a sink other programs play into.</summary>
    /// <param name="description">What a mixer shows for it (<c>node.description</c>).</param>
    /// <param name="options">Its name, channels and lifetime, or null for a stereo sink that ends with this client.</param>
    /// <param name="cancellationToken">Abandons the wait and destroys the half-created node.</param>
    /// <returns>The node, once the graph has it.</returns>
    /// <exception cref="PipeWireException">
    /// The daemon refused. It needs the SPA plugin with <c>support.null-audio-sink</c>.
    /// </exception>
    /// <remarks>
    /// The daemon announces the ports of the node after the node itself. Wait for them before linking:
    /// <code>
    /// PipeWireNode mix = await registry.CreateVirtualSinkAsync("Mix");
    /// await registry.WaitUntilAsync(graph => graph.GetPortsForNode(mix.Id).Length == 4);
    /// </code>
    /// </remarks>
    public Task<PipeWireNode> CreateVirtualSinkAsync(
        string description,
        VirtualNodeOptions? options = null,
        CancellationToken cancellationToken = default
    ) => CreateVirtualNodeAsync(description, PipeWireValues.AudioSink, options, cancellationToken);

    /// <summary>Creates a virtual microphone: a source other programs record from.</summary>
    /// <param name="description">What a mixer shows for it (<c>node.description</c>).</param>
    /// <param name="options">Its name, channels and lifetime, or null for a stereo source that ends with this client.</param>
    /// <param name="cancellationToken">Abandons the wait and destroys the half-created node.</param>
    /// <returns>The node, once the graph has it.</returns>
    /// <remarks>It passes on what is played into its input ports, so link a stream of yours to them.</remarks>
    /// <inheritdoc cref="CreateVirtualSinkAsync" path="/exception"/>
    public Task<PipeWireNode> CreateVirtualSourceAsync(
        string description,
        VirtualNodeOptions? options = null,
        CancellationToken cancellationToken = default
    ) =>
        CreateVirtualNodeAsync(description, PipeWireValues.AudioSource, options, cancellationToken);

    /// <summary>Links an output port to an input port.</summary>
    /// <param name="output">The port data leaves from.</param>
    /// <param name="input">The port data arrives at.</param>
    /// <param name="options">The lifetime and further properties, or null for a link that ends with this client.</param>
    /// <param name="cancellationToken">Abandons the wait and destroys the half-created link.</param>
    /// <returns>The link, once the graph has it.</returns>
    /// <exception cref="ArgumentException">A port faces the wrong way.</exception>
    /// <exception cref="PipeWireException">
    /// The daemon refused. <see cref="PipeWireException.Result"/> tells a missing permission from formats that do not
    /// match.
    /// </exception>
    public Task<PipeWireLink> CreateLinkAsync(
        PipeWirePort output,
        PipeWirePort input,
        LinkOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(input);
        if (output.Direction != SpaDirection.Output)
        {
            throw new ArgumentException($"Port {output.Id} is not an output port.", nameof(output));
        }

        if (input.Direction != SpaDirection.Input)
        {
            throw new ArgumentException($"Port {input.Id} is not an input port.", nameof(input));
        }

        return _created.CreateLinkAsync(
            (options ?? new LinkOptions()).ToProperties(output, input),
            cancellationToken
        );
    }

    /// <summary>
    /// Asks the daemon to destroy any global by id: a node, a link, or anything else the registry
    /// can see. This destroys the object for every client on the machine, not just for this one.
    /// </summary>
    /// <remarks>
    /// The counterpart to <see cref="VirtualNodeOptions.Lingers"/>: an object created to
    /// outlive its creator cannot be removed by disconnecting, so this is the only way to take it
    /// down. Removal is asynchronous in the graph - the object leaves
    /// <see cref="Current"/> when the daemon's <c>global_remove</c> arrives, not when this returns.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="id"/> is the core, which is the connection itself and cannot be destroyed.
    /// </exception>
    /// <exception cref="PipeWireException">
    /// The daemon refused, for want of execute permission on the global or because no global has
    /// that id. <see cref="PipeWireException.IsPermissionDenied"/> separates the two.
    /// </exception>
    public Task DestroyAsync(uint id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        // The daemon accepts a destroy of the core and does nothing, reporting neither an error nor
        // a removal - so without this the call looks like it worked. Every other unknown id is left
        // to the daemon, which does report those: an id that has just been removed by somebody else
        // is a race, not a caller mistake, and the daemon's answer is the honest one.
        if (id == NativeConstants.PW_ID_CORE)
        {
            throw new ArgumentOutOfRangeException(
                nameof(id),
                "the core is the connection itself and cannot be destroyed; dispose the context instead."
            );
        }

        // The proxy an object was created with is what destroys it, and may do so once: going through the registry would
        // leave the proxy to be destroyed again when the removal arrives. A lingering object outlives its proxy, so
        // that one goes through the registry like the objects of others.
        if (_created.TryTake(id, out PipeWireProxyHandle? proxy))
        {
            proxy.Dispose();
            return CoreSync.RoundTripAsync(_context, cancellationToken);
        }

        // A refusal arrives as an error of the core, so the round trip that watches for it has to send the request.
        return CoreSync.RoundTripAsync(
            _context,
            () =>
            {
                unsafe
                {
                    return Native.pw_registry_destroy(_listener.Registry, id);
                }
            },
            cancellationToken
        );
    }

    /// <summary>Asks the daemon to destroy an object, for every client.</summary>
    /// <param name="target">The object.</param>
    /// <param name="cancellationToken">Cancels waiting for the daemon.</param>
    /// <returns>A task that completes once the daemon removed the object.</returns>
    /// <exception cref="PipeWireException">
    /// The daemon refused, or the object is gone. Another object that was given its id is left alone.
    /// </exception>
    public Task DestroyAsync(PipeWireObject target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        PipeWireGraphSnapshot graph = Current;
        if (graph.GetObject(target.Id) is not null && !target.IsStillIn(graph))
        {
            throw Gone("destroy", target);
        }

        return DestroyAsync(target.Id, cancellationToken);
    }

    /// <summary>Binds a node, to read and write its parameters: volume, mute, formats.</summary>
    /// <param name="node">The node, as the graph has it.</param>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <returns>The proxy, which the daemon has described.</returns>
    /// <remarks>
    /// The graph only says that a node exists. A proxy is an object in the daemon and a listener, so dispose it when done,
    /// and hold a snapshot of the graph to merely watch.
    /// </remarks>
    /// <exception cref="PipeWireException">The node is gone from the graph.</exception>
    /// <exception cref="ObjectDisposedException">The registry has been disposed.</exception>
    public Task<PipeWireNodeProxy> BindAsync(
        PipeWireNode node,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(node);
        return BindAsync(
            node,
            new PipeWireNodeProxy(_context, node.Id, _logger)
            {
                PropertiesObserved = _updates.Enrich,
            },
            cancellationToken
        );
    }

    /// <summary>Binds a device, to read and write its profiles, routes and port configuration.</summary>
    /// <param name="device">The device, as the graph has it.</param>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <returns>The proxy, which the daemon has described.</returns>
    /// <exception cref="PipeWireException">The device is gone from the graph.</exception>
    /// <exception cref="ObjectDisposedException">The registry has been disposed.</exception>
    public Task<PipeWireDeviceProxy> BindAsync(
        PipeWireDevice device,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(device);
        return BindAsync(
            device,
            new PipeWireDeviceProxy(_context, device.Id, _logger)
            {
                PropertiesObserved = _updates.Enrich,
            },
            cancellationToken
        );
    }

    /// <summary>Binds a client, to change its permissions and properties.</summary>
    /// <param name="client">The client, as the graph has it.</param>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <returns>The proxy, which the daemon has described.</returns>
    /// <remarks>
    /// Changing another client's permissions needs the manager permission, which the daemon grants to a session manager and
    /// to no ordinary application. Binding succeeds either way, and the write is refused.
    /// </remarks>
    /// <exception cref="PipeWireException">The client is gone from the graph.</exception>
    /// <exception cref="ObjectDisposedException">The registry has been disposed.</exception>
    public Task<PipeWireClientProxy> BindAsync(
        PipeWireClient client,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(client);
        return BindAsync(
            client,
            new PipeWireClientProxy(_context, client.Id, _logger)
            {
                PropertiesObserved = _updates.Enrich,
            },
            cancellationToken
        );
    }

    /// <summary>Binds a port, to read the format negotiated on it and its latency.</summary>
    /// <param name="port">The port, as the graph has it.</param>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <returns>The proxy, which the daemon has described.</returns>
    /// <remarks>
    /// Read-only: a port's format comes out of the negotiation between the nodes at either end.
    /// </remarks>
    /// <exception cref="PipeWireException">The port is gone from the graph.</exception>
    /// <exception cref="ObjectDisposedException">The registry has been disposed.</exception>
    public Task<PipeWirePortProxy> BindAsync(
        PipeWirePort port,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(port);
        return BindAsync(
            port,
            new PipeWirePortProxy(_context, port.Id, _logger)
            {
                PropertiesObserved = _updates.Enrich,
            },
            cancellationToken
        );
    }

    /// <summary>Binds a link, to watch whether anything flows.</summary>
    /// <param name="link">The link, as the graph has it.</param>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <returns>The proxy, which the daemon has described.</returns>
    /// <remarks>
    /// Negotiating, paused, active and failed are told by the link itself.
    /// </remarks>
    /// <exception cref="PipeWireException">The link is gone from the graph.</exception>
    /// <exception cref="ObjectDisposedException">The registry has been disposed.</exception>
    public Task<PipeWireLinkProxy> BindAsync(
        PipeWireLink link,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(link);
        return BindAsync(
            link,
            new PipeWireLinkProxy(_context, link.Id, _logger)
            {
                PropertiesObserved = _updates.Enrich,
            },
            cancellationToken
        );
    }

    /// <summary>Binds the daemon's security context, to open a connection point for sandboxed clients.</summary>
    /// <param name="securityContext">The security context, as the graph has it.</param>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <returns>The proxy, which the daemon has described.</returns>
    /// <remarks>
    /// For a session manager or a sandbox supervisor, which hands the daemon a socket and the properties of the clients that
    /// connect through it. The daemon refuses it to an ordinary application.
    /// </remarks>
    /// <exception cref="PipeWireException">The security context is gone from the graph.</exception>
    /// <exception cref="ObjectDisposedException">The registry has been disposed.</exception>
    public Task<PipeWireSecurityContextProxy> BindAsync(
        PipeWireSecurityContext securityContext,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(securityContext);
        return BindAsync(
            securityContext,
            new PipeWireSecurityContextProxy(_context, securityContext.Id, _logger),
            cancellationToken
        );
    }

    /// <summary>Binds the profiler, to read the timings of every graph cycle, as <c>pw-top</c> shows them.</summary>
    /// <param name="profiler">The profiler, as the graph has it.</param>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <returns>The proxy, which the daemon has described.</returns>
    /// <remarks>
    /// The daemon has at most one, and only when it was built with it. It measures while somebody has it bound, so dispose the
    /// proxy when done.
    /// </remarks>
    /// <exception cref="PipeWireException">The profiler is gone from the graph.</exception>
    /// <exception cref="ObjectDisposedException">The registry has been disposed.</exception>
    public Task<PipeWireProfilerProxy> BindAsync(
        PipeWireProfiler profiler,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(profiler);
        return BindAsync(
            profiler,
            new PipeWireProfilerProxy(_context, profiler.Id, _logger),
            cancellationToken
        );
    }

    /// <summary>Binds a metadata store, to read and write its entries.</summary>
    /// <param name="store">The store, as the graph has it.</param>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <returns>The proxy, which the daemon has described.</returns>
    /// <remarks>
    /// A store another program serves sends its entries through the daemon, so they can still arrive after this returns:
    /// follow <see cref="PipeWireMetadataProxy.EntryChanged"/>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// This connection serves the store. The daemon stops to read from a client that binds a store until the store's
    /// server answers it, and this connection could not: it would hang for good. Use the
    /// <see cref="PipeWireMetadataProvider"/>, or bind the store from another context.
    /// </exception>
    /// <exception cref="PipeWireException">The store is gone from the graph.</exception>
    /// <exception cref="ObjectDisposedException">The registry has been disposed.</exception>
    public Task<PipeWireMetadataProxy> BindAsync(
        PipeWireMetadata store,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(store);
        if (_context.ServedStores.Keys.Any(served => served.ServedGlobalId == store.Id))
        {
            throw new InvalidOperationException(
                $"This connection serves the metadata store {store.Id} ('{store.Name}'), so binding it would hang the "
                    + "connection. Use its PipeWireMetadataProvider, or bind it from another context."
            );
        }

        return BindAsync(
            store,
            new PipeWireMetadataProxy(_context, store.Id, _logger),
            cancellationToken
        );
    }

    /// <summary>Binds a metadata store by its name, such as <c>"default"</c> or <c>settings</c>.</summary>
    /// <param name="name">The name, which stays the same over sessions while the id does not.</param>
    /// <returns>The store, or <see langword="null"/> without one: <c>"default"</c> exists only with a session manager.</returns>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <inheritdoc cref="BindAsync(PipeWireMetadata, CancellationToken)" path="/exception"/>
    public async Task<PipeWireMetadataProxy?> BindMetadataAsync(
        string name,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Current.GetMetadata(name) is { } store
            ? await BindAsync(store, cancellationToken).ConfigureAwait(false)
            : null;
    }

    /// <summary>Reads what a module tells only a client that binds it, and adds it to the graph.</summary>
    /// <param name="module">The module, as the graph has it.</param>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <returns>
    /// The module with its <see cref="PipeWireModule.Description"/>, <see cref="PipeWireModule.Author"/>,
    /// <see cref="PipeWireModule.Version"/>, <see cref="PipeWireModule.FileName"/> and
    /// <see cref="PipeWireModule.Arguments"/>.
    /// </returns>
    /// <remarks>The graph leaves them out, because each module costs a proxy and a round trip.</remarks>
    /// <exception cref="PipeWireException">The module is gone from the graph.</exception>
    /// <exception cref="ObjectDisposedException">The registry has been disposed.</exception>
    public async Task<PipeWireModule> ReadDetailsAsync(
        PipeWireModule module,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(module);
        PipeWireModuleProxy reader = await BindAsync(
                module,
                new PipeWireModuleProxy(_context, module.Id, _logger)
                {
                    PropertiesObserved = _updates.Enrich,
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        await using (reader.ConfigureAwait(false))
        {
            _graph.Update(module.Id, held =>
                held is PipeWireModule known
                    ? known with
                    {
                        FileName = reader.FileName,
                        Arguments = reader.Arguments,
                    }
                    : held
            );
        }

        return Current.GetModule(module.Id) ?? module;
    }

    /// <summary>Stops watching and destroys the objects this registry created, except lingering ones.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // First, so that nobody still waits on the graph while its objects are taken down.
        _watchers.End();
        _created.Dispose();
        _listener.Dispose();
    }

    /// <inheritdoc cref="Dispose"/>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>Raises the event for an object that joined the graph, where its kind has one.</summary>
    /// <param name="added">The object.</param>
    internal void RaiseAdded(PipeWireObject added)
    {
        switch (added)
        {
            case PipeWireNode node:
                Raise(NodeAdded, node, nameof(NodeAdded));
                break;
            case PipeWirePort port:
                Raise(PortAdded, port, nameof(PortAdded));
                break;
            case PipeWireLink link:
                Raise(LinkAdded, link, nameof(LinkAdded));
                break;
        }
    }

    /// <summary>Raises the event for an object that left the graph, where its kind has one.</summary>
    /// <param name="removed">The object.</param>
    internal void RaiseRemoved(PipeWireObject removed)
    {
        switch (removed)
        {
            case PipeWireNode:
                Raise(NodeRemoved, removed.Id, nameof(NodeRemoved));
                break;
            case PipeWirePort:
                Raise(PortRemoved, removed.Id, nameof(PortRemoved));
                break;
            case PipeWireLink:
                Raise(LinkRemoved, removed.Id, nameof(LinkRemoved));
                break;
        }
    }

    /// <summary>Tells everybody who watches that the graph changed.</summary>
    internal void RaiseGraphChanged()
    {
        _watchers.Publish();

        // Without a handler no snapshot is built.
        if (GraphChanged is { } handlers)
        {
            Raise(handlers, Current, nameof(GraphChanged));
        }
    }

    private static PipeWireException Gone(string operation, PipeWireObject target) =>
        new(operation, -NativeLibc.ENOENT, target.Id, "the object is gone from the graph");

    private Task<PipeWireNode> CreateVirtualNodeAsync(
        string description,
        string mediaClass,
        VirtualNodeOptions? options,
        CancellationToken cancellationToken
    ) =>
        _created.CreateNodeAsync(
            (options ?? new VirtualNodeOptions()).ToProperties(description, mediaClass),
            cancellationToken
        );

    private async Task<TProxy> BindAsync<TProxy>(
        PipeWireObject target,
        TProxy proxy,
        CancellationToken cancellationToken
    )
        where TProxy : PipeWireProxy
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!target.IsStillIn(Current))
        {
            throw Gone("bind", target);
        }

        unsafe
        {
            proxy.Bind(_listener.Registry, target.InterfaceVersion);
        }

        try
        {
            await proxy.ReadyAsync(cancellationToken).ConfigureAwait(false);
            return proxy;
        }
        catch
        {
            await proxy.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void Raise<T>(EventHandler<T>? handlers, T value, string eventName) =>
        SafeCallback.Raise(handlers, this, value, exception =>
            LogHandlerThrew(eventName, exception)
        );

    [LoggerMessage(EventId = 1107, Level = LogLevel.Error, Message = "a {Event} handler threw")]
    private partial void LogHandlerThrew(string @event, Exception exception);
}
