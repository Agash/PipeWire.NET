#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace PipeWire.NET.Media;

/// <summary>
/// The memory of a buffer, with file descriptors and mappings of its own. The stream closes and unmaps its own when it takes
/// a buffer away, which can happen while a frame in it is still being read.
/// </summary>
/// <remarks>
/// Made when a frame in the buffer is first kept and used again for the later ones, so that keeping a frame costs neither a
/// descriptor nor a mapping. The pool counts as one user and every kept frame as another.
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed class BufferMemory
{
    // SAFETY: a block's mapping has the length it was mapped with, stays until the last frame that uses it is
    // gone, and every plane is checked against it.
    private readonly Block[] _blocks;
    private int _users = 1;

    private BufferMemory(Block[] blocks) => _blocks = blocks;

    /// <summary>Duplicates and maps what a buffer has.</summary>
    /// <param name="buffer">The buffer, in the stream's pool.</param>
    /// <returns>The memory, or null when a block has no descriptor and goes with the pool.</returns>
    /// <exception cref="IOException">The process has no descriptors or no room left.</exception>
    /// <safety>
    /// The buffer is one the stream has not removed yet, and the caller is on the loop or holds its lock.
    /// </safety>
    internal static unsafe BufferMemory? Of(spa_buffer* buffer)
    {
        unsafe
        {
            var blocks = new Block[buffer->n_datas];
            try
            {
                for (int i = 0; i < blocks.Length; i++)
                {
                    spa_data* data = &buffer->datas[i];
                    if (data->fd < 0)
                    {
                        if (data->data is null)
                        {
                            continue;
                        }

                        Free(blocks);
                        return null;
                    }

                    blocks[i].Original = (int)data->fd;
                    blocks[i].Descriptor = Descriptors.Duplicate(data->fd);
                    if (data->data is not null)
                    {
                        Map(ref blocks[i], data);
                    }
                }
            }
            catch
            {
                Free(blocks);
                throw;
            }

            return new BufferMemory(blocks);
        }
    }

    /// <summary>One more user.</summary>
    internal void Add() => Interlocked.Increment(ref _users);

    /// <summary>A user is done. The last one closes the descriptors and unmaps the memory.</summary>
    internal void Release()
    {
        if (Interlocked.Decrement(ref _users) == 0)
        {
            Free(_blocks);
        }
    }

    /// <summary>This memory's descriptor for one of the stream's.</summary>
    /// <param name="descriptor">The stream's descriptor.</param>
    /// <returns>The one that stays open.</returns>
    /// <exception cref="ArgumentException">The buffer has no such descriptor.</exception>
    internal int DescriptorFor(int descriptor)
    {
        foreach (Block block in _blocks)
        {
            if (block.Descriptor is { } own && block.Original == descriptor)
            {
                return (int)own.DangerousGetHandle();
            }
        }

        throw new ArgumentException(
            string.Create(
                CultureInfo.InvariantCulture,
                $"The buffer has no descriptor {descriptor}."
            ),
            nameof(descriptor)
        );
    }

    /// <summary>Where a plane is that was read through the stream's mapping.</summary>
    /// <param name="plane">The plane, empty for none.</param>
    /// <param name="stride">Its bytes per row.</param>
    /// <returns>Its place in this memory.</returns>
    /// <exception cref="ArgumentException">The plane is not in the buffer.</exception>
    internal PixelSlice Locate(ReadOnlySpan<byte> plane, int stride)
    {
        if (plane.IsEmpty)
        {
            return default;
        }

        nint at;
        unsafe
        {
            fixed (byte* start = plane)
            {
                at = (nint)start;
            }
        }

        for (int i = 0; i < _blocks.Length; i++)
        {
            nint offset = at - _blocks[i].StreamStart;
            if (_blocks[i].Mapping != 0 && offset >= 0 && offset < (nint)_blocks[i].Length)
            {
                return new PixelSlice(i, (int)offset, plane.Length, stride);
            }
        }

        throw new ArgumentException("The plane is not in the buffer.", nameof(plane));
    }

    /// <summary>The bytes of a plane, valid while there is a user.</summary>
    /// <param name="plane">The place of the plane.</param>
    /// <returns>The bytes.</returns>
    internal ReadOnlySpan<byte> Bytes(PixelSlice plane)
    {
        unsafe
        {
            return new ReadOnlySpan<byte>(
                (byte*)_blocks[plane.Block].Start + plane.Offset,
                plane.Length
            );
        }
    }

    // As PipeWire does it (pw_map_range_init): from the page the offset is in, which it is seldom the start of.
    private static unsafe void Map(ref Block block, spa_data* data)
    {
        const int Read = 1,
            Shared = 1,
            Failed = -1;
        unsafe
        {
            nuint inPage = data->mapoffset % (nuint)Environment.SystemPageSize;
            nuint length = inPage + data->maxsize;
            // ! A mapped block has its descriptor.
            void* mapping = NativeLibc.mmap(
                address: null,
                length,
                Read,
                Shared,
                (int)block.Descriptor!.DangerousGetHandle(),
                (nint)(data->mapoffset - inPage)
            );
            if ((nint)mapping == Failed)
            {
                throw new IOException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"A frame's memory could not be mapped, errno {Marshal.GetLastPInvokeError()}."
                    )
                );
            }

            block.Mapping = (nint)mapping;
            block.MappedLength = length;
            block.Start = (nint)((byte*)mapping + inPage);
            block.StreamStart = (nint)data->data;
            block.Length = data->maxsize;
        }
    }

    private static void Free(Block[] blocks)
    {
        foreach (Block block in blocks)
        {
            unsafe
            {
                if (block.Mapping != 0)
                {
                    _ = NativeLibc.munmap((void*)block.Mapping, block.MappedLength);
                }
            }

            block.Descriptor?.Dispose();
        }
    }

    private struct Block
    {
        internal int Original;
        internal SafeFileHandle? Descriptor;
        internal nint Mapping;
        internal nuint MappedLength;
        internal nint Start;
        internal nint StreamStart;
        internal uint Length;
    }
}
