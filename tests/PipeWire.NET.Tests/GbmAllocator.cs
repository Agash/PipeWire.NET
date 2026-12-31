#pragma warning disable SA1300 // The C functions keep their own names.
#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace PipeWire.NET.Tests;

/// <summary>
/// Minimal libgbm allocator: opens the render node and hands out LINEAR-modifier BGRA buffers exported
/// as dmabuf fds. Just enough to back a PipeWire dmabuf producer in-process - not a general GBM wrapper.
/// </summary>
/// <remarks>
/// The allocator owns what it hands out. A buffer object belongs to its device, and destroying one
/// after the device is gone is a use-after-free inside libgbm - which is how a test that disposed the
/// allocator before its buffers took the whole test host down with SIGSEGV. So disposing the allocator
/// first destroys every buffer still alive, a buffer disposed later does nothing, and the order a test
/// disposes them in cannot matter.
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed class GbmAllocator : IDisposable
{
    public const ulong LinearModifier = 0; // DRM_FORMAT_MOD_LINEAR

    /// <summary>The first render node, which the tests that need any GPU use.</summary>
    public const string RenderNode = "/dev/dri/renderD128";

    private const uint GbmFormatArgb8888 = 0x34325241; // fourcc('A','R','2','4') == BGRA byte order (LE)

    private readonly SafeFileHandle _node;
    private readonly GbmDevice _device;
    private readonly List<Buffer> _live = [];
    private readonly Lock _gate = new();
    private bool _disposed;

    private GbmAllocator(string renderNode)
    {
        unsafe
        {
            _node = File.OpenHandle(
                renderNode,
                access: FileAccess.ReadWrite,
                share: FileShare.ReadWrite
            );
            _device = new GbmDevice(gbm_create_device((int)_node.DangerousGetHandle()));
            if (_device.IsInvalid)
            {
                _node.Dispose();
                throw new InvalidOperationException("gbm_create_device failed");
            }
        }
    }

    /// <summary>Opens the machine's first render node, or skips the test where there is none.</summary>
    /// <returns>The allocator.</returns>
    /// <exception cref="AssertInconclusiveException">There is no GPU, or its buffers cannot be allocated.</exception>
    public static GbmAllocator OpenOrSkip() => OpenOrSkip(RenderNode);

    /// <summary>Opens a render node, or skips the test where it cannot be used.</summary>
    /// <param name="renderNode">The device file.</param>
    /// <returns>The allocator.</returns>
    /// <exception cref="AssertInconclusiveException">There is no such node, or its buffers cannot be allocated.</exception>
    public static GbmAllocator OpenOrSkip(string renderNode)
    {
        if (!File.Exists(renderNode))
        {
            throw new AssertInconclusiveException($"There is no render node {renderNode}.");
        }

        try
        {
            return new GbmAllocator(renderNode);
        }
        catch (Exception exception)
            when (exception
                    is InvalidOperationException
                        or IOException
                        or UnauthorizedAccessException
                        or DllNotFoundException
            )
        {
            throw new AssertInconclusiveException(
                $"The GPU cannot allocate buffers here: {exception.Message}",
                exception
            );
        }
    }

    public Buffer CreateBgra(int width, int height)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            ulong mod = LinearModifier;
            unsafe
            {
                nint bo = gbm_bo_create_with_modifiers(
                    _device.DangerousGetHandle(),
                    (uint)width,
                    (uint)height,
                    GbmFormatArgb8888,
                    ref mod,
                    1
                );
                if (bo == nint.Zero)
                {
                    throw new InvalidOperationException(
                        "gbm_bo_create_with_modifiers failed (LINEAR BGRA)"
                    );
                }

                int fd = gbm_bo_get_fd(bo);
                uint stride = gbm_bo_get_stride(bo);
                uint offset = gbm_bo_get_offset(bo, 0);
                var buffer = new Buffer(this, bo, fd, offset, (int)stride, stride * (uint)height);
                _live.Add(buffer);
                return buffer;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            // Buffers before the device they were allocated from.
            foreach (Buffer b in _live.ToArray())
            {
                b.Release();
            }

            _live.Clear();

            _device.Dispose();

            _node.Dispose();
            _disposed = true;
        }
    }

    [DllImport("libc")]
    private static extern unsafe int close(int fd);

    [DllImport("libgbm.so.1")]
    private static extern unsafe nint gbm_create_device(int fd);

    [DllImport("libgbm.so.1")]
    private static extern unsafe void gbm_device_destroy(nint dev);

    [DllImport("libgbm.so.1")]
    private static extern unsafe nint gbm_bo_create_with_modifiers(
        nint dev,
        uint w,
        uint h,
        uint format,
        ref ulong modifiers,
        uint count
    );

    [DllImport("libgbm.so.1")]
    private static extern unsafe int gbm_bo_get_fd(nint bo);

    [DllImport("libgbm.so.1")]
    private static extern unsafe uint gbm_bo_get_stride(nint bo);

    [DllImport("libgbm.so.1")]
    private static extern unsafe uint gbm_bo_get_offset(nint bo, int plane);

    [DllImport("libgbm.so.1")]
    private static extern unsafe void gbm_bo_destroy(nint bo);

    public sealed class Buffer : IDisposable
    {
        private readonly GbmAllocator _owner;
        private nint _bo;
        private int _fd;

        internal Buffer(GbmAllocator owner, nint bo, int fd, uint offset, int stride, uint size)
        {
            _owner = owner;
            _bo = bo;
            _fd = fd;
            Fd = fd;
            Offset = offset;
            Stride = stride;
            Size = size;
        }

        public long Fd { get; }
        public uint Offset { get; }
        public int Stride { get; }
        public uint Size { get; }

        public void Dispose()
        {
            lock (_owner._gate)
            {
                // Already released with its allocator, or disposed twice: nothing left to free.
                if (_bo == nint.Zero)
                {
                    return;
                }

                Release();
                _owner._live.Remove(this);
            }
        }

        /// <summary>Frees the descriptor and the buffer object. Called with the allocator's gate held.</summary>
        internal void Release()
        {
            unsafe
            {
                if (_fd >= 0)
                {
                    _ = close(_fd);
                }

                if (_bo != nint.Zero)
                {
                    gbm_bo_destroy(_bo);
                }
            }

            _fd = -1;
            _bo = nint.Zero;
        }
    }

    private sealed class GbmDevice : SafeHandleZeroOrMinusOneIsInvalid
    {
        /// <param name="device">What <c>gbm_create_device</c> returned.</param>
        internal GbmDevice(nint device)
            : base(ownsHandle: true) => SetHandle(device);

        protected override bool ReleaseHandle()
        {
            unsafe
            {
                gbm_device_destroy(handle);
            }

            return true;
        }
    }
}
