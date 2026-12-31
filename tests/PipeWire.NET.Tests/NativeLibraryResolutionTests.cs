using System.Runtime.InteropServices;
using PipeWire.NET.Graph;
using PipeWire.NET.Interop;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

[TestClass]
// These P/Invoke into libpipewire, so they can only run on Linux. SupportedOSPlatform is a
// compile-time hint and does not stop the runner, so state the runtime condition too.
[OSCondition(OperatingSystems.Linux)]
public sealed class NativeLibraryResolutionTests : PipeWireTestBase
{
    [TestMethod]
    [TestCategory("Integration")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void PwInit_DoesNotThrow_OnLinux()
    {
        // Pure library-load smoke test. Does not require the PipeWire daemon.
        // Verifies the [LibraryImport] resolver + DllImport call chain works end-to-end.
        unsafe
        {
            Native.pw_init(argc: null, argv: null);
        }

        unsafe
        {
            Native.pw_deinit();
        }
    }

    [TestMethod]
    [TestCategory("Integration")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void PwMainLoop_CanCreateAndDestroy()
    {
        unsafe
        {
            Native.pw_init(argc: null, argv: null);
            try
            {
                pw_main_loop* loop = Native.pw_main_loop_new(props: null);
                Assert.IsTrue(loop is not null);
                Native.pw_main_loop_destroy(loop);
            }
            finally
            {
                Native.pw_deinit();
            }
        }
    }

    [TestMethod]
    [TestCategory("Integration")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void PwProperties_RoundtripsKeyValue()
    {
        unsafe
        {
            Native.pw_init(argc: null, argv: null);
            try
            {
                ReadOnlySpan<byte> kv = "media.role=Camera\0"u8;
                pw_properties* props;
                fixed (byte* p = kv)
                {
                    props = Native.pw_properties_new_string((sbyte*)p);
                }

                Assert.IsTrue(props is not null);

                ReadOnlySpan<byte> key = "media.role\0"u8;
                sbyte* val;
                fixed (byte* k = key)
                {
                    val = Native.pw_properties_get(props, (sbyte*)k);
                }

                string? gotValue = val is null ? null : Marshal.PtrToStringUTF8((nint)val);
                Assert.AreEqual("Camera", gotValue);

                Native.pw_properties_free(props);
            }
            finally
            {
                Native.pw_deinit();
            }
        }
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task PipeWireContext_ConnectsToRunningDaemon()
    {
        await using var ctx = new PipeWireContext();
        await ctx.StartAsync(TestContext.CancellationToken);
        Assert.IsNotNull(ctx);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task AudioOutputToCapture_DeliversFrames_EndToEnd()
    {
        // Full round-trip against a live daemon using only this library: publish a
        // virtual audio source, capture it back, and assert real buffers flow with
        // negotiated format. Exercises pw_stream_new/connect, format negotiation,
        // the process callback, and buffer dequeue/queue on both directions.
        //
        // The output is targeted at a virtual sink this test owns, not autoconnected: a
        // session-manager default route needs a coherent session, and this test is about the
        // streams, not about WirePlumber policy. The capture binds the source by name, which
        // is equally explicit.
        await using var ctx = new PipeWireContext();
        await ctx.StartAsync(TestContext.CancellationToken);
        await using var registry = new PipeWireRegistry(ctx);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30), TimeProvider.System);
        await registry.ReadyAsync(cts.Token);
        PipeWireNode sink = await registry.CreateVirtualSinkAsync(
            "RoundTripSink",
            new() { Name = "pwnet_roundtrip_sink" },
            cts.Token
        );

        const int SampleRateHz = 48000,
            ChannelCount = 2;
        await using var output = new PipeWireAudioOutput(
            ctx,
            "PipeWire.NET.Test.Source",
            sampleRate: SampleRateHz,
            channels: ChannelCount,
            format: AudioSampleFormat.F32Le
        );

        int produced = 0;
        output.FillSamples = buffer =>
        {
            buffer.Samples.Clear(); // silence is fine; we only assert flow
            Interlocked.Increment(ref produced);
            return buffer.Samples.Length;
        };
        // ! Filtered or set above.
        output.Connect(
            PipeWireTarget.Named(sink.Name!),
            new() { AutoConnect = false },
            TestContext.CancellationToken
        );

        // AudioFrame is a ref struct and can't be a TResult - capture scalar facts.
        var captured = new TaskCompletionSource<(int Rate, int Channels)>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var capture = new PipeWireAudioCapture(ctx, "PipeWire.NET.Test.Sink");
        capture.FrameReady += (_, frame) =>
            captured.TrySetResult((frame.SampleRate, frame.Channels));
        capture.Connect(
            PipeWireTarget.Named("PipeWire.NET.Test.Source"),
            new()
            {
                SampleRate = SampleRateHz,
                Channels = ChannelCount,
                Format = AudioSampleFormat.F32Le,
            },
            TestContext.CancellationToken
        );

        (int rate, int channels) = await captured.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            TimeProvider.System,
            TestContext.CancellationToken
        );

        Assert.IsGreaterThan(0, produced, "output stream should have been pulled for samples");
        Assert.AreEqual(ChannelCount, channels);
        Assert.AreEqual(SampleRateHz, rate);

        // Both streams are flowing here, so the streaming wait returns at once and the
        // control lookup goes through on a live stream (an unknown id reports nothing).
        using var live = new CancellationTokenSource(TimeSpan.FromSeconds(5), TimeProvider.System);
        await output.WaitForStreamingAsync(live.Token);
        await capture.WaitForStreamingAsync(live.Token);
        Assert.IsNull(output.GetControl(SpaKey.FromRaw(0x7FFF_FFFF)));
        Assert.IsNull(capture.GetControl(SpaKey.FromRaw(0x7FFF_FFFF)));

        // A control write is fire-and-forget at the protocol level: the daemon applies or
        // drops it, and either way the call itself must go through on a live stream.
        output.SetControl(SpaProp.Volume, [0.5f], TestContext.CancellationToken);
        capture.SetControl(SpaProp.Volume, [0.5f, 0.25f], TestContext.CancellationToken);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task VideoOutputToCapture_DeliversFrames_EndToEnd()
    {
        // Video round-trip with BYTE-EXACT content verification. The producer fills every
        // pixel with a sentinel marker; the consumer must receive those exact bytes.
        // BGRA->BGRA at identical size links with no format converter, so the daemon
        // passes the buffer through unchanged - proving real pixel data crosses the graph,
        // not merely that "a buffer of the right shape arrived".
        const byte Marker = 0xAB;
        const int FrameWidth = 320,
            FrameHeight = 240;

        await using var ctx = new PipeWireContext();
        await ctx.StartAsync(TestContext.CancellationToken);
        await using var registry = new PipeWireRegistry(ctx);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30), TimeProvider.System);
        await registry.ReadyAsync(cts.Token);
        PipeWireNode sink = await registry.CreateVirtualSinkAsync(
            "RoundTripVideoSink",
            new() { Name = "pwnet_roundtrip_vsink" },
            cts.Token
        );

        await using var output = new PipeWireVideoOutput(
            ctx,
            "PipeWire.NET.Test.VideoSource",
            width: FrameWidth,
            height: FrameHeight,
            formats: [PixelFormat.Bgra],
            frameRate: 30
        );

        int produced = 0;
        output.FillFrame = buffer =>
        {
            buffer.Pixels.Fill(Marker); // known pattern, not zeros
            Interlocked.Increment(ref produced);
            return true;
        };
        // ! Filtered or set above.
        output.Connect(
            PipeWireTarget.Named(sink.Name!),
            new() { AutoConnect = false },
            TestContext.CancellationToken
        );

        // Copy enough captured bytes out of the ref-struct frame to verify content.
        var captured = new TaskCompletionSource<(
            int W,
            int H,
            PixelFormat Fmt,
            PipeWireBufferType Buf,
            byte[] Head
        )>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var capture = new PipeWireVideoCapture(ctx, "PipeWire.NET.Test.VideoSink");
        capture.FrameReady += (_, frame) =>
        {
            // Ignore the initial empty/black frames some negotiations emit; wait for real data.
            if (frame.Pixels.Length < 256)
            {
                return;
            }

            byte[] head = frame.Pixels[..256].ToArray();
            captured.TrySetResult(
                (frame.Width, frame.Height, frame.Format, frame.BufferType, head)
            );
        };
        capture.Connect(
            PipeWireTarget.Named("PipeWire.NET.Test.VideoSource"),
            new() { PreferredFormats = [PixelFormat.Bgra] },
            TestContext.CancellationToken
        );

        (int width, int height, PixelFormat format, PipeWireBufferType buffer, byte[] head) =
            await captured.Task.WaitAsync(
                TimeSpan.FromSeconds(5),
                TimeProvider.System,
                TestContext.CancellationToken
            );

        Assert.IsGreaterThan(0, produced, "output stream should have been pulled for frames");
        Assert.AreEqual(FrameWidth, width);
        Assert.AreEqual(FrameHeight, height);
        Assert.AreEqual(PixelFormat.Bgra, format);
        Assert.AreNotEqual(PipeWireBufferType.Unknown, buffer);

        foreach (byte b in head)
        {
            Assert.AreEqual(
                Marker,
                b,
                "captured pixel data must match the produced marker byte-for-byte"
            );
        }

        // Both streams are flowing here, so the streaming wait returns at once and the
        // control lookup goes through on a live stream (an unknown id reports nothing).
        using var live = new CancellationTokenSource(TimeSpan.FromSeconds(5), TimeProvider.System);
        await output.WaitForStreamingAsync(live.Token);
        await capture.WaitForStreamingAsync(live.Token);
        Assert.IsNull(output.GetControl(SpaKey.FromRaw(0x7FFF_FFFF)));
        Assert.IsNull(capture.GetControl(SpaKey.FromRaw(0x7FFF_FFFF)));

        // A control write is fire-and-forget at the protocol level: the daemon applies or
        // drops it, and either way the call itself must go through on a live stream.
        output.SetControl(SpaProp.Volume, [0.5f], TestContext.CancellationToken);
        capture.SetControl(SpaProp.Volume, [0.5f, 0.25f], TestContext.CancellationToken);

        // A stream no daemon told about controls reports none rather than failing, and an empty
        // control write is refused before anything reaches the daemon. Waiting for the streaming
        // state is deliberately not asserted here: WirePlumber may error the output after frames
        // flowed (a stale "no target" arriving late), and that error is the daemon's business.
        Assert.IsEmpty(output.Controls);

        // Empty is a caller mistake, refused before anything reaches the daemon.
        Assert.ThrowsExactly<ArgumentException>(() =>
            output.SetControl(SpaProp.Volume, [], TestContext.CancellationToken)
        );
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task VideoRoundTrip_PreservesAlphaChannel()
    {
        // Write a per-channel BGRA pattern with a NON-opaque alpha
        // and assert all four channels - alpha included - arrive byte-exact. Proves the alpha
        // channel is carried through the graph, not silently dropped to opaque.
        // BGRA byte order in memory is B,G,R,A.
        byte[] pixel = [0x11, 0x22, 0x33, 0x80]; // B,G,R,A=0x80 (semi-transparent)
        const int Width = 64,
            Height = 64;

        await using var ctx = new PipeWireContext();
        await ctx.StartAsync(TestContext.CancellationToken);

        await using var output = new PipeWireVideoOutput(
            ctx,
            "PipeWire.NET.Test.AlphaSource",
            width: Width,
            height: Height,
            formats: [PixelFormat.Bgra],
            frameRate: 30
        );
        output.FillFrame = buffer =>
        {
            for (int i = 0; i + 4 <= buffer.Pixels.Length; i += 4)
            {
                buffer.Pixels[i + 0] = pixel[0];
                buffer.Pixels[i + 1] = pixel[1];
                buffer.Pixels[i + 2] = pixel[2];
                buffer.Pixels[i + 3] = pixel[3];
            }

            return true;
        };
        output.Connect(cancellationToken: TestContext.CancellationToken);

        var captured = new TaskCompletionSource<byte[]>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var capture = new PipeWireVideoCapture(ctx, "PipeWire.NET.Test.AlphaSink");
        capture.FrameReady += (_, frame) =>
        {
            if (frame.Pixels.Length < 4)
            {
                return;
            }

            captured.TrySetResult(frame.Pixels[..4].ToArray());
        };
        capture.Connect(
            PipeWireTarget.Named("PipeWire.NET.Test.AlphaSource"),
            new() { PreferredFormats = [PixelFormat.Bgra] },
            TestContext.CancellationToken
        );

        byte[] firstPixel = await captured.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            TimeProvider.System,
            TestContext.CancellationToken
        );

        Assert.AreSequenceEqual(
            pixel,
            firstPixel,
            "BGRA pixel including the 0x80 alpha byte must survive the round-trip"
        );
        Assert.AreEqual(0x80, firstPixel[3], "alpha channel must be preserved (not forced opaque)");
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task DisposingAStreamFromItsOwnCallback_IsRefused()
    {
        // The callback's frame is still on the stack: destroying the stream underneath it would
        // requeue a buffer onto freed memory once the handler returns.
        const int Rate = 48000,
            ChannelCount = 2;
        await using var ctx = new PipeWireContext();
        await ctx.StartAsync(TestContext.CancellationToken);

        await using var output = new PipeWireAudioOutput(
            ctx,
            "PipeWire.NET.Test.Suicidal",
            sampleRate: Rate,
            channels: ChannelCount,
            format: AudioSampleFormat.F32Le
        );

        var refused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        output.FillSamples = buffer =>
        {
            try
            {
                // Not awaited: the guard refuses synchronously, before any teardown starts, so
                // there is nothing to wait for when the rule holds.
                _ = output.DisposeAsync().AsTask();
            }
            catch (InvalidOperationException)
            {
                refused.TrySetResult();
            }

            buffer.Samples.Clear();
            return buffer.Samples.Length;
        };
        output.Connect(cancellationToken: TestContext.CancellationToken);

        var flowed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var capture = new PipeWireAudioCapture(ctx, "PipeWire.NET.Test.SuicidalSink");
        capture.FrameReady += (_, _) => flowed.TrySetResult();
        capture.Connect(
            PipeWireTarget.Named("PipeWire.NET.Test.Suicidal"),
            new()
            {
                SampleRate = Rate,
                Channels = ChannelCount,
                Format = AudioSampleFormat.F32Le,
            },
            TestContext.CancellationToken
        );

        await refused.Task.WaitAsync(
            TimeSpan.FromSeconds(10),
            TimeProvider.System,
            TestContext.CancellationToken
        );
        await flowed.Task.WaitAsync(
            TimeSpan.FromSeconds(10),
            TimeProvider.System,
            TestContext.CancellationToken
        );
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task AThrowingStateChangedHandler_DoesNotStopTheStream()
    {
        // State transitions are reported, not load-bearing: a subscriber that throws is logged
        // and the stream keeps flowing.
        const int Rate = 48000,
            ChannelCount = 2;
        await using var ctx = new PipeWireContext();
        await ctx.StartAsync(TestContext.CancellationToken);

        await using var output = new PipeWireAudioOutput(
            ctx,
            "PipeWire.NET.Test.StateThrow",
            sampleRate: Rate,
            channels: ChannelCount,
            format: AudioSampleFormat.F32Le
        );
        output.FillSamples = buffer =>
        {
            buffer.Samples.Clear();
            return buffer.Samples.Length;
        };
        output.StateChanged += (_, _) => throw new InvalidOperationException("deliberate");
        output.Connect(cancellationToken: TestContext.CancellationToken);

        var flowed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var capture = new PipeWireAudioCapture(ctx, "PipeWire.NET.Test.StateThrowSink");
        capture.FrameReady += (_, _) => flowed.TrySetResult();
        capture.Connect(
            PipeWireTarget.Named("PipeWire.NET.Test.StateThrow"),
            new()
            {
                SampleRate = Rate,
                Channels = ChannelCount,
                Format = AudioSampleFormat.F32Le,
            },
            TestContext.CancellationToken
        );

        await flowed.Task.WaitAsync(
            TimeSpan.FromSeconds(10),
            TimeProvider.System,
            TestContext.CancellationToken
        );
    }
}
