namespace PipeWire.NET.Graph;

/// <summary>Processes one cycle of a filter.</summary>
/// <param name="filter">The filter.</param>
/// <param name="cycle">The cycle, which the ports take to hand out their buffers.</param>
/// <remarks>
/// The whole graph waits for it on the realtime thread, so it must not allocate, lock, wait or call back into this library
/// beyond the ports.
/// </remarks>
public delegate void PipeWireFilterProcessHandler(PipeWireFilter filter, PipeWireFilterCycle cycle);
