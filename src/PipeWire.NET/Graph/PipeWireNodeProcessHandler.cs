namespace PipeWire.NET.Graph;

/// <summary>Fills or reads the buffer of one cycle of a served node, on the realtime thread.</summary>
/// <param name="node">The node being processed.</param>
/// <param name="data">The buffer, as large as the peer made it.</param>
/// <returns>How many bytes were written, or 0 to publish nothing this cycle.</returns>
/// <remarks>The graph waits for it, so it must not allocate, lock or block.</remarks>
public delegate int PipeWireNodeProcessHandler(PipeWireNodeProvider node, Span<byte> data);
