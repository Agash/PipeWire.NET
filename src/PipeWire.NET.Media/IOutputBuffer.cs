namespace PipeWire.NET.Media;

/// <summary>What a stream put behind a buffer of its pool. Disposed when the buffer leaves the pool.</summary>
internal interface IOutputBuffer : IDisposable;
