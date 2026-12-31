#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Graph;

/// <summary>The ports of a filter. Everything here is called with the loop's lock held.</summary>
/// <remarks>
/// <c>pw_filter</c> goes through its ports in every cycle without a lock and frees a removed one at once
/// (<c>impl_node_process</c> and <c>free_port</c> in filter.c), so ports come and go while the data loop runs nothing.
/// </remarks>
/// <param name="handle">The filter.</param>
/// <param name="logger">Where the filter logs.</param>
[SupportedOSPlatform("linux")]
internal sealed partial class FilterPorts(PipeWireFilterHandle handle, ILogger logger)
{
    // SAFETY: a change is a local that outlives the call it is made with, and runs on the data loop, so no cycle
    // uses a port that goes.
    // What a graph publishes when nothing has set default.video.width and height.
    private const int DefaultVideoWidth = 640;
    private const int DefaultVideoHeight = 480;

    private readonly ILogger _logger = logger;

    // Updated in place by the graph.
    private unsafe spa_io_position* _position;

    /// <summary>Gets the ports in the order they were added.</summary>
    internal ImmutableArray<PipeWireFilterPort> All { get; private set; } = [];

    /// <summary>Makes the native port.</summary>
    /// <param name="port">The port.</param>
    /// <param name="properties">Further properties, which those of the port itself replace.</param>
    /// <exception cref="PipeWireInteropException">PipeWire refused it.</exception>
    internal void Add(PipeWireFilterPort port, IReadOnlyDictionary<string, string>? properties)
    {
        Dictionary<string, string> all = properties is null
            ? new(StringComparer.Ordinal)
            : new(properties, StringComparer.Ordinal);
        all[PipeWireKeys.FormatDsp] = port.DspFormat;
        all[PipeWireKeys.PortName] = port.Name;

        unsafe
        {
            var change = new PortChange
            {
                Filter = handle.Filter,
                Direction = port.Direction,
                Properties = NativeDictionary.CopyToProperties(all),
            };
            RunBetweenCycles(&OnAdd, &change);
            if (change.Port is null)
            {
                throw new PipeWireInteropException("pw_filter_add_port", -change.Error);
            }

            port.Native = change.Port;
        }

        All = All.Add(port);
    }

    /// <summary>Takes a port out of the graph.</summary>
    /// <param name="port">The port.</param>
    /// <returns>False when it is not a port of the filter, or not any more.</returns>
    /// <exception cref="PipeWireInteropException">PipeWire refused it.</exception>
    internal bool Remove(PipeWireFilterPort port)
    {
        ImmutableArray<PipeWireFilterPort> rest = All.Remove(port);
        if (rest.Length == All.Length)
        {
            return false;
        }

        All = rest;
        unsafe
        {
            // First, so that a cycle which begins before the port is gone does not find it.
            var change = new PortChange { Port = port.Native };
            port.Native = null;
            int result = RunBetweenCycles(&OnRemove, &change);
            if (result < 0)
            {
                throw new PipeWireInteropException("pw_filter_remove_port", result);
            }
        }

        return true;
    }

    /// <summary>The graph hands over the area with the size of its frames, or takes it back.</summary>
    /// <param name="position">The area, null for none.</param>
    /// <safety>The area stays valid until the filter announces another.</safety>
    internal unsafe void OnPosition(spa_io_position* position)
    {
        unsafe
        {
            _position = position;
        }
    }

    /// <summary>The format of a port is set.</summary>
    /// <param name="native">The port.</param>
    /// <safety>The pointer is only compared, never read.</safety>
    internal unsafe void OnFormat(void* native)
    {
        unsafe
        {
            foreach (PipeWireFilterPort port in All)
            {
                if (port.Native == native)
                {
                    port.OnFormat(this);
                    return;
                }
            }
        }
    }

