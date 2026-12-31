#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>A port of a <see cref="PipeWireFilter"/>, which other nodes are linked to.</summary>
/// <remarks>
/// A port has one buffer for each cycle and hands it out once. It has none while nothing is linked to it. What a port hands
/// out is the graph's own memory and must not be used after the handler has returned.
/// </remarks>
[SupportedOSPlatform("linux")]
public abstract class PipeWireFilterPort
{
    // SAFETY: the port is used only in a cycle, which its removal waits for, and a span is no longer than the block.
    private unsafe void* _native;

    private protected PipeWireFilterPort(PipeWireFilter filter, SpaDirection direction, string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (direction is not (SpaDirection.Input or SpaDirection.Output))
        {
            throw new ArgumentOutOfRangeException(nameof(direction), direction, message: null);
        }

        Filter = filter;
        Direction = direction;
        Name = name;
    }

    /// <summary>Gets the filter the port belongs to.</summary>
    public PipeWireFilter Filter { get; }

    /// <summary>Gets which way the media of the port goes.</summary>
    public SpaDirection Direction { get; }

    /// <summary>Gets the name of the port in the graph.</summary>
    public string Name { get; }

    /// <summary>Gets what the port carries, as <c>format.dsp</c> has it.</summary>
    internal abstract string DspFormat { get; }

    /// <summary>
    /// Gets or sets the native port, null once it is removed. Written while no cycle runs.
    /// </summary>
    /// <safety>The pointer is valid until the port is removed, which happens between cycles.</safety>
    internal unsafe void* Native
    {
        get
        {
            unsafe
            {
                return _native;
            }
        }
        set
        {
            unsafe
            {
                _native = value;
            }
        }
    }

    /// <summary>Sets or removes properties of the port.</summary>
    /// <param name="properties">The keys with their values; an empty value removes the key.</param>
    /// <returns>How many properties changed.</returns>
    /// <exception cref="InvalidOperationException">The port has been removed.</exception>
    /// <exception cref="ObjectDisposedException">The filter has been disposed.</exception>
    public int UpdateProperties(IReadOnlyDictionary<string, string> properties) =>
        Filter.UpdateProperties(properties, this);

    /// <summary>The format of the port is set or withdrawn. On the loop thread.</summary>
    /// <param name="ports">The ports of the filter.</param>
    internal virtual void OnFormat(FilterPorts ports) { }

    /// <summary>Takes the buffer of a cycle. It goes back to the graph with the end of the cycle.</summary>
    /// <param name="cycle">The cycle.</param>
    /// <returns>The first block of the buffer, null when there is no buffer.</returns>
    /// <exception cref="ArgumentException">The cycle is another filter's.</exception>
    private protected unsafe spa_data* TakeBuffer(PipeWireFilterCycle cycle)
    {
        if (cycle.Filter != Filter)
        {
            throw new ArgumentException(
                $"The cycle is not one of the filter that port '{Name}' belongs to.",
                nameof(cycle)
            );
        }

        unsafe
        {
            pw_buffer* taken = _native is null
                ? null
                : Interop.Native.pw_filter_dequeue_buffer(_native);
            if (taken is null)
            {
                return null;
            }

            // Queued right away, as pw_filter_get_dsp_buffer does: the graph takes it up after the handler.
            _ = Interop.Native.pw_filter_queue_buffer(_native, taken);
            spa_buffer* buffer = taken->buffer;
            return
                buffer->n_datas == 0
                || buffer->datas[0].data is null
                || buffer->datas[0].chunk is null
                ? null
                : &buffer->datas[0];
        }
    }

    /// <summary>
    /// The buffer of a cycle as values. A buffer that is too small for them is left empty: the graph can have a new size
    /// before the buffers for it.
    /// </summary>
    /// <typeparam name="T">The type of the values.</typeparam>
    /// <param name="cycle">The cycle.</param>
    /// <param name="count">How many values the cycle has.</param>
    /// <returns>The values, none when there is no buffer.</returns>
    private protected Span<T> TakeValues<T>(PipeWireFilterCycle cycle, int count)
        where T : unmanaged
    {
        unsafe
        {
            spa_data* data = TakeBuffer(cycle);
            if (data is null)
            {
                return [];
            }

            long size = (long)count * sizeof(T);
            bool fits = size <= data->maxsize;
            if (Direction == SpaDirection.Output)
            {
                data->chunk->offset = 0;
                data->chunk->size = fits ? (uint)size : 0;
                data->chunk->stride = sizeof(float);
                data->chunk->flags = 0;
            }

            return fits ? new Span<T>(data->data, count) : [];
        }
    }
}
