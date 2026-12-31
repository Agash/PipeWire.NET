namespace PipeWire.NET.Graph;

/// <summary>The latency a port reports for one direction.</summary>
/// <remarks>
/// Three parts that add up: some in quantums of the graph, some in samples at its rate and some in time. The first two change
/// with the settings of the graph. The latency of a path is the sum of what its ports report.
/// </remarks>
/// <param name="Direction">Which side of the port this is about.</param>
/// <param name="MinQuantum">The least latency in quantums of the graph.</param>
/// <param name="MaxQuantum">The most.</param>
/// <param name="MinSamples">The least latency in samples at the rate of the graph.</param>
/// <param name="MaxSamples">The most.</param>
/// <param name="MinTime">The least latency as time.</param>
/// <param name="MaxTime">The most.</param>
public sealed record PipeWireLatency(
    SpaDirection Direction,
    float MinQuantum = 0f,
    float MaxQuantum = 0f,
    int MinSamples = 0,
    int MaxSamples = 0,
    TimeSpan MinTime = default,
    TimeSpan MaxTime = default
)
{
    /// <summary>Reads a parameter.</summary>
    /// <param name="param">The parameter.</param>
    /// <returns>The latency, or null when the parameter is none.</returns>
    public static PipeWireLatency? From(SpaObject? param) =>
        param?.ObjectType != SpaType.ObjectParamLatency
            ? null
            : new PipeWireLatency(
                param.Id<SpaDirection>(SpaParamLatency.Direction) ?? 0,
                param.Float(SpaParamLatency.MinQuantum) ?? 0f,
                param.Float(SpaParamLatency.MaxQuantum) ?? 0f,
                param.Int(SpaParamLatency.MinRate) ?? 0,
                param.Int(SpaParamLatency.MaxRate) ?? 0,
                Nanoseconds.ToTimeSpan(param.Long(SpaParamLatency.MinNs) ?? 0),
                Nanoseconds.ToTimeSpan(param.Long(SpaParamLatency.MaxNs) ?? 0)
            );

    /// <summary>This latency as the parameter object the daemon expects.</summary>
    public SpaObject ToParameter() =>
        new(
            SpaType.ObjectParamLatency,
            SpaParamType.Latency,
            [
                new SpaPodProperty(SpaParamLatency.Direction, 0, new SpaId(Direction)),
                new SpaPodProperty(SpaParamLatency.MinQuantum, 0, new SpaFloat(MinQuantum)),
                new SpaPodProperty(SpaParamLatency.MaxQuantum, 0, new SpaFloat(MaxQuantum)),
                new SpaPodProperty(SpaParamLatency.MinRate, 0, new SpaInt(MinSamples)),
                new SpaPodProperty(SpaParamLatency.MaxRate, 0, new SpaInt(MaxSamples)),
                new SpaPodProperty(
                    SpaParamLatency.MinNs,
                    0,
                    new SpaLong(Nanoseconds.From(MinTime))
                ),
                new SpaPodProperty(
                    SpaParamLatency.MaxNs,
                    0,
                    new SpaLong(Nanoseconds.From(MaxTime))
                ),
            ]
        );
}
