#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.InteropServices;

namespace PipeWire.NET.Interop;

/// <summary>
/// A <c>spa_interface</c> implemented here: what the daemon library calls, with the list of whoever listens to it.
/// </summary>
/// <remarks>
/// The library keeps raw pointers into it, so it is freed only after everything that refers to it is destroyed.
/// </remarks>
internal sealed class NativeInterface : IDisposable
{
    // SAFETY: the tables are this object's own memory, freed after the object is withdrawn, and the owner is a
    // handle freed with them.
    private readonly GCHandle _owner;
    private unsafe spa_interface* _interface;

    /// <param name="type">The interface's name, a constant of the assembly: its address is kept.</param>
    /// <param name="version">The version of the interface.</param>
    /// <param name="methodsSize">The size of its table of methods.</param>
    /// <param name="owner">
    /// The object that implements it. It is held weakly: a strong reference would keep every one alive that an application
    /// forgot to dispose.
    /// </param>
    internal NativeInterface(ReadOnlySpan<byte> type, uint version, nuint methodsSize, object owner)
    {
        _owner = GCHandle.Alloc(owner, GCHandleType.Weak);
        unsafe
        {
            Methods = NativeMemory.AllocZeroed(methodsSize);
            Listeners = (spa_hook_list*)NativeMemory.AllocZeroed((nuint)sizeof(spa_hook_list));
            SpaHookList.Init(Listeners);
            _interface = (spa_interface*)NativeMemory.AllocZeroed((nuint)sizeof(spa_interface));
            fixed (byte* name = type)
            {
                _interface->type = (sbyte*)name;
            }

            _interface->version = version;
            _interface->cb.funcs = Methods;
            _interface->cb.data = (void*)GCHandle.ToIntPtr(_owner);
        }
    }

    /// <summary>Gets the interface, the first member of a <c>spa_node</c> and its like.</summary>
    /// <safety>The pointers are valid until this is disposed.</safety>
    internal unsafe spa_interface* Pointer
    {
        get
        {
            unsafe
            {
                return _interface;
            }
        }
    }

    /// <summary>Gets the table of methods, zeroed: a method left out is one the interface does not support.</summary>
    /// <safety>The memory is valid until this is disposed, and has the size it was made with.</safety>
    internal unsafe void* Methods { get; private set; }

    /// <summary>Gets who listens. The library adds and removes its own, one for each synchronous query among them.</summary>
    /// <safety>The list is valid until this is disposed, and changes only on the loop.</safety>
    internal unsafe spa_hook_list* Listeners { get; private set; }

    /// <summary>Finds the object a method is called on, null when it is collected.</summary>
    /// <param name="data">The first argument of the method.</param>
    /// <safety>The data is that of an interface made here, and has not been freed.</safety>
    internal static unsafe T? Owner<T>(void* data)
        where T : class
    {
        unsafe
        {
            return data is null ? null : GCHandle.FromIntPtr((nint)data).Target as T;
        }
    }

    /// <summary>Adds a listener and tells it, and nobody else, what the interface has to say.</summary>
    /// <param name="hook">The listener's hook, whose memory is the listener's.</param>
    /// <param name="events">Its table of events.</param>
    /// <param name="data">Its data.</param>
    /// <param name="describe">Emits the description to <see cref="Listeners"/>.</param>
    /// <safety>The hook, the events and their data stay valid until the listener is removed.</safety>
    internal unsafe void AddListener(spa_hook* hook, void* events, void* data, Action describe)
    {
        unsafe
        {
            spa_hook_list others;
            SpaHookList.Isolate(Listeners, &others, hook, events, data);
            try
            {
                describe();
            }
            finally
            {
                SpaHookList.Join(Listeners, &others);
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        unsafe
        {
            if (_interface is null)
            {
                return;
            }

            NativeMemory.Free(_interface);
            NativeMemory.Free(Methods);
            NativeMemory.Free(Listeners);
            _interface = null;
            Methods = null;
            Listeners = null;
            _owner.Free();
        }
    }
}
