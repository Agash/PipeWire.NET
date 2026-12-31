using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>
/// An immutable, internally consistent view of the PipeWire graph at one moment.
/// </summary>
/// <remarks>
/// <para>
/// The registry publishes a new snapshot on every graph change. Holding one is free and reading it
/// needs no lock, so a consumer can walk the whole graph without racing the loop thread or seeing
/// membership shift mid-enumeration.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
public sealed class PipeWireGraphSnapshot
{
    private ImmutableArray<PipeWireNode> _nodes;
    private ImmutableArray<PipeWirePort> _ports;
    private ImmutableArray<PipeWireLink> _links;
    private ImmutableArray<PipeWireDevice> _devices;
    private ImmutableArray<PipeWireClient> _clients;
    private ImmutableArray<PipeWireFactory> _factories;
    private ImmutableArray<PipeWireModule> _modules;
    private ImmutableArray<PipeWireMetadata> _metadata;

    // Built when first asked for: most snapshots are replaced without anyone looking anything up in them.
    private FrozenDictionary<uint, PipeWireObject>? _byId;
    private FrozenDictionary<uint, ImmutableArray<PipeWirePort>>? _portsByNode;
    private FrozenDictionary<uint, ImmutableArray<PipeWireLink>>? _linksByInput;
    private FrozenDictionary<uint, ImmutableArray<PipeWireLink>>? _linksByOutput;

    internal PipeWireGraphSnapshot(long version, IEnumerable<PipeWireObject> objects)
    {
        Version = version;
        Objects = [.. objects];
    }

    /// <summary>An empty graph.</summary>
    public static PipeWireGraphSnapshot Empty { get; } = new(0, []);

    /// <summary>Counts the snapshots of a registry. A gap between two means that others came in between.</summary>
    public long Version { get; }

    /// <summary>Every object in the graph.</summary>
    public ImmutableArray<PipeWireObject> Objects { get; }

    /// <summary>Every node in the graph.</summary>
    public ImmutableArray<PipeWireNode> Nodes => Only(ref _nodes);

    /// <summary>Every port in the graph.</summary>
    public ImmutableArray<PipeWirePort> Ports => Only(ref _ports);

    /// <summary>Every link in the graph.</summary>
    public ImmutableArray<PipeWireLink> Links => Only(ref _links);

    /// <summary>Every hardware device the daemon knows of.</summary>
    public ImmutableArray<PipeWireDevice> Devices => Only(ref _devices);

    /// <summary>Every client connected to the daemon, including this one.</summary>
    public ImmutableArray<PipeWireClient> Clients => Only(ref _clients);

    /// <summary>Every factory the daemon can create objects with.</summary>
    public ImmutableArray<PipeWireFactory> Factories => Only(ref _factories);

    /// <summary>Every module loaded into the daemon.</summary>
    public ImmutableArray<PipeWireModule> Modules => Only(ref _modules);

    /// <summary>Every metadata store, such as <c>"default"</c> and <c>settings</c>.</summary>
    public ImmutableArray<PipeWireMetadata> Metadata => Only(ref _metadata);

    /// <summary>The daemon core, or <see langword="null"/> if it has not been seen yet.</summary>
    public PipeWireCore? Core => Objects.OfType<PipeWireCore>().FirstOrDefault();

    /// <summary>The daemon profiler, or <see langword="null"/> if the daemon has none.</summary>
    public PipeWireProfiler? Profiler => Objects.OfType<PipeWireProfiler>().FirstOrDefault();

    /// <summary>The security context, or <see langword="null"/> if the daemon offers none.</summary>
    public PipeWireSecurityContext? SecurityContext =>
        Objects.OfType<PipeWireSecurityContext>().FirstOrDefault();

    private FrozenDictionary<uint, PipeWireObject> ById =>
        LazyInitializer.EnsureInitialized(ref _byId, () =>
            Objects.ToFrozenDictionary(static o => o.Id)
        );

    private FrozenDictionary<uint, ImmutableArray<PipeWirePort>> PortsByNode =>
        LazyInitializer.EnsureInitialized(ref _portsByNode, () =>
            Group(Ports, static p => p.NodeId)
        );

    private FrozenDictionary<uint, ImmutableArray<PipeWireLink>> LinksByInput =>
        LazyInitializer.EnsureInitialized(ref _linksByInput, () =>
            Group(Links, static l => l.InputPortId)
        );

    private FrozenDictionary<uint, ImmutableArray<PipeWireLink>> LinksByOutput =>
        LazyInitializer.EnsureInitialized(ref _linksByOutput, () =>
            Group(Links, static l => l.OutputPortId)
        );

    /// <summary>The object with this id, or <see langword="null"/> if the graph has none.</summary>
    public PipeWireObject? GetObject(uint id) => ById.GetValueOrDefault(id);

    /// <summary>The node with this id, or <see langword="null"/> if the graph has none.</summary>
    public PipeWireNode? GetNode(uint id) => GetObject(id) as PipeWireNode;

    /// <summary>The port with this id, or <see langword="null"/> if the graph has none.</summary>
    public PipeWirePort? GetPort(uint id) => GetObject(id) as PipeWirePort;

    /// <summary>The link with this id, or <see langword="null"/> if the graph has none.</summary>
    public PipeWireLink? GetLink(uint id) => GetObject(id) as PipeWireLink;

    /// <summary>The device with this id, or <see langword="null"/> if the graph has none.</summary>
    public PipeWireDevice? GetDevice(uint id) => GetObject(id) as PipeWireDevice;

