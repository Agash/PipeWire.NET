using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PipeWire.NET.Tests;

/// <summary>What arrived of a <see cref="Ramp"/>, from its first sample; the silence a graph sends before it is left out.</summary>
[SupportedOSPlatform("linux")]
internal sealed class RampRecorder
{
    private const int Enough = 8000;
    private readonly Collected<float> _samples = [];

    /// <summary>Gets how many samples arrived.</summary>
    internal int Count
    {
        get
        {
            lock (_samples)
            {
                return _samples.Count;
            }
        }
    }

    /// <summary>Takes samples in, from any thread.</summary>
    /// <param name="samples">The samples as they arrived.</param>
    internal void Record(ReadOnlySpan<byte> samples)
    {
        unsafe
        {
            lock (_samples)
            {
                foreach (float sample in MemoryMarshal.Cast<byte, float>(samples))
                {
                    if (_samples.Count < Enough && (_samples.Count > 0 || sample != 0f))
                    {
                        _samples.Add(sample);
                    }
                }
            }
        }
    }

    /// <summary>Waits for a number of samples, or for a while.</summary>
    /// <param name="count">The number.</param>
    /// <param name="cancellationToken">Gives up waiting.</param>
    internal Task<bool> ReachAsync(int count, CancellationToken cancellationToken) =>
        _samples.Reaching(count).Within(TimeSpan.FromSeconds(6), cancellationToken);

    /// <summary>Fails when the ramp did not arrive in order. A graph may drop a cycle while it links the two ends.</summary>
    /// <param name="what">What the samples went through, for the message.</param>
    internal void AssertIntact(string what)
    {
        float[] got;
        lock (_samples)
        {
            got = [.. _samples];
        }

        Assert.IsGreaterThan(
            500,
            got.Length,
            string.Create(
                CultureInfo.InvariantCulture,
                $"{what}: only {got.Length} samples of the ramp arrived"
            )
        );
        int breaks = got.Zip(got.Skip(1)).Count(static pair => pair.Second != pair.First + 1f);
        Assert.IsLessThanOrEqualTo(
            2,
            breaks,
            string.Create(
                CultureInfo.InvariantCulture,
                $"{what}: the ramp broke {breaks} times, so a buffer was reordered or recycled in use"
            )
        );
    }
}
