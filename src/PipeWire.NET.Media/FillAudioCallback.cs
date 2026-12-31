namespace PipeWire.NET.Media;

/// <summary>Writes the samples of a cycle.</summary>
/// <param name="buffer">Where they go, and in which format.</param>
/// <returns>
/// How many bytes were written, rounded down to whole frames. Zero publishes an empty buffer, which the consumer sees as an
/// underrun; for silence, clear the samples and return their length.
/// </returns>
public delegate int FillAudioCallback(AudioBuffer buffer);
