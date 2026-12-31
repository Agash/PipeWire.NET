#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Media;

/// <summary>The frame an application writes on its own thread, from taking a buffer until it is published.</summary>
/// <param name="output">The stream.</param>
/// <param name="logger">Where an abandoned frame is reported.</param>
[SupportedOSPlatform("linux")]
internal sealed partial class PushedFrames(PipeWireVideoOutput output, ILogger logger)
{
    // SAFETY: a buffer is used only while the stream counts it as outside, which removing it ends after waiting
    // for the writer.
    // How long a buffer that leaves the pool waits for a frame that is still being written into it.
    private static readonly TimeSpan _writerTimeout = TimeSpan.FromSeconds(1);

    private readonly ILogger _logger = logger;

    // One thread at a time begins or ends a frame. Never taken on the loop thread.
    private readonly Lock _gate = new();

    // Guards the open frame alone and is pulsed when it ends, which the loop thread waits for.
    private readonly object _ended = new();
    private OpenFrame? _open;

    /// <summary>Takes a free buffer.</summary>
    /// <param name="core">The stream.</param>
    /// <param name="format">The agreed format.</param>
    /// <param name="frame">The frame.</param>
    /// <returns>Whether there was one.</returns>
    /// <exception cref="InvalidOperationException">A frame is open already.</exception>
    internal bool TryBegin(
        PipeWireStreamCore core,
        scoped in VideoFormatInfo format,
        out PipeWireOutputFrame frame
    )
    {
        frame = default;
        lock (_gate)
        {
            if (Volatile.Read(ref _open) is not null)
            {
                throw new InvalidOperationException(
                    "A frame is open already. Publish or dispose it first."
                );
            }

            unsafe
            {
                if (Take(core) is not { } open)
                {
                    return false;
                }

                // Not under the loop lock: this can wait for the consumer, and other streams share the loop.
                if (!output.Buffers.TryOpen(open.Buffer, format, out OutputPicture picture))
                {
                    End(open);
                    _ = core.Buffers.Queue(open.Buffer, publish: false);
                    return false;
                }

                open.Picture = picture;
                frame = new PipeWireOutputFrame(this, open);
                return true;
            }
        }
    }

    /// <summary>Ends a frame. Does nothing when it has ended before.</summary>
    /// <param name="frame">The frame.</param>
    /// <param name="publish">Whether the consumer gets it.</param>
    /// <param name="isWritten">Whether it is finished; false when the application's GPU signals that.</param>
    internal void End(OpenFrame frame, bool publish, bool isWritten)
    {
        lock (_gate)
        {
            // Before the loop lock, which the loop thread holds while it waits for this.
            if (!End(frame))
            {
                return;
            }

            using StreamAccess access = frame.Core.Enter();
            unsafe
            {
                if (!access.IsOpen || !frame.Core.Buffers.IsOutside(frame.Buffer))
                {
                    return;
                }

                if (publish)
                {
                    output.Finish(frame.Buffer, frame.Picture, hasFrame: true, isWritten);
                }

                if (frame.Core.Buffers.Queue(frame.Buffer, publish) && publish)
                {
                    frame.Core.Cycles.Trigger();
                }
            }
        }
    }

    /// <summary>
    /// Waits for a frame that is being written into a buffer the stream takes away. On the loop thread, and not for ever:
    /// an application that never ends its frame would stop the loop.
    /// </summary>
    /// <param name="buffer">The buffer, which is gone when the caller returns.</param>
    /// <safety>The buffer is only compared, never read.</safety>
    internal unsafe void WaitForWriter(pw_buffer* buffer)
    {
        unsafe
        {
            lock (_ended)
            {
                while (_open is { } open && open.Buffer == buffer)
                {
                    if (Monitor.Wait(_ended, _writerTimeout))
                    {
                        continue;
                    }

                    LogAbandoned();
                    return;
                }
            }
        }
    }

    // Under the loop lock, so that the stream cannot take the buffer away before the frame says it is in use.
    private OpenFrame? Take(PipeWireStreamCore core)
    {
        using StreamAccess access = core.Enter();
        if (!access.IsOpen)
        {
            return null;
        }

        unsafe
        {
            pw_buffer* buffer = core.Buffers.Take();
            if (buffer is null)
            {
                return null;
            }

            var open = new OpenFrame(core, buffer);
            Volatile.Write(ref _open, open);
            return open;
        }
    }

    private bool End(OpenFrame frame)
    {
        lock (_ended)
        {
            if (_open != frame)
            {
                return false;
            }

            _open = null;
            Monitor.PulseAll(_ended);
            return true;
        }
    }

    [LoggerMessage(
        EventId = 2214,
        Level = LogLevel.Warning,
        Message = "a buffer leaves the pool although a frame is still written into it after a second"
    )]
    private partial void LogAbandoned();
}
