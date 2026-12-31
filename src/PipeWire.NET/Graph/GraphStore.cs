using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>The objects a registry knows, and the snapshot of them.</summary>
/// <remarks>
/// The loop thread writes and any thread reads. Every change happens under the lock that a snapshot is built under,
/// so a snapshot never holds half of one.
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed class GraphStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<uint, PipeWireObject> _objects = [];

    // The ids of removed nodes, until a node takes them again. The daemon removes a node before it takes its ports
    // down, and that can still announce ports of it (impl-node.c, pw_impl_node_destroy).
    private readonly HashSet<uint> _removedNodes = [];

    // Null after a change. Built when somebody asks: the daemon announces its whole graph object by object.
    private PipeWireGraphSnapshot? _current;
    private long _version;

    /// <summary>The graph as of the last change.</summary>
    internal PipeWireGraphSnapshot Current
    {
        get
        {
            if (Volatile.Read(ref _current) is { } current)
                return current;

            lock (_gate)
                return _current ??= new PipeWireGraphSnapshot(++_version, _objects.Values);
        }
    }

    /// <summary>The object with this id, or null.</summary>
    internal PipeWireObject? Find(uint id)
    {
        lock (_gate)
            return _objects.GetValueOrDefault(id);
    }

    /// <summary>Adds an object the daemon announced.</summary>
    /// <returns>False for a port of a node that is already gone.</returns>
    internal bool TryAdd(PipeWireObject added)
    {
        lock (_gate)
        {
            if (added is PipeWirePort port && _removedNodes.Contains(port.NodeId))
                return false;
            if (added is PipeWireNode)
                _removedNodes.Remove(added.Id);

            _objects[added.Id] = added;
            _current = null;
            return true;
        }
    }

    /// <summary>Removes an object, and with a node its ports and their links.</summary>
    /// <returns>What left the graph: links, then ports, then the object itself. Empty when the id is unknown.</returns>
    /// <remarks>
    /// The daemon removes the ports and links of a node in events of their own that follow later. A snapshot from in
    /// between would list ports without their node.
    /// </remarks>
    internal IReadOnlyList<PipeWireObject> Remove(uint id)
    {
        lock (_gate)
        {
            if (!_objects.TryGetValue(id, out PipeWireObject? removed))
                return [];

            List<PipeWireObject> gone = [];
            if (removed is PipeWireNode)
            {
                _removedNodes.Add(id);
                gone.AddRange(
                    _objects
                        .Values.OfType<PipeWireLink>()
                        .Where(link => link.InputNodeId == id || link.OutputNodeId == id)
                );
                gone.AddRange(
                    _objects.Values.OfType<PipeWirePort>().Where(port => port.NodeId == id)
                );
            }

            gone.Add(removed);
            foreach (PipeWireObject leaving in gone)
                _objects.Remove(leaving.Id);
            _current = null;
            return gone;
        }
    }

    /// <summary>Replaces an object with a changed copy.</summary>
    /// <param name="id">The id of the object.</param>
    /// <param name="change">Returns the changed copy, or the object it was given when there is nothing to change.</param>
    /// <returns>Whether the graph changed.</returns>
    internal bool Update(uint id, Func<PipeWireObject, PipeWireObject> change)
    {
        lock (_gate)
        {
            if (!_objects.TryGetValue(id, out PipeWireObject? held))
                return false;

            PipeWireObject changed = change(held);
            if (ReferenceEquals(changed, held))
                return false;

            _objects[id] = changed;
            _current = null;
            return true;
        }
    }
}
