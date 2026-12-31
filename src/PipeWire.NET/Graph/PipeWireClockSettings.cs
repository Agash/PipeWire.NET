using System.Globalization;
using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>The clock of the graph, as the <c>settings</c> store has it.</summary>
/// <remarks>
/// <para>
/// These are what the graph negotiates around. A driver that cannot follow keeps its own rate, and the nodes resample.
/// </para>
/// <para>
/// Forcing a value affects every program on the computer. The daemon checks one only when its configuration turns on
/// <c>settings.check-rate</c> or <c>settings.check-quantum</c>, both off by default, and then drops it without an error: read
/// the value back to see what holds.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
public sealed class PipeWireClockSettings
{
    private const string ForcedRateKey = "clock.force-rate";
    private const string ForcedQuantumKey = "clock.force-quantum";

    private readonly PipeWireMetadataProxy _store;

    /// <summary>Initializes a new instance of the <see cref="PipeWireClockSettings"/> class.</summary>
    /// <param name="store">The bound <c>settings</c> store. It stays the caller's.</param>
    public PipeWireClockSettings(PipeWireMetadataProxy store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <summary>Gets the sample rate in Hz, null when the store does not have it.</summary>
    public int? Rate => Read("clock.rate");

    /// <summary>Gets the size of a cycle in samples, null when the store does not have it.</summary>
    public int? Quantum => Read("clock.quantum");

    /// <summary>Gets the smallest quantum the graph goes down to, null when the store does not have it.</summary>
    public int? MinQuantum => Read("clock.min-quantum");

    /// <summary>Gets the largest quantum the graph goes up to, null when the store does not have it.</summary>
    public int? MaxQuantum => Read("clock.max-quantum");

    /// <summary>Gets the rate the graph is held to, null when it is free to choose.</summary>
    public int? ForcedRate => Read(ForcedRateKey) is { } rate and not 0 ? rate : null;

    /// <summary>Gets the quantum the graph is held to, null when it is free to choose.</summary>
    public int? ForcedQuantum => Read(ForcedQuantumKey) is { } quantum and not 0 ? quantum : null;

    /// <summary>Holds the graph to one sample rate until <see cref="ReleaseRateAsync"/>.</summary>
    /// <param name="hertz">The rate.</param>
    /// <param name="cancellationToken">Abandons the wait. The daemon may still make the change.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="hertz"/> is not positive.</exception>
    /// <exception cref="PipeWireRequestRefusedException">The daemon refused the write.</exception>
    public Task ForceRateAsync(int hertz, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(hertz);
        return WriteAsync(ForcedRateKey, hertz, cancellationToken);
    }

    /// <summary>Lets the graph choose its sample rate again.</summary>
    /// <param name="cancellationToken">Abandons the wait. The daemon may still make the change.</param>
    /// <exception cref="PipeWireRequestRefusedException">The daemon refused the write.</exception>
    public Task ReleaseRateAsync(CancellationToken cancellationToken = default) =>
        WriteAsync(ForcedRateKey, 0, cancellationToken);

    /// <summary>Holds the graph to one quantum until <see cref="ReleaseQuantumAsync"/>.</summary>
    /// <param name="samples">The quantum.</param>
    /// <param name="cancellationToken">Abandons the wait. The daemon may still make the change.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="samples"/> is not positive.</exception>
    /// <exception cref="PipeWireRequestRefusedException">The daemon refused the write.</exception>
    public Task ForceQuantumAsync(int samples, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(samples);
        return WriteAsync(ForcedQuantumKey, samples, cancellationToken);
    }

    /// <summary>Lets the graph choose its quantum again.</summary>
    /// <param name="cancellationToken">Abandons the wait. The daemon may still make the change.</param>
    /// <exception cref="PipeWireRequestRefusedException">The daemon refused the write.</exception>
    public Task ReleaseQuantumAsync(CancellationToken cancellationToken = default) =>
        WriteAsync(ForcedQuantumKey, 0, cancellationToken);

    // Bare integers without a type (settings.c), where other stores hold JSON.
    private int? Read(string key) =>
        int.TryParse(_store.Get(key), CultureInfo.InvariantCulture, out int value) ? value : null;

    private Task WriteAsync(string key, int value, CancellationToken cancellationToken) =>
        _store.SetAsync(
            key,
            value.ToString(CultureInfo.InvariantCulture),
            cancellationToken: cancellationToken
        );
}
