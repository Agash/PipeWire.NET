#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using PipeWire.NET.Graph;
using PipeWire.NET.Interop;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// The boundaries where a value the daemon or a caller chose reaches something that trusts it.
/// </summary>
/// <remarks>
/// No daemon: each case builds the hostile shape directly, which is the only way to reach most of
/// them. A real daemon does not send an unterminated string or a buffer claiming four billion
/// metadata entries, and that is precisely why those paths are never otherwise exercised.
/// </remarks>
[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class HostileInputTests : PipeWireTestBase
{
    // - Daemon strings -
    [TestMethod]
    public void AStringWithNoTerminator_StopsAtTheCapRatherThanScanningOn()
    {
        // The scan has no other stopping condition, so without the cap it walks off the allocation
        // until a zero byte turns up somewhere in unrelated memory.
        nuint length = DaemonText.MaxBytes + 1024;
        unsafe
        {
            byte* raw = (byte*)NativeMemory.Alloc(length);
            try
            {
                NativeMemory.Fill(raw, length, 0x41); // 'A', no NUL anywhere

                ReadOnlySpan<byte> bytes = DaemonText.Bytes((sbyte*)raw);
                Assert.HasCount(DaemonText.MaxBytes, bytes);

                // ! A missing value fails the test here.
                string text = DaemonText.String((sbyte*)raw)!;
                Assert.AreEqual(DaemonText.MaxBytes, text.Length);
            }
            finally
            {
                NativeMemory.Free(raw);
            }
        }
    }

    [TestMethod]
    public void ATerminatedString_IsReadWholeAndNullIsNull()
    {
        // The other side of the cap, so it cannot pass by truncating everything.
        byte[] utf8 = Encoding.UTF8.GetBytes("alsa_output.pci-0000_00_1f.3.analog-stereo\0");
        unsafe
        {
            fixed (byte* p = utf8)
            {
                Assert.HasCount(utf8.Length - 1, DaemonText.Bytes((sbyte*)p));
                Assert.AreEqual(
                    "alsa_output.pci-0000_00_1f.3.analog-stereo",
                    DaemonText.String((sbyte*)p)
                );
            }

            Assert.IsTrue(DaemonText.Bytes(text: null).IsEmpty);
            Assert.IsNull(DaemonText.String(text: null));
        }
    }

    // - Buffer metadata -
    [TestMethod]
    public void ABufferClaimingMoreMetasThanExist_IsWalkedNoFurtherThanTheCap()
    {
        // n_metas belongs to the pool, not to this library, so walking it is walking a number
        // somebody else chose. The cap bounds how far a wrong one reaches; it cannot make the read
        // correct, because nothing in the struct says how long the array really is.
        //
        // Laid out so the cap is observable: a header sits one past it, and finding it would mean
        // the walk went further than the cap allows.
        const uint Cap = 64;
        const uint Entries = Cap + 1;

        var header = new spa_meta_header { pts = 999 };
        unsafe
        {
            var buffer = new spa_buffer
            {
                n_metas = uint.MaxValue,
                metas = (spa_meta*)NativeMemory.AllocZeroed(Entries, (nuint)sizeof(spa_meta)),
            };

            try
            {
                for (uint i = 0; i < Cap; i++)
                {
                    buffer.metas[i].type = (uint)SpaMetaType.Cursor;
                }

                buffer.metas[Cap].type = (uint)SpaMetaType.Header;
                buffer.metas[Cap].size = (uint)sizeof(spa_meta_header);
                buffer.metas[Cap].data = &header;

                Assert.IsNull(
                    PresentationTime(&buffer),
                    "the walk read past the entry the cap should have stopped it at"
                );
            }
            finally
            {
                NativeMemory.Free(buffer.metas);
            }
        }
    }

    [TestMethod]
    public void AHeaderMetaWithinTheCap_IsStillFound()
    {
        var header = new spa_meta_header { pts = 1234567 };
        unsafe
        {
            var buffer = new spa_buffer
            {
                n_metas = 1,
                metas = (spa_meta*)NativeMemory.AllocZeroed(1, (nuint)sizeof(spa_meta)),
            };

            try
            {
                buffer.metas[0].type = (uint)SpaMetaType.Header;
                buffer.metas[0].size = (uint)sizeof(spa_meta_header);
                buffer.metas[0].data = &header;

                Assert.AreEqual(Ns.Time(1234567), PresentationTime(&buffer));
            }
            finally
            {
                NativeMemory.Free(buffer.metas);
            }
        }
    }

    [TestMethod]
    public void AHeaderMetaShorterThanItsStruct_IsIgnoredRatherThanRead()
    {
        unsafe
        {
            var buffer = new spa_buffer
            {
                n_metas = 1,
                metas = (spa_meta*)NativeMemory.AllocZeroed(1, (nuint)sizeof(spa_meta)),
            };

            try
            {
                byte one = 0;
                buffer.metas[0].type = (uint)SpaMetaType.Header;
                buffer.metas[0].size = 1;
                buffer.metas[0].data = &one;

                Assert.IsNull(PresentationTime(&buffer));
            }
            finally
            {
                NativeMemory.Free(buffer.metas);
            }
        }
    }

    // - Profiler reports -
    [TestMethod]
    public void AWellFormedProfilerReport_ParsesToItsObject()
    {
        var expected = new SpaObject(
            SpaType.ObjectProfiler,
            SpaParamType.Props,
            [new SpaPodProperty(SpaKey.FromRaw(1), SpaPodPropFlags.None, new SpaInt(7))]
        );
        byte[] pod = SpaPod.ToBytes(expected);

        unsafe
        {
            fixed (byte* p = pod)
            {
                System.Collections.Immutable.ImmutableArray<SpaObject> reports =
                    PipeWireProfilerProxy.ParseReport((spa_pod*)p);
                Assert.HasCount(1, reports);
                Assert.AreEqual(expected, reports[0]);
            }
        }
    }

    [TestMethod]
    public void AMalformedProfilerReport_IsRefusedRatherThanSpanned()
    {
        unsafe
        {
            Assert.IsEmpty(PipeWireProfilerProxy.ParseReport(pod: null));

            // An unknown pod type with a buffer-consistent size: well-framed but not a report.
            // The size must fit the buffer it comes in, which the protocol layer guarantees for
            // real traffic: this entry point trusts the message framing and only refuses the
            // content, so a test that lies about the framing would overread by construction.
            byte[] unknown = new byte[16];
            BitConverter.TryWriteBytes(unknown.AsSpan(), 8u);
            BitConverter.TryWriteBytes(unknown.AsSpan(4), 0xDEADBEEFu);
            fixed (byte* u = unknown)
            {
                Assert.IsEmpty(PipeWireProfilerProxy.ParseReport((spa_pod*)u));
            }

            // A size near uint.MaxValue must refuse before spanning: only the header is read.
            byte[] huge = new byte[8];
            BitConverter.TryWriteBytes(huge.AsSpan(), 0xFFFFFF00u);
            BitConverter.TryWriteBytes(huge.AsSpan(4), (uint)SpaType.Object);
            fixed (byte* h = huge)
            {
                Assert.IsEmpty(PipeWireProfilerProxy.ParseReport((spa_pod*)h));
            }

            // Well-formed but not a report.
            byte[] integer = new byte[16];
            BitConverter.TryWriteBytes(integer.AsSpan(), 4u);
            BitConverter.TryWriteBytes(integer.AsSpan(4), (uint)SpaType.Int);
            BitConverter.TryWriteBytes(integer.AsSpan(8), 42);
            fixed (byte* i = integer)
            {
                Assert.IsEmpty(PipeWireProfilerProxy.ParseReport((spa_pod*)i));
            }
        }
    }

    // - Errors -
    [TestMethod]
    public void ADaemonRefusal_IsNotAnInvalidOperationException()
    {
        // Sharing a base with InvalidOperationException means every catch written to contain a
        // local state bug also swallows a permission refusal or a dropped connection, silently and
        // in code that never mentioned PipeWire.
        var e = new PipeWireException("update_permissions", -13);

        Assert.IsNotInstanceOfType<InvalidOperationException>(e);
        Assert.IsInstanceOfType<Exception>(e);
    }

    [TestMethod]
    public void TheCodesTheDaemonReturns_AreNamedInTheMessage()
    {
        // The number is what a caller branches on, but the message is read by a person, and the
        // symbolic name is the half of it that says what went wrong. Every mapped code is named;
        // anything else still reports the number rather than inventing a name for it.
        foreach (
            (int code, string name) in new[]
            {
                (-1, "EPERM"),
                (-2, "ENOENT"),
                (-4, "EINTR"),
                (-5, "EIO"),
                (-9, "EBADF"),
                (-11, "EAGAIN"),
                (-12, "ENOMEM"),
                (-13, "EACCES"),
                (-14, "EFAULT"),
                (-16, "EBUSY"),
                (-17, "EEXIST"),
                (-19, "ENODEV"),
                (-22, "EINVAL"),
                (-24, "EMFILE"),
                (-25, "ENOTTY"),
                (-28, "ENOSPC"),
                (-32, "EPIPE"),
                (-34, "ERANGE"),
                (-38, "ENOSYS"),
                (-39, "ENOTEMPTY"),
                (-71, "EPROTO"),
                (-74, "EBADMSG"),
                (-75, "EOVERFLOW"),
                (-84, "EILSEQ"),
                (-88, "ENOTSOCK"),
                (-90, "EMSGSIZE"),
                (-93, "EPROTONOSUPPORT"),
                (-95, "EOPNOTSUPP"),
                (-98, "EADDRINUSE"),
                (-103, "ECONNABORTED"),
                (-104, "ECONNRESET"),
                (-105, "ENOBUFS"),
                (-107, "ENOTCONN"),
                (-108, "ESHUTDOWN"),
                (-110, "ETIMEDOUT"),
                (-111, "ECONNREFUSED"),
                (-125, "ECANCELED"),
            }
        )
        {
            Assert.Contains(
                name,
                new PipeWireException("op", code).Message,
                string.Create(CultureInfo.InvariantCulture, $"{code} is not named in the message")
            );
        }

        string unmapped = new PipeWireException("op", -9999).Message;
        Assert.Contains("-9999", unmapped);
        Assert.IsFalse(
            unmapped.Contains('(', StringComparison.Ordinal),
            "an unmapped code was given a symbolic name"
        );
    }

    [TestMethod]
    public void TheMessageOnlyShapes_CarryNoCode()
    {
        // The standard exception shapes exist for throw sites with no daemon result to report.
        // Zero then means no code was available, not success.
        var bare = new PipeWireException();
        Assert.AreEqual("unknown", bare.Operation);
        Assert.AreEqual(0, bare.Result);

        var noted = new PipeWireException("custom");
        Assert.AreEqual("custom", noted.Message);
        Assert.AreEqual(0, noted.Result);

        var inner = new PipeWireException("custom", new InvalidOperationException());
        Assert.IsInstanceOfType<InvalidOperationException>(inner.InnerException);
    }

    [TestMethod]
    public void ThrowIfFailed_ThrowsOnlyOnFailure()
    {
        PipeWireException.ThrowIfFailed(0, "op");
        PipeWireException.ThrowIfFailed(3, "op");

        PipeWireException thrown = Assert.ThrowsExactly<PipeWireInteropException>(() =>
            PipeWireException.ThrowIfFailed(-2, "op", 7)
        );
        Assert.AreEqual(-2, thrown.Result);
        Assert.AreEqual("op", thrown.Operation);
        Assert.AreEqual(7u, thrown.ObjectId);
    }

    [TestMethod]
    public void BothRefusalCodes_ReadAsPermissionDenied()
    {
        // EACCES is a permission bit the client does not hold and EPERM is an operation it may not
        // perform at all. A caller asking "was I allowed" wants the same answer for each.
        Assert.IsTrue(new PipeWireException("update_permissions", -13).IsPermissionDenied);
        Assert.IsTrue(new PipeWireException("update_permissions", -1).IsPermissionDenied);

        Assert.IsFalse(new PipeWireException("create", -22).IsPermissionDenied);
        Assert.IsFalse(new PipeWireException("create", -22).IsDisconnected);
        Assert.IsTrue(new PipeWireException("write", -32).IsDisconnected);
    }

    [TestMethod]
    public void ADaemonFailureCarriesItsCode_RatherThanASentence()
    {
        // The code is the part a caller branches on; the message is for a person reading a log.
        var error = new PipeWireException(
            "pw_context_connect",
            -2,
            objectId: null,
            "ensure the daemon is running"
        );

        Assert.AreEqual(-2, error.Result);
        Assert.AreEqual("pw_context_connect", error.Operation);
        Assert.IsTrue(error.Message.Contains("ENOENT", StringComparison.Ordinal));
        Assert.IsTrue(
            error.Message.Contains("ensure the daemon is running", StringComparison.Ordinal)
        );
    }

    // - Interface dispatch -
    [TestMethod]
    public void DispatchAgainstAnObjectWithNoMethods_RefusesRatherThanCrashing()
    {
        // Every dispatch wrapper reads the method table out of the object and must refuse when
        // it is not there. A zeroed stand-in has no table at all, which is the most hostile
        // shape: dereferencing it would be a null call through a function pointer.
        spa_interface fake = default;
        unsafe
        {
            spa_interface* obj = &fake;

            unsafe
            {
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_registry_add_listener(
                        (pw_registry*)obj,
                        listener: null,
                        events: null,
                        data: null
                    )
                );
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_registry_destroy((pw_registry*)obj, 0)
                );
                Assert.AreEqual(-NativeLibc.EOPNOTSUPP, Native.pw_core_sync((pw_core*)obj, 0, 0));
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_core_add_listener(
                        (pw_core*)obj,
                        listener: null,
                        events: null,
                        data: null
                    )
                );
                Assert.IsTrue(
                    Native.pw_registry_bind((pw_registry*)obj, 0, type: null, 0, 0) is null
                );
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_node_add_listener(
                        (pw_node*)obj,
                        listener: null,
                        events: null,
                        data: null
                    )
                );
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_node_enum_params((pw_node*)obj, 0, 0, 0, 0, filter: null)
                );
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_node_set_param((pw_node*)obj, 0, 0, param: null)
                );
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_node_subscribe_params((pw_node*)obj, ids: null, 0)
                );
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_device_add_listener(
                        (pw_device*)obj,
                        listener: null,
                        events: null,
                        data: null
                    )
                );
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_device_enum_params((pw_device*)obj, 0, 0, 0, 0, filter: null)
                );
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_device_set_param((pw_device*)obj, 0, 0, param: null)
                );
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_device_subscribe_params((pw_device*)obj, ids: null, 0)
                );
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_port_add_listener(
                        (pw_port*)obj,
                        listener: null,
                        events: null,
                        data: null
                    )
                );
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_port_enum_params((pw_port*)obj, 0, 0, 0, 0, filter: null)
                );
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_port_subscribe_params((pw_port*)obj, ids: null, 0)
                );
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_link_add_listener(
                        (pw_link*)obj,
                        listener: null,
                        events: null,
                        data: null
                    )
                );
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_client_update_permissions((pw_client*)obj, 0, permissions: null)
                );
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_client_get_permissions((pw_client*)obj, 0, 0)
                );
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_client_update_properties((pw_client*)obj, props: null)
                );
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_profiler_add_listener(
                        (pw_profiler*)obj,
                        listener: null,
                        events: null,
                        data: null
                    )
                );
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_security_context_create((pw_security_context*)obj, 0, 0, props: null)
                );
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_metadata_add_listener(
                        (pw_metadata*)obj,
                        listener: null,
                        events: null,
                        data: null
                    )
                );
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_metadata_set_property(
                        (pw_metadata*)obj,
                        0,
                        key: null,
                        type: null,
                        value: null
                    )
                );
                Assert.AreEqual(
                    -NativeLibc.EOPNOTSUPP,
                    Native.pw_metadata_clear((pw_metadata*)obj)
                );

                Assert.IsTrue(Native.pw_core_get_registry((pw_core*)obj, 0, 0) is null);
                Assert.IsTrue(
                    Native.pw_core_create_object(
                        (pw_core*)obj,
                        factory_name: null,
                        type: null,
                        0,
                        props: null,
                        0
                    )
                        is null
                );

                // Detaching nothing detaches nothing.
                SpaHookList.Remove(hook: null);
            }
        }
    }

    private static unsafe TimeSpan? PresentationTime(spa_buffer* content)
    {
        unsafe
        {
            var buffer = new pw_buffer { buffer = content };
            return BufferMetadata.TimingOf(&buffer, default).PresentationTime;
        }
    }
}
