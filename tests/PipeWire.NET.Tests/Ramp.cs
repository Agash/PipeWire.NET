using System.Runtime.InteropServices;

namespace PipeWire.NET.Tests;

/// <summary>Samples that count up by one, so what a consumer received shows what is missing, altered or out of order.</summary>
internal sealed class Ramp
{
    private uint _last;

    /// <summary>Gets the value the next sample has.</summary>
    internal float Next => _last + 1;

    /// <summary>Writes the next samples.</summary>
    /// <param name="samples">Room for whole floats.</param>
    /// <returns>The bytes written.</returns>
    internal int Fill(Span<byte> samples)
    {
        unsafe
        {
            Span<float> floats = MemoryMarshal.Cast<byte, float>(samples);
            for (int i = 0; i < floats.Length; i++)
            {
                floats[i] = ++_last;
            }

            return floats.Length * sizeof(float);
        }
    }
}
