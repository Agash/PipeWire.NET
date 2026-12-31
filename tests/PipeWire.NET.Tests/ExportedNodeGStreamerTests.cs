using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>An exported node read by a client this library has no part in.</summary>
[TestClass]
[OSCondition(OperatingSystems.Linux)]
[TestCategory("Integration")]
[TestCategory("RequiresDaemon")]
[TestCategory("RequiresGStreamer")]
[SupportedOSPlatform("linux")]
public sealed class ExportedNodeGStreamerTests : PipeWireTestBase
{
    private const int Rate = 48000;
    private static readonly TimeSpan _budget = TimeSpan.FromSeconds(45);

    /// <summary>
    /// An exported source is consumed by GStreamer's pipewiresrc, and what GStreamer writes out is
    /// the ramp this node produced.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The independent client. Every other test here reads the exported node with this library's
    /// own capture, so a mistake shared by both halves - a format both misread the same way, a
    /// buffer protocol both bend the same way - passes. pipewiresrc is a different implementation of
    /// the consumer side, written against upstream's contract rather than against this library.
    /// </para>
    /// <para>
    /// Routed by the session manager with <c>target-object</c>, as upstream's export-source is
    /// meant to be reached, and written to a raw file so the samples can be checked exactly.
    /// </para>
    /// <para>
    /// Stereo, upstream export-source's default, not mono. With a mono source WirePlumber configured
    /// pipewiresrc's DSP ports as stereo and linked the MONO port to FL only (pw-dump on the lab box,
    /// 2026-09-15), so the stream's converter averaged it with a silent FR and every sample arrived
    /// halved - correct mixing for that link, and a ramp that "breaks" on every sample. Stereo maps FL
    /// to FL and FR to FR, so nothing is remixed and the bytes GStreamer writes are the node's.
    /// </para>
    /// </remarks>
    [TestMethod]
    public async Task AnExportedSource_IsReadCorrectlyByGStreamer()
    {
        GstTestSource.RequireGStreamer();
        using var cts = new CancellationTokenSource(_budget, TimeProvider.System);

        string name = GraphSession.UniqueName("pwnet-exportgst");
        string output = Path.Combine(Path.GetTempPath(), $"{name}.f32");

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-exportgst",
            cts.Token
        );
        PipeWireContext ctx = session.Context;
        PipeWireRegistry reg = session.Registry;

        const int Stereo = 2;
        var ramp = new Ramp();
        await using var node = new PipeWireNodeProvider(
            ctx,
            name,
            PipeWireExportedFormat.AudioF32(Rate, Stereo),
            SpaDirection.Output,
            new Dictionary<string, string> { [PipeWireKeys.MediaClass] = "Audio/Source" }
        );
        await node.PublishAsync(cts.Token);

        // The first sample of each published quantum, in cycle order, to line the ramp up with the
        // cycles that wrote it.
        float[] firstOfCycle = new float[4096];
        int cycles = 0;
        node.ProcessCallback = (_, data) =>
        {
            if (cycles < firstOfCycle.Length)
            {
                firstOfCycle[cycles] = ramp.Next;
            }

            cycles++;
            return ramp.Fill(data);
        };

        PipeWireNode exported = await reg.NodeNamedAsync(name, cts.Token)
            .OrFail("the exported node never appeared in the graph");
        _ = await reg.PortOfAsync(exported, SpaDirection.Output, cts.Token)
            .OrFail("the exported node never registered an output port for GStreamer to reach");

