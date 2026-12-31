#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PipeWire.NET.Media;

/// <summary>
/// A buffer of an output's pool in memory the stream made itself, for a consumer that cannot take a shared one. It is a
/// memfd, mapped here and by the consumer.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class MemoryOutputBuffer : IOutputBuffer
{
    // SAFETY: the mapping has the size it was made with, and goes when the stream has removed the buffer.
    private readonly int _descriptor;
    private readonly uint _size;
    private nint _address;

    private MemoryOutputBuffer(int descriptor, nint address, uint size)
    {
        _descriptor = descriptor;
        _address = address;
        _size = size;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        nint address = Interlocked.Exchange(ref _address, 0);
        if (address == 0)
        {
            return;
        }

        unsafe
        {
            _ = NativeLibc.munmap((void*)address, _size);
            _ = NativeLibc.close(_descriptor);
        }
    }

    /// <summary>Makes the memory.</summary>
    /// <param name="size">How much, in whole pages.</param>
    /// <param name="error">The errno when there is none.</param>
    /// <returns>The buffer, or null.</returns>
    internal static MemoryOutputBuffer? Create(uint size, out int error)
    {
        const uint CloseOnExec = 1;
        const int ReadWrite = 3,
            Shared = 1,
            Failed = -1;
        error = 0;
        unsafe
        {
            int descriptor = NativeLibc.memfd_create("pipewire-net-video", CloseOnExec);
            nint address = Failed;
            if (descriptor >= 0 && NativeLibc.ftruncate(descriptor, size) == 0)
            {
                address = (nint)
                    NativeLibc.mmap(address: null, size, ReadWrite, Shared, descriptor, 0);
            }

            if (address != Failed)
            {
                return new MemoryOutputBuffer(descriptor, address, size);
            }

            error = Marshal.GetLastPInvokeError();
            if (descriptor >= 0)
            {
                _ = NativeLibc.close(descriptor);
            }

            return null;
        }
    }

    /// <summary>Describes the memory to the consumer.</summary>
    /// <param name="buffer">The native buffer, with one block at least.</param>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal unsafe void Attach(spa_buffer* buffer)
    {
        unsafe
        {
            spa_data* data = &buffer->datas[0];
            data->type = (uint)SpaDataType.MemFd;
            data->flags = (uint)(SpaDataFlags.Readable | SpaDataFlags.Writable);
            data->fd = _descriptor;
            data->mapoffset = 0;
            data->maxsize = _size;
            data->data = (void*)_address;
        }
    }
}
