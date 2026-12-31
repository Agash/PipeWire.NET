using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Media;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class StreamGuardTests : PipeWireTestBase
{
    // Every guard on the stream wrappers answers from local state: none of these reach the
    // daemon, so all of them are checked against streams that were never connected.
    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task AnUnconnectedVideoCapture_RefusesWorkWithClearErrors()
    {
        await using var ctx = new PipeWireContext();
        await ctx.StartAsync(TestContext.CancellationToken);

        await using var capture = new PipeWireVideoCapture(ctx, "PipeWire.NET.Test.GuardVideo");
        Assert.IsNull(capture.NodeId);
        Assert.AreEqual(DrmFormatModifier.Invalid, capture.NegotiatedModifier);
        Assert.IsEmpty(capture.Controls);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10), TimeProvider.System);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            capture.WaitForStreamingAsync(cts.Token)
        );
        Assert.ThrowsExactly<ArgumentException>(() =>
            capture.SetControl(SpaProp.Volume, [], TestContext.CancellationToken)
        );
        // ! Refusing null is what is tested.
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            capture.Connect(
                PipeWireTarget.Node(null!),
                cancellationToken: TestContext.CancellationToken
            )
        );
        Assert.ThrowsExactly<ArgumentException>(() =>
            capture.Connect(
                options: new() { Modifiers = [1] },
                cancellationToken: TestContext.CancellationToken
            )
        );

        // The source overload forwards to the id overload once the null check passes. It starts
        // a real negotiation, so the node it targets is torn down again immediately after.
        await using var registry = new PipeWireRegistry(ctx);
        await registry.ReadyAsync(cts.Token);
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "GuardSrc",
            new() { Name = "pwnet_guard_src" },
            cts.Token
        );
        await using PipeWireNodeProxy nodeControl = await registry.BindAsync(node, cts.Token);
        Assert.HasCount(2, await nodeControl.GetChannelMapAsync(cts.Token));
        await registry.DestroyAsync(node.Id, cts.Token);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task AnUnconnectedAudioCapture_RefusesWorkWithClearErrors()
    {
        await using var ctx = new PipeWireContext();
        await ctx.StartAsync(TestContext.CancellationToken);

        await using var capture = new PipeWireAudioCapture(ctx, "PipeWire.NET.Test.GuardAudio");
        Assert.IsNull(capture.NodeId);
        Assert.IsEmpty(capture.Controls);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10), TimeProvider.System);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            capture.WaitForStreamingAsync(cts.Token)
        );
        Assert.ThrowsExactly<ArgumentException>(() =>
            capture.SetControl(SpaProp.Volume, [], TestContext.CancellationToken)
        );
        // ! Refusing null is what is tested.
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            capture.Connect(
                PipeWireTarget.Node(null!),
                cancellationToken: TestContext.CancellationToken
            )
        );
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            capture.Connect(
                options: new()
                {
                    SampleRate = 0,
                    Channels = 2,
                    Format = AudioSampleFormat.F32Le,
                },
                cancellationToken: TestContext.CancellationToken
            )
        );

        await using var registry = new PipeWireRegistry(ctx);
        await registry.ReadyAsync(cts.Token);
        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "GuardAudioSrc",
            new() { Name = "pwnet_guard_asrc" },
            cts.Token
        );
        await using PipeWireNodeProxy nodeControl = await registry.BindAsync(node, cts.Token);
        Assert.HasCount(2, await nodeControl.GetChannelMapAsync(cts.Token));
        await registry.DestroyAsync(node.Id, cts.Token);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task AnUnconnectedVideoOutput_RefusesWorkWithClearErrors()
    {
        await using var ctx = new PipeWireContext();
        await ctx.StartAsync(TestContext.CancellationToken);

        await using var output = new PipeWireVideoOutput(
            ctx,
            "PipeWire.NET.Test.GuardVideoOut",
            width: 320,
            height: 240,
            formats: [PixelFormat.Bgra],
            frameRate: 30
        );
        Assert.IsEmpty(output.Controls);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10), TimeProvider.System);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            output.WaitForStreamingAsync(cts.Token)
        );
        Assert.ThrowsExactly<ArgumentException>(() =>
            output.SetControl(SpaProp.Volume, [], TestContext.CancellationToken)
        );
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task AnUnconnectedAudioOutput_RefusesWorkWithClearErrors()
    {
        await using var ctx = new PipeWireContext();
        await ctx.StartAsync(TestContext.CancellationToken);

        await using var output = new PipeWireAudioOutput(
            ctx,
            "PipeWire.NET.Test.GuardAudioOut",
            sampleRate: 48000,
            channels: 2,
            format: AudioSampleFormat.F32Le
        );
        Assert.IsEmpty(output.Controls);
        Assert.IsNull(output.GetControl(SpaProp.Volume));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10), TimeProvider.System);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            output.WaitForStreamingAsync(cts.Token)
        );
        Assert.ThrowsExactly<ArgumentException>(() =>
            output.SetControl(SpaProp.Volume, [], TestContext.CancellationToken)
        );
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task ConnectingOnADisposedContext_IsRefusedAndLeavesNothingBehind()
    {
        // A connect whose loop is already gone must refuse rather than half-construct: the
        // failure path disposes the core before assigning it, so the object reports itself
        // unconnected and nothing leaks on either side.
        await using var ctx = new PipeWireContext();
        await ctx.StartAsync(TestContext.CancellationToken);
        await ctx.DisposeAsync();

        await using var output = new PipeWireAudioOutput(
            ctx,
            "PipeWire.NET.Test.RefusedSource",
            sampleRate: 48000,
            channels: 2,
            format: AudioSampleFormat.F32Le
        );
        Assert.ThrowsExactly<ObjectDisposedException>(() =>
            output.Connect(cancellationToken: TestContext.CancellationToken)
        );
        Assert.IsNull(output.NodeId);

        await using var capture = new PipeWireAudioCapture(ctx, "PipeWire.NET.Test.RefusedSink");
        Assert.ThrowsExactly<ObjectDisposedException>(() =>
            capture.Connect(cancellationToken: TestContext.CancellationToken)
        );
        Assert.IsNull(capture.NodeId);

        await using var video = new PipeWireVideoOutput(
            ctx,
            "PipeWire.NET.Test.RefusedVideo",
            width: 320,
            height: 240,
            formats: [PixelFormat.Bgra],
            frameRate: 30
        );
        Assert.ThrowsExactly<ObjectDisposedException>(() =>
            video.Connect(cancellationToken: TestContext.CancellationToken)
        );
        Assert.IsNull(video.NodeId);
    }
}
