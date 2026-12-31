#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>A buffer an application writes into on its own thread.</summary>
[SupportedOSPlatform("linux")]
internal sealed class OpenFrame
{
    // SAFETY: the pointer is only kept here; the stream's buffers say whether it is still valid.

    /// <param name="core">The stream it is from.</param>
    /// <param name="buffer">The buffer.</param>
    /// <safety>The buffer may be used while the stream counts it as outside.</safety>
    internal unsafe OpenFrame(PipeWireStreamCore core, pw_buffer* buffer)
    {
        Core = core;
        unsafe
        {
            Buffer = buffer;
        }
    }

    /// <summary>Gets the stream it is from.</summary>
    internal PipeWireStreamCore Core { get; }

    /// <summary>Gets the buffer.</summary>
    /// <safety>The buffer may be used while the stream counts it as outside.</safety>
    internal unsafe pw_buffer* Buffer { get; }

    /// <summary>Gets or sets where the frame goes.</summary>
    internal OutputPicture Picture { get; set; }
}