    /// <summary>Asks for buffers that hold a frame of the graph.</summary>
    /// <remarks>
    /// <c>pw_filter</c> asks for none on a video port, and its buffers would have <c>clock.quantum_limit</c> bytes, which is
    /// less than a frame. Upstream's <c>video-dsp-src.c</c> asks in the same way.
    /// </remarks>
    /// <param name="port">A video port.</param>
    internal void DeclareVideoBuffers(PipeWireVideoPort port)
    {
        unsafe
        {
            PipeWireVideoGeometry? video = _position is null
                ? null
                : PipeWireVideoGeometry.From(&_position->video);
            int width = video?.Width ?? DefaultVideoWidth;
            int height = video?.Height ?? DefaultVideoHeight;
            int stride = checked(width * 4 * sizeof(float));
            int size = checked(stride * height);

            var buffers = new SpaObject(
                SpaType.ObjectParamBuffers,
                SpaParamType.Buffers,
                [
                    new(
                        SpaParamBuffers.Buffers,
                        SpaChoice.Between(new SpaInt(8), new SpaInt(2), new SpaInt(64))
                    ),
                    new(SpaParamBuffers.Blocks, new SpaInt(1)),
                    new(SpaParamBuffers.Size, new SpaInt(size)),
                    new(SpaParamBuffers.Stride, new SpaInt(stride)),
                ]
            );

            int result;
            fixed (byte* bytes = SpaPod.ToBytes(buffers))
            {
                var param = (spa_pod*)bytes;
                result = Native.pw_filter_update_params(handle.Filter, port.Native, &param, 1);
            }

            if (result < 0)
            {
                LogVideoBuffersRefused(port.Name, result);
            }
            else
            {
                LogVideoBuffersDeclared(port.Name, width, height, size);
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnAdd(
        spa_loop* loop,
        bool isAsync,
        uint seq,
        void* data,
        nuint size,
        void* userData
    )
    {
        unsafe
        {
            var change = (PortChange*)userData;
            change->Port = Native.pw_filter_add_port(
                change->Filter,
                change->Direction,
                PipeWireFilterPortFlags.MapBuffers,
                port_data_size: 0,
                change->Properties,
                @params: null,
                n_params: 0
            );
            change->Error = Marshal.GetLastSystemError();
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnRemove(
        spa_loop* loop,
        bool isAsync,
        uint seq,
        void* data,
        nuint size,
        void* userData
    )
    {
        unsafe
        {
            return Native.pw_filter_remove_port(((PortChange*)userData)->Port);
        }
    }

    // A loop without the method runs on this thread, and so does a filter that has no data loop yet.
    private unsafe int RunBetweenCycles(
        delegate* unmanaged[Cdecl]<spa_loop*, bool, uint, void*, nuint, void*, int> function,
        PortChange* change
    )
    {
        unsafe
        {
            int result = LoopCalls.Locked(
                Native.pw_filter_get_data_loop(handle.Filter),
                function,
                change
            );
            return result == -NativeLibc.EOPNOTSUPP
                ? function(null, false, 0, null, 0, change)
                : result;
        }
    }

    [LoggerMessage(
        EventId = 1300,
        Level = LogLevel.Debug,
        Message = "video port '{Port}' asks for {Width}x{Height} frames: buffers of {Size} bytes"
    )]
    private partial void LogVideoBuffersDeclared(string port, int width, int height, int size);

    [LoggerMessage(
        EventId = 1301,
        Level = LogLevel.Warning,
        Message = "the graph refused video port '{Port}' its buffer size ({Result}); it gets no frames that are larger than the default buffers"
    )]
    private partial void LogVideoBuffersRefused(string port, int result);

    [StructLayout(LayoutKind.Auto)]
    private struct PortChange
    {
        /// <safety>Set for one call that is made at once.</safety>
        internal unsafe pw_filter* Filter;

        /// <safety>Set for one call that is made at once.</safety>
        internal unsafe pw_properties* Properties;

        /// <safety>Set for one call that is made at once.</safety>
        internal unsafe void* Port;
        internal SpaDirection Direction;
        internal int Error;
    }
}
