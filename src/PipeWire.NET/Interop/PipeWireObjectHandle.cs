#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PipeWire.NET.Interop;

/// <summary>
/// Owns a native object that lives on a loop: a context, a connection, a proxy, a stream, a filter or a metadata store.
/// </summary>
/// <remarks>
/// <para>
/// Destroying one takes the loop's lock, and the object it was made from still has to exist, so a handle holds a reference
/// on both. Disposal then works in whatever order an application lets go.
/// </para>
/// <para>
/// The memory of the listeners belongs to the handle as well. The daemon library calls through it until the object is
/// destroyed, which can be later than the disposal of the wrapper.
/// </para>
/// <para>
/// A finalizer must never wait for the lock of a busy loop. Only a disposed handle destroys its object on the spot; that of
/// a handle nobody disposed goes to <see cref="NativeReaper"/>.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
internal abstract class PipeWireObjectHandle : SafeHandle
{
    // SAFETY: the handle keeps the native object, and its memory for listeners, until it is destroyed under the
    // loop's lock.
    private readonly PipeWireLoopHandle _loop;
    private readonly SafeHandle? _parent;
    private readonly List<(nint Events, nint Hook)> _listeners = [];
    private GCHandle _callbackData;
    private bool _disposed;

    /// <param name="native">The object. It stays the caller's when this throws.</param>
    /// <param name="loop">The loop it lives on.</param>
    /// <param name="parent">What it was made from and must not outlive, null for nothing but the loop.</param>
    /// <exception cref="ObjectDisposedException">The loop or the parent is already gone.</exception>
    private protected PipeWireObjectHandle(nint native, PipeWireLoopHandle loop, SafeHandle? parent)
        : base(invalidHandleValue: 0, ownsHandle: true)
    {
        ArgumentNullException.ThrowIfNull(loop);
        _loop = loop;
        _parent = parent;

        bool referenced = false;
        loop.DangerousAddRef(ref referenced);
        try
        {
            parent?.DangerousAddRef(ref referenced);
        }
        catch
        {
            loop.DangerousRelease();
            throw;
        }

        // Last: a handle that is valid holds both references.
        SetHandle(native);
    }

    /// <inheritdoc/>
    public override bool IsInvalid => handle == 0;

    /// <summary>Allocates the memory of a listener, which is freed after the object is destroyed.</summary>
    /// <param name="size">The size of the interface's table of events.</param>
    /// <param name="hook">What links the listener to the object, zeroed.</param>
    /// <returns>The table of events, zeroed.</returns>
    /// <safety>The memory is valid until the handle is released, and has the size asked for.</safety>
    internal unsafe void* AllocateListener(nuint size, out spa_hook* hook)
    {
        unsafe
        {
            void* events = NativeMemory.AllocZeroed(size);
            hook = (spa_hook*)NativeMemory.AllocZeroed((nuint)sizeof(spa_hook));
            _listeners.Add(((nint)events, (nint)hook));
            return events;
        }
    }

    /// <summary>Makes what the callbacks find <paramref name="target"/> by, valid until the object is destroyed.</summary>
    /// <param name="target">
    /// The object the callbacks are for. It is held weakly: a strong reference would keep every one alive that an application
    /// forgot to dispose.
    /// </param>
    /// <safety>Valid as user data until the handle is released.</safety>
    internal unsafe void* CreateCallbackData(object target)
    {
        unsafe
        {
            _callbackData = GCHandle.Alloc(target, GCHandleType.Weak);
            return (void*)GCHandle.ToIntPtr(_callbackData);
        }
    }

    /// <summary>Destroys the native object, under the loop's lock.</summary>
    private protected abstract void Destroy();

    /// <summary>Frees what the object referred to, after it is destroyed.</summary>
    private protected virtual void Free() { }

    /// <summary>Unlinks the listeners, for an object that does not do it when it is destroyed.</summary>
    private protected void RemoveListeners()
    {
        unsafe
        {
            foreach ((nint _, nint hook) in _listeners)
            {
                SpaHookList.Remove((spa_hook*)hook);
            }
        }
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _disposed = true;
        }

        base.Dispose(disposing);
    }

    /// <inheritdoc/>
    protected override bool ReleaseHandle()
    {
        if (_disposed)
        {
            Release();
            return true;
        }

        unsafe
        {
            NativeReaper.Enqueue((nint)_loop.Loop, Release);
        }

        return true;
    }

    private void Release()
    {
        try
        {
            unsafe
            {
                pw_thread_loop* loop = _loop.Loop;
                Native.pw_thread_loop_lock(loop);
                try
                {
                    Destroy();

                    // Under the lock, where the wrappers ask whether the object is still there.
                    handle = 0;
                }
                finally
                {
                    _loop.Unlock();
                }
            }
        }
        finally
        {
            Free();

            // The parent first: it needs the loop to go itself.
            _parent?.DangerousRelease();
            _loop.DangerousRelease();
            unsafe
            {
                foreach ((nint events, nint hook) in _listeners)
                {
                    NativeMemory.Free((void*)events);
                    NativeMemory.Free((void*)hook);
                }

                if (_callbackData.IsAllocated)
                {
                    _callbackData.Free();
                }
            }

            _listeners.Clear();
        }
    }
}
