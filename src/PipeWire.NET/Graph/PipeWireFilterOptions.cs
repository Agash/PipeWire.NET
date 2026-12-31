namespace PipeWire.NET.Graph;

/// <summary>How a filter joins the graph.</summary>
public sealed record PipeWireFilterOptions
{
    /// <summary>Gets the defaults: active, and running in the graph's cycles on the realtime thread.</summary>
    public static PipeWireFilterOptions Default { get; } = new();

    /// <summary>
    /// Gets or initializes a value indicating whether the filter drives the graph's cycles instead of following them, when the
    /// daemon picks it for that (<see cref="PipeWireFilter.IsDriving"/>).
    /// </summary>
    public bool Driver { get; init; }

    /// <summary>
    /// Gets or initializes a value indicating whether the filter waits for <see cref="PipeWireFilter.TriggerCycle"/> in each
    /// cycle, for one whose work depends on something outside the graph.
    /// </summary>
    public bool RunsOnTrigger { get; init; }

    /// <summary>
    /// Gets or initializes a value indicating whether the filter joins without processing, until
    /// <see cref="PipeWireFilter.SetActive"/>.
    /// </summary>
    public bool StartsInactive { get; init; }

    /// <summary>
    /// Gets or initializes a value indicating whether cycles run on the loop thread, where a handler may allocate and take
    /// longer. The output is then one cycle late.
    /// </summary>
    public bool ProcessesOnLoopThread { get; init; }

    internal PipeWireFilterFlags Flags =>
        (Driver ? PipeWireFilterFlags.Driver : PipeWireFilterFlags.None)
        | (RunsOnTrigger ? PipeWireFilterFlags.Trigger : PipeWireFilterFlags.None)
        | (StartsInactive ? PipeWireFilterFlags.Inactive : PipeWireFilterFlags.None)
        | (ProcessesOnLoopThread ? PipeWireFilterFlags.None : PipeWireFilterFlags.RtProcess);
}
