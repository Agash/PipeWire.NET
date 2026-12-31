namespace PipeWire.NET.Media;

/// <summary>What kind of memory a frame is in.</summary>
public enum PipeWireBufferType
{
    /// <summary>None this library knows.</summary>
    Unknown = 0,

    /// <summary>Memory of this process only.</summary>
    HostMemory = 1,

    /// <summary>Memory shared between processes, behind a file descriptor (a memfd).</summary>
    SharedMemory = 2,

    /// <summary>Memory of a device, behind a file descriptor. A GPU imports it without a copy.</summary>
    DmaBuf = 3,
}
