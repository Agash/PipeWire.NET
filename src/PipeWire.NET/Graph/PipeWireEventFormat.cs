namespace PipeWire.NET.Graph;

/// <summary>What the events of a <see cref="PipeWireEventPort"/> are.</summary>
public enum PipeWireEventFormat
{
    /// <summary>MIDI 1.0 messages.</summary>
    Midi = 0,

    /// <summary>Universal MIDI Packets, as MIDI 2.0 has them. The graph shows the port as a MIDI port.</summary>
    Ump = 1,

    /// <summary>Values that change over time, and OSC messages.</summary>
    Control = 2,
}
