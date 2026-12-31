using System.Numerics;
using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>Video of a <see cref="PipeWireFilter"/>. The graph decides how large its frames are.</summary>
[SupportedOSPlatform("linux")]
public sealed class PipeWireVideoPort : PipeWireFilterPort
{
    internal PipeWireVideoPort(PipeWireFilter filter, SpaDirection direction, string name)
        : base(filter, direction, name) { }

    /// <inheritdoc/>
    internal override string DspFormat => "32 bit float RGBA video";

    /// <summary>The frame of a cycle: to read on an input, to fill on an output.</summary>
    /// <param name="cycle">The cycle.</param>
    /// <returns>
    /// The pixels as red, green, blue and alpha, row by row with <see cref="PipeWireVideoGeometry.Width"/> in each; none when
    /// the port has no buffer in the cycle or the graph runs no video.
    /// </returns>
    /// <exception cref="ArgumentException">The cycle is another filter's.</exception>
    public Span<Vector4> GetPixels(PipeWireFilterCycle cycle) =>
        TakeValues<Vector4>(
            cycle,
            cycle.Video is { } video ? checked(video.Width * video.Height) : 0
        );

    /// <inheritdoc/>
    internal override void OnFormat(FilterPorts ports) => ports.DeclareVideoBuffers(this);
}
