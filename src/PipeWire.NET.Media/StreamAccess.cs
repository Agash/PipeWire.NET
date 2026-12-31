#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>
/// A native stream with the loop lock held, so nothing destroys it until this is disposed. Without a stream
/// (<see cref="IsOpen"/> is false) it holds nothing.
/// </summary>
[SupportedOSPlatform("linux")]
internal readonly ref struct StreamAccess : IDisposable
{
    // SAFETY: the pointer is given out only while the loop's lock is held and the stream is open.
    private readonly PipeWireLoopLock _lock;
    private readonly unsafe pw_stream* _stream;

    /// <param name="held">The loop lock.</param>
    /// <param name="stream">The stream.</param>
    /// <safety>The stream exists for as long as the lock is held.</safety>
    internal unsafe StreamAccess(PipeWireLoopLock held, pw_stream* stream)
    {
        _lock = held;
        unsafe
        {
            _stream = stream;
        }
    }

    /// <summary>Gets a value indicating whether there is a stream.</summary>
    internal bool IsOpen
    {
        get
        {
            unsafe
            {
                return _stream is not null;
            }
        }
    }

    /// <summary>Gets the stream.</summary>
    /// <safety>The pointer is valid until this is disposed.</safety>
    internal unsafe pw_stream* Stream
    {
        get
        {
            unsafe
            {
                return _stream;
            }
        }
    }

    /// <summary>Lets go of the loop lock.</summary>
    public void Dispose() => _lock.Dispose();
}