    /// <summary>The client with this id, or <see langword="null"/> if the graph has none.</summary>
    public PipeWireClient? GetClient(uint id) => GetObject(id) as PipeWireClient;

    /// <summary>The factory with this id, or <see langword="null"/> if the graph has none.</summary>
    public PipeWireFactory? GetFactory(uint id) => GetObject(id) as PipeWireFactory;

    /// <summary>The module with this id, or <see langword="null"/> if the graph has none.</summary>
    public PipeWireModule? GetModule(uint id) => GetObject(id) as PipeWireModule;

    /// <summary>The metadata store with this name, or <see langword="null"/> if there is none.</summary>
    /// <param name="name">The store name, such as <c>"default"</c>.</param>
    public PipeWireMetadata? GetMetadata(string name) =>
        Metadata.FirstOrDefault(store => store.Name == name);

    /// <summary>The ports of a node, or empty if it has none.</summary>
    /// <param name="nodeId">The id of the node.</param>
    public ImmutableArray<PipeWirePort> GetPortsForNode(uint nodeId) =>
        PortsByNode.GetValueOrDefault(nodeId, []);

    /// <summary>The ports of a node that face one way.</summary>
    /// <param name="nodeId">The id of the node.</param>
    /// <param name="direction">The direction of the ports.</param>
    public ImmutableArray<PipeWirePort> GetPortsForNode(uint nodeId, SpaDirection direction) =>
        [.. GetPortsForNode(nodeId).Where(port => port.Direction == direction)];

    /// <summary>The links feeding into a port.</summary>
    /// <param name="portId">The id of the port.</param>
    public ImmutableArray<PipeWireLink> GetInputLinksForPort(uint portId) =>
        LinksByInput.GetValueOrDefault(portId, []);

    /// <summary>The links sourcing from a port.</summary>
    /// <param name="portId">The id of the port.</param>
    public ImmutableArray<PipeWireLink> GetOutputLinksForPort(uint portId) =>
        LinksByOutput.GetValueOrDefault(portId, []);

    /// <summary>Every link attached to a node, in either direction, each once.</summary>
    /// <param name="nodeId">The id of the node.</param>
    public ImmutableArray<PipeWireLink> GetLinksForNode(uint nodeId) =>
        [.. Links.Where(link => link.InputNodeId == nodeId || link.OutputNodeId == nodeId)];

    /// <summary>The node that owns a port, or <see langword="null"/> if it has left the graph.</summary>
    /// <param name="port">The port.</param>
    public PipeWireNode? GetNodeForPort(PipeWirePort port)
    {
        ArgumentNullException.ThrowIfNull(port);
        return GetNode(port.NodeId);
    }

    /// <summary>Both ends of a link, each null once it has left the graph.</summary>
    /// <param name="link">The link.</param>
    public (PipeWirePort? Output, PipeWirePort? Input) GetEndpoints(PipeWireLink link)
    {
        ArgumentNullException.ThrowIfNull(link);
        return (GetPort(link.OutputPortId), GetPort(link.InputPortId));
    }

    /// <summary>Whether media can be read from a node: it has a data output port.</summary>
    /// <param name="node">The node.</param>
    /// <remarks>An audio sink counts, because its monitor ports are outputs.</remarks>
    public bool CanCaptureFrom(PipeWireNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return GetPortsForNode(node.Id).Any(static port => port.IsDataOutput);
    }

    /// <summary>Whether media can be sent to a node: it has a data input port.</summary>
    /// <param name="node">The node.</param>
    public bool CanSendTo(PipeWireNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return GetPortsForNode(node.Id).Any(static port => port.IsDataInput);
    }

    /// <summary>The nodes video can be read from.</summary>
    public ImmutableArray<PipeWireNode> GetVideoSources() =>
        [.. Nodes.Where(node => node.Media is PipeWireMediaKind.Video && CanCaptureFrom(node))];

    /// <summary>The nodes audio can be read from, sinks included: their monitor ports can be read.</summary>
    public ImmutableArray<PipeWireNode> GetAudioSources() =>
        [.. Nodes.Where(node => node.Media is PipeWireMediaKind.Audio && CanCaptureFrom(node))];

    /// <summary>The audio sinks playback can be routed to, such as speakers or a virtual cable.</summary>
    /// <remarks>The streams of other clients are left out.</remarks>
    public ImmutableArray<PipeWireNode> GetAudioSinks() =>
        [
            .. Nodes.Where(node =>
                node.Media is PipeWireMediaKind.Audio
                && node.Flow is PipeWireMediaFlow.Sink
                && node.MediaClass?.StartsWith("Stream/", StringComparison.Ordinal) != true
                && CanSendTo(node)
            ),
        ];

    private static FrozenDictionary<uint, ImmutableArray<T>> Group<T>(
        ImmutableArray<T> objects,
        Func<T, uint> key
    ) =>
        objects
            .GroupBy(key)
            .ToFrozenDictionary(
                static group => group.Key,
                static group => group.ToImmutableArray()
            );

    // Threads that ask for the first time together may both filter; all of them get the same array.
    private ImmutableArray<T> Only<T>(ref ImmutableArray<T> cache)
        where T : PipeWireObject
    {
        if (cache.IsDefault)
            ImmutableInterlocked.InterlockedInitialize(ref cache, [.. Objects.OfType<T>()]);
        return cache;
    }
}