        // min-buffers: pipewiresrc asks for one by default and negotiates two, so any moment
        // GStreamer holds both (filesink writing, the machine loaded) drops a whole cycle. Sixteen
        // is the headroom upstream's property exists to give a consumer that must not drop.
        // stream.is-live=false: a live pipewiresrc holds each buffer until the pipeline's clock reaches its time, counted
        // from the first one. That clock follows the graph's driver, so a driver that changes in between can leave it
        // waiting for good. What arrives is the point here and not when; async=false, as no buffer comes before the
        // pipeline plays.
        // GST_DEBUG has pipewiresrc's own account of each buffer, and PIPEWIRE_DEBUG its stream's warnings: an input
        // stream with no free buffer drops the cycle and says so ("out of buffers on port", audioconvert), which is
        // what tells a consumer overrun from data lost at this end.
        (int exitCode, _, string errors) = await CliTool
            .Require("gst-launch-1.0")
            .RunAsync(
                [
                    "-q",
                    "pipewiresrc",
                    $"target-object={name}",
                    "stream-properties=props,stream.is-live=false",
                    "num-buffers=40",
                    "min-buffers=16",
                    "!",
                    $"audio/x-raw,format=F32LE,channels={Stereo},rate={Rate}",
                    "!",
                    "filesink",
                    "async=false",
                    $"location={output}",
                ],
                cts.Token,
                _budget,
                new Dictionary<string, string>
                {
                    ["GST_DEBUG"] = "pipewiresrc:6,basesrc:6,pipewireclock:5",
                    ["GST_DEBUG_NO_COLOR"] = "1",
                    ["PIPEWIRE_DEBUG"] = "2",
                }
            );
        Assert.AreEqual(0, exitCode, $"gst-launch failed: {errors}");

        try
        {
            byte[] raw = await File.ReadAllBytesAsync(output, cts.Token);
            float[] got;
            unsafe
            {
                got = MemoryMarshal.Cast<byte, float>(raw).ToArray();
            }

            Assert.IsGreaterThan(1000, got.Length, $"GStreamer wrote only {got.Length} samples");

            int first = 0;
            while (first < got.Length && got[first] == 0f)
            {
                first++;
            }

            Assert.IsGreaterThan(
                500,
                got.Length - first,
                "GStreamer received only silence from the exported node"
            );

            // Every break must be a whole number of cycles skipped, and reported by the consumer.
            // Our node records the value each published cycle started at; a lost cycle ends one run
            // on a cycle's last value and resumes on a later cycle's first, forward. Anything else
            // (a jump inside a cycle, backwards, a value never written) is data altered on the way.
            var cycleStarts = new HashSet<float>(
                firstOfCycle.Take(Math.Min(cycles, firstOfCycle.Length))
            );
            int dropsReported = errors
                .Split((char)10)
                .Count(l => l.Contains("out of buffers", StringComparison.Ordinal));

            int breaks = 0;
            int altered = 0;
            int firstBreak = -1;
            var breakList = new List<string>();
            for (int i = first + 1; i < got.Length; i++)
            {
                if (got[i] == got[i - 1] + 1f)
                {
                    continue;
                }

                breaks++;
                if (firstBreak < 0)
                {
                    firstBreak = i;
                }

                bool wholeCycles =
                    got[i] > got[i - 1]
                    && cycleStarts.Contains(got[i])
                    && cycleStarts.Contains(got[i - 1] + 1f);
                if (!wholeCycles)
                {
                    altered++;
                }

                if (breakList.Count < 16)
                {
                    breakList.Add(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"{i - first}:{got[i] - got[i - 1] - 1f:+0;-0}{(wholeCycles ? "" : "!")}"
                        )
                    );
                }
            }

            // What the stream looked like where it first went wrong, so a failure says whether the
            // values were scaled (a volume), interpolated (a resampler), repeated or reordered.
            string around =
                firstBreak < 0
                    ? ""
                    : string.Join(
                        ", ",
                        got[Math.Max(first, firstBreak - 4)..Math.Min(got.Length, firstBreak + 6)]
                    );

            string gstLog = Path.Combine(Path.GetTempPath(), $"{name}.gst.log");
            if (altered > 0 || (breaks > 0 && dropsReported == 0))
            {
                await File.WriteAllTextAsync(gstLog, errors, cts.Token);
            }

            string detail =
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{breaks} break(s) in {got.Length - first} samples, first at {firstBreak - first}: [{around}]; "
                )
                + $"breaks (index:jump, ! = not whole cycles): {string.Join(" ", breakList)}; "
                + string.Create(
                    CultureInfo.InvariantCulture,
                    $"the consumer reported {dropsReported} drop(s); logs: {gstLog}"
                );

            Assert.AreEqual(
                0,
                altered,
                $"the exported node's data reached GStreamer altered: {detail}"
            );
            Assert.IsTrue(
                breaks == 0 || dropsReported > 0,
                $"whole cycles went missing without the consumer reporting a drop, so they were lost between this node and it: {detail}"
            );
        }
        finally
        {
            File.Delete(output);
        }
    }
}
