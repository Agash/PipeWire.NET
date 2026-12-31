namespace PipeWire.NET.Graph;

/// <summary>One cycle of a filter. The ports hand out their buffers for it, and it ends with the handler.</summary>
public readonly ref struct PipeWireFilterCycle
{
    internal PipeWireFilterCycle(
        PipeWireFilter filter,
        PipeWireGraphClock clock,
        PipeWireVideoGeometry? video
    )
    {
        Filter = filter;
        Clock = clock;
        Video = video;
    }

    /// <summary>Gets the clock of the graph.</summary>
    public PipeWireGraphClock Clock { get; }

    /// <summary>Gets how many samples each audio port has: the quantum.</summary>
    public int SampleCount => (int)Clock.Duration;

    /// <summary>Gets the frames of the graph, null when it runs no video.</summary>
    public PipeWireVideoGeometry? Video { get; }

    internal PipeWireFilter? Filter { get; }
}
