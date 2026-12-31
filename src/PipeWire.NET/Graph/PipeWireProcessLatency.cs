namespace PipeWire.NET.Graph;

/// <summary>The latency a node adds by processing.</summary>
/// <remarks>
/// A node that filters or buffers has to say how much, or every latency after it is wrong by that. Give it in the unit it comes
/// in: a look-ahead of a whole buffer is a <see cref="Quantum"/> of 1, a filter with a number of taps is
/// <see cref="Samples"/>, a fixed delay is <see cref="Time"/>. The three add up.
/// </remarks>
/// <param name="Quantum">The latency in quantums of the graph.</param>
/// <param name="Samples">The latency in samples at the rate of the graph.</param>
/// <param name="Time">The latency as time.</param>
public sealed record PipeWireProcessLatency(
    float Quantum = 0f,
    int Samples = 0,
    TimeSpan Time = default
)
{
    /// <summary>Reads a parameter.</summary>
    /// <param name="param">The parameter.</param>
    /// <returns>The latency, or null when the parameter is none.</returns>
    public static PipeWireProcessLatency? From(SpaObject? param) =>
        param?.ObjectType != SpaType.ObjectParamProcessLatency
            ? null
            : new PipeWireProcessLatency(
                param.Float(SpaParamProcessLatency.Quantum) ?? 0f,
                param.Int(SpaParamProcessLatency.Rate) ?? 0,
                Nanoseconds.ToTimeSpan(param.Long(SpaParamProcessLatency.Ns) ?? 0)
            );

    /// <summary>This latency as the parameter object the daemon expects.</summary>
    public SpaObject ToParameter() =>
        new(
            SpaType.ObjectParamProcessLatency,
            SpaParamType.ProcessLatency,
            [
                new SpaPodProperty(SpaParamProcessLatency.Quantum, 0, new SpaFloat(Quantum)),
                new SpaPodProperty(SpaParamProcessLatency.Rate, 0, new SpaInt(Samples)),
                new SpaPodProperty(
                    SpaParamProcessLatency.Ns,
                    0,
                    new SpaLong(Nanoseconds.From(Time))
                ),
            ]
        );
}
