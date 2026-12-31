using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>One channel of audio of a <see cref="PipeWireFilter"/>. A stereo filter has two for each side.</summary>
[SupportedOSPlatform("linux")]
public sealed class PipeWireAudioPort : PipeWireFilterPort
{
    internal PipeWireAudioPort(PipeWireFilter filter, SpaDirection direction, string name)
        : base(filter, direction, name) { }

    /// <inheritdoc/>
    internal override string DspFormat => "32 bit float mono audio";

    /// <summary>The samples of a cycle: to read on an input, to fill on an output.</summary>
    /// <param name="cycle">The cycle.</param>
    /// <returns>
    /// As many samples as the cycle has, or none when the port has no buffer in it. Those of an output hold whatever was
    /// there before.
    /// </returns>
    /// <exception cref="ArgumentException">The cycle is another filter's.</exception>
    public Span<float> GetSamples(PipeWireFilterCycle cycle) =>
        TakeValues<float>(cycle, cycle.SampleCount);
}
