using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Graph;

/// <summary>Brings what the daemon announces into the graph and to those who wait for it. On the loop thread.</summary>
/// <param name="registry">Raises the events.</param>
/// <param name="graph">The graph.</param>
/// <param name="created">The objects this client asked for, which wait for their announcement.</param>
/// <param name="logger">Where the registry logs.</param>
[SupportedOSPlatform("linux")]
internal sealed partial class GraphUpdates(
    PipeWireRegistry registry,
    GraphStore graph,
    CreatedObjects created,
    ILogger logger
)
{
    private readonly ILogger _logger = logger;

    /// <summary>An object appeared.</summary>
    /// <param name="interfaceType">The name of its interface, empty when the daemon sent none.</param>
    /// <param name="id">Its id.</param>
    /// <param name="permissions">What this client may do with it.</param>
    /// <param name="version">The version of its interface.</param>
    /// <param name="properties">The properties that travel with the announcement.</param>
    internal void OnAdded(
        ReadOnlySpan<byte> interfaceType,
        uint id,
        PipeWirePermissions permissions,
        uint version,
        PipeWireProperties properties
    )
    {
        if (registry.IsDisposed)
        {
            return;
        }

        PipeWireObject? added;
        try
        {
            added = PipeWireObject.Create(interfaceType, id, permissions, version, properties);
        }
        catch (FormatException malformed)
        {
            LogMalformed(id, Encoding.UTF8.GetString(interfaceType), malformed.Message);
            created.Refuse(id, malformed.Message);
            return;
        }

        if (added is null)
        {
            string unknown = Encoding.UTF8.GetString(interfaceType);
            LogUnknownInterface(id, unknown);
            created.Refuse(id, "its interface is unknown");
            return;
        }

        if (!graph.TryAdd(added))
        {
            LogPortOfRemovedNode(id);
            created.Refuse(id, "its node was already removed");
            return;
        }

        LogAdded(added.GetType(), id);
        created.Publish(added);
        registry.RaiseAdded(added);
        registry.RaiseGraphChanged();
    }

    /// <summary>An object is gone.</summary>
    /// <param name="id">Its id, which the daemon may give to another object now.</param>
    internal void OnRemoved(uint id)
    {
        if (registry.IsDisposed)
        {
            return;
        }

        created.Remove(id);
        IReadOnlyList<PipeWireObject> removed = graph.Remove(id);
        foreach (PipeWireObject gone in removed)
        {
            LogRemoved(gone.GetType(), gone.Id);
            registry.RaiseRemoved(gone);
        }

        if (removed.Count > 0)
        {
            registry.RaiseGraphChanged();
        }
    }

    /// <summary>Handling an announcement threw.</summary>
    /// <param name="id">The id it was called for.</param>
    /// <param name="exception">What it threw.</param>
    internal void OnFault(uint id, Exception exception)
    {
        LogFault(id, exception);
        created.Refuse(id, exception.Message);
    }

    /// <summary>Adds the properties that only a bound object tells.</summary>
    /// <param name="id">The object.</param>
    /// <param name="observed">What it told.</param>
    internal void Enrich(uint id, PipeWireProperties observed)
    {
        if (registry.IsDisposed)
        {
            return;
        }

        bool changed;
        try
        {
            changed = graph.Update(id, held =>
            {
                // The answer to a bind can arrive after the id was given to another object.
                if (held.Serial is { } known && observed.Serial is { } told && known != told)
                {
                    return held;
                }

                PipeWireProperties merged = held.Properties.MergedWith(observed);
                return ReferenceEquals(merged, held.Properties)
                    ? held
                    : held.WithProperties(merged);
            });
        }
        catch (FormatException malformed)
        {
            LogMalformedUpdate(id, malformed.Message);
            return;
        }

        if (changed)
        {
            registry.RaiseGraphChanged();
        }
    }

    [LoggerMessage(EventId = 1100, Level = LogLevel.Trace, Message = "added {Type} {Id}")]
    private partial void LogAdded(Type type, uint id);

    [LoggerMessage(EventId = 1101, Level = LogLevel.Trace, Message = "removed {Type} {Id}")]
    private partial void LogRemoved(Type type, uint id);

    [LoggerMessage(
        EventId = 1103,
        Level = LogLevel.Warning,
        Message = "skipped {Interface} {Id}: {Reason}"
    )]
    private partial void LogMalformed(uint id, string @interface, string reason);

    [LoggerMessage(
        EventId = 1104,
        Level = LogLevel.Warning,
        Message = "ignored the new properties of global {Id}: {Reason}"
    )]
    private partial void LogMalformedUpdate(uint id, string reason);

    [LoggerMessage(
        EventId = 1105,
        Level = LogLevel.Debug,
        Message = "skipped port {Id}: its node was already removed"
    )]
    private partial void LogPortOfRemovedNode(uint id);

    [LoggerMessage(
        EventId = 1106,
        Level = LogLevel.Debug,
        Message = "skipped global {Id}: unknown interface '{Interface}'"
    )]
    private partial void LogUnknownInterface(uint id, string @interface);

    [LoggerMessage(
        EventId = 1108,
        Level = LogLevel.Error,
        Message = "the announcement of global {Id} could not be handled"
    )]
    private partial void LogFault(uint id, Exception exception);
}
