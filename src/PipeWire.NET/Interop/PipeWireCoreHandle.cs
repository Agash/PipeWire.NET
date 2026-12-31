#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace PipeWire.NET.Interop;

/// <summary>Owns the <c>pw_core</c> connection.</summary>
/// <remarks>
/// Every proxy holds a reference on it: disconnecting abandons the proxies that are still there, with a <c>leaked proxy</c>
/// in the log and their memory never freed. The listeners go first, because their hooks are linked into the memory
/// disconnecting frees.
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed class PipeWireCoreHandle : PipeWireObjectHandle
{
    // SAFETY: the handle keeps the native object, and its memory for listeners, until it is destroyed under the
    // loop's lock.
    private unsafe PipeWireCoreHandle(
        pw_core* native,
        PipeWireLoopHandle loop,
        PipeWireContextHandle context
    )
        : base((nint)native, loop, context) { }

    /// <safety>
    /// The pointer is valid while the handle is: the caller holds the loop's lock, or is on the loop.
    /// </safety>
    internal unsafe pw_core* Core => (pw_core*)handle;

    /// <summary>Connects to a daemon, or makes this process its own.</summary>
    /// <param name="context">The context, with its modules loaded.</param>
    /// <param name="loop">Its loop.</param>
    /// <param name="name">What the client calls itself.</param>
    /// <param name="inProcess">Whether the graph is this process's own.</param>
    /// <param name="socket">A socket that is connected to the daemon, borrowed, or null for the daemon of the session.</param>
    /// <exception cref="PipeWireConnectFailedException">There is no daemon, or it refused.</exception>
    internal static PipeWireCoreHandle Connect(
        PipeWireContextHandle context,
        PipeWireLoopHandle loop,
        string name,
        bool inProcess,
        SafeHandle? socket
    )
    {
        // A copy, because the connection closes the descriptor it runs over.
        using SafeFileHandle? duplicate = socket is null
            ? null
            : FdInterop.Borrow(socket, FdInterop.DuplicateWithCloseOnExec);
        unsafe
        {
            Native.pw_thread_loop_lock(loop.Loop);
            try
            {
                // The connection takes the properties, on failure too.
                pw_properties* properties = NativeDictionary.CopyToProperties([
                    new(PipeWireKeys.AppName, name),
                ]);
                pw_core* core;
                if (duplicate is not null)
                {
                    core = Native.pw_context_connect_fd(
                        context.Context,
                        (int)duplicate.DangerousGetHandle(),
                        properties,
                        user_data_size: 0
                    );
                }
                else if (inProcess)
                {
                    core = Native.pw_context_connect_self(
                        context.Context,
                        properties,
                        user_data_size: 0
                    );
                }
                else
                {
                    core = Native.pw_context_connect(
                        context.Context,
                        properties,
                        user_data_size: 0
                    );
                }

                int error = Marshal.GetLastSystemError();
                if (core is null)
                {
                    throw new PipeWireConnectFailedException(
                        duplicate is null ? "pw_context_connect" : "pw_context_connect_fd",
                        -error,
                        objectId: null,
                        duplicate is null
                            ? "is the PipeWire daemon running (pipewire.service, wireplumber.service)?"
                            : "the descriptor has to be a socket that is connected to a PipeWire daemon."
                    );
                }

                // The connection's from here on.
                duplicate?.SetHandleAsInvalid();
                return new PipeWireCoreHandle(core, loop, context);
            }
            finally
            {
                loop.Unlock();
            }
        }
    }

    /// <summary>Closes the socket to the daemon, whatever still holds the connection's memory.</summary>
    /// <remarks>
    /// A stream or proxy the application has not disposed keeps the connection object, but the loop that would answer the
    /// daemon has stopped. With the socket open the daemon would keep the client and its nodes in the graph, and the
    /// session manager, which waits for a node to answer when it configures it, would wait for the rest of its life.
    /// </remarks>
    /// <param name="loop">The loop.</param>
    internal void HangUp(PipeWireLoopHandle loop)
    {
        unsafe
        {
            // Takes the descriptor out of the connection, which disconnects it and leaves its objects valid.
            Native.pw_thread_loop_lock(loop.Loop);
            int socket = Native.pw_core_steal_fd(Core);
            loop.Unlock();
            if (socket >= 0)
            {
                _ = NativeLibc.close(socket);
            }
        }
    }

    /// <inheritdoc/>
    private protected override void Destroy()
    {
        unsafe
        {
            RemoveListeners();
            _ = Native.pw_core_disconnect(Core);
        }
    }
}
