namespace PipeWire.NET.Media;

/// <summary>Writes the next frame.</summary>
/// <param name="buffer">Where it goes.</param>
/// <returns>Whether there is a frame; false publishes nothing in this cycle.</returns>
public delegate bool FillVideoCallback(VideoBuffer buffer);
