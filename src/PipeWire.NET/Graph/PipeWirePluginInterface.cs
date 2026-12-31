namespace PipeWire.NET.Graph;

/// <summary>What a <see cref="PipeWirePluginProvider"/> takes out of a SPA plugin.</summary>
public enum PipeWirePluginInterface
{
    /// <summary>A node, such as the one of <c>audiotestsrc</c>.</summary>
    Node,

    /// <summary>A device, such as the monitor <c>api.v4l2.enum.udev</c>.</summary>
    Device,
}
