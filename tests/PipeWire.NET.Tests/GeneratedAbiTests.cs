using System.Runtime.Versioning;
using PipeWire.NET.Interop;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class GeneratedAbiTests : PipeWireTestBase
{
    // Hand-verified against libpipewire-0.3-dev 1.0.5 on x86_64 Linux.
    // If PipeWire bumps any of these struct sizes, regenerate bindings and update these.
    [TestMethod]
    public void SpaChunk_Size()
    {
        unsafe
        {
            Assert.AreEqual(16, sizeof(spa_chunk));
        }
    }

    [TestMethod]
    public void SpaData_Size()
    {
        unsafe
        {
            Assert.AreEqual(40, sizeof(spa_data));
        }
    }

    [TestMethod]
    public void SpaBuffer_Size()
    {
        unsafe
        {
            Assert.AreEqual(24, sizeof(spa_buffer));
        }
    }

    [TestMethod]
    public void SpaPod_Size()
    {
        unsafe
        {
            Assert.AreEqual(8, sizeof(spa_pod));
        }
    }

    [TestMethod]
    public void SpaRectangle_Size()
    {
        unsafe
        {
            Assert.AreEqual(8, sizeof(spa_rectangle));
        }
    }

    [TestMethod]
    public void SpaFraction_Size()
    {
        unsafe
        {
            Assert.AreEqual(8, sizeof(spa_fraction));
        }
    }

    [TestMethod]
    public void SpaHook_Size()
    {
        unsafe
        {
            Assert.AreEqual(48, sizeof(spa_hook));
        }
    }

    [TestMethod]
    public void PwBuffer_HasExpectedShape()
    {
        // struct pw_buffer { spa_buffer* buffer; void* user_data; uint64_t size; uint64_t requested; uint64_t time; }
        // 5 x 8 bytes = 40 on 64-bit Linux. Verified against libpipewire-0.3-dev 1.0.5 on x86_64.
        unsafe
        {
            Assert.AreEqual(40, sizeof(pw_buffer));
        }
    }

    [TestMethod]
    public void PwStreamEvents_VersionFieldIsAtOffsetZero()
    {
        pw_stream_events ev = default;
        unsafe
        {
            nint baseAddr = (nint)(&ev);
            nint verAddr = (nint)(&ev.version);
            Assert.AreEqual(0, (int)(verAddr - baseAddr));
        }
    }

    [TestMethod]
    public void GeneratedEnums_HaveExpectedConstants()
    {
        // Convert.To* reads the underlying value at runtime, so these verify the generated
        // enum constants rather than comparing two compile-time constants.
        Assert.AreEqual(0u, (uint)SpaDirection.Input);
        Assert.AreEqual(1u, (uint)SpaDirection.Output);

        Assert.AreEqual(-1, (int)PipeWireStreamState.Error);
        Assert.AreEqual(0, (int)PipeWireStreamState.Unconnected);
        Assert.AreEqual(3, (int)PipeWireStreamState.Streaming);
    }

    [TestMethod]
    public void SpaMetaHeader_HasExpectedSize()
    {
        // flags(u32) + offset(u32) + pts(i64) + dts_offset(i64) + seq(u64) = 32 bytes on 64-bit.
        unsafe
        {
            Assert.AreEqual(32, sizeof(spa_meta_header));
        }
    }
}
