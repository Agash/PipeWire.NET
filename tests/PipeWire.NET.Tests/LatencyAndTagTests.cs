using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// The typed views over the latency, process-latency and tag parameters.
/// </summary>
/// <remarks>
/// These read pods a daemon sends and build pods a daemon reads, so both directions are checked
/// here rather than only against a live session: a producer sends the units it knows and omits the
/// rest, and a reader that refuses a partial object rejects most real traffic.
/// </remarks>
[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class LatencyAndTagTests : PipeWireTestBase
{
    // ------------------------------------------------------------------ latency
    [TestMethod]
    public void AFullLatencyObject_ReadsEveryUnit()
    {
        var written = new PipeWireLatency(
            SpaDirection.Output,
            0.5f,
            1.5f,
            24,
            72,
            Ns.Time(500_000),
            Ns.Time(1_500_000)
        );

        var read = PipeWireLatency.From(written.ToParameter());

        Assert.AreEqual(written, read, "a latency must survive being written and read back");
    }

    [TestMethod]
    public void ALatencyObjectCarryingOnlyNanoseconds_ReadsTheRestAsZero()
    {
        // What a producer that thinks in nanoseconds actually sends. Requiring all seven members
        // would reject it, and there is no meaningful value to substitute for a unit not sent.
        var partial = new SpaObject(
            SpaType.ObjectParamLatency,
            SpaParamType.Latency,
            [
                new SpaPodProperty(
                    SpaParamLatency.Direction,
                    SpaPodPropFlags.None,
                    new SpaId(SpaDirection.Input)
                ),
                new SpaPodProperty(
                    SpaParamLatency.MinNs,
                    SpaPodPropFlags.None,
                    new SpaLong(1_000L)
                ),
                new SpaPodProperty(
                    SpaParamLatency.MaxNs,
                    SpaPodPropFlags.None,
                    new SpaLong(2_000L)
                ),
            ]
        );

        var read = PipeWireLatency.From(partial);

        Assert.IsNotNull(read);
        Assert.AreEqual(SpaDirection.Input, read.Direction);
        Assert.AreEqual(1_000L, read.MinTime.InNs());
        Assert.AreEqual(2_000L, read.MaxTime.InNs());
        Assert.AreEqual(0f, read.MinQuantum);
        Assert.AreEqual(0, read.MaxSamples);
    }

    [TestMethod]
    public void AnObjectOfAnotherType_IsNotReadAsLatency()
    {
        // Props also carries floats and longs, so reading it as a latency would produce a
        // plausible-looking value out of unrelated properties rather than an obvious failure.
        var props = new SpaObject(
            SpaType.ObjectProps,
            SpaParamType.Props,
            [new SpaPodProperty(SpaProp.Volume, SpaPodPropFlags.None, new SpaFloat(0.5f))]
        );

        Assert.IsNull(PipeWireLatency.From(props));
        Assert.IsNull(PipeWireLatency.From(param: null));
        Assert.IsNull(PipeWireProcessLatency.From(props));
        Assert.IsNull(PipeWireTag.From(props));
    }

    // ------------------------------------------------------------------ process latency
    [TestMethod]
    public void AProcessLatency_SurvivesTheRoundTrip()
    {
        var written = new PipeWireProcessLatency(
            Quantum: 1f,
            Samples: 128,
            Time: Ns.Time(2_500_000)
        );

        Assert.AreEqual(written, PipeWireProcessLatency.From(written.ToParameter()));
    }

    [TestMethod]
    public void AProcessLatencyDefaultsToDeclaringNothing()
    {
        // The three units are alternatives, so a caller sets one and leaves the others alone. The
        // default has to be zero rather than absent: an omitted member reads as zero anyway, and a
        // node declaring nothing is a node that adds no delay.
        var none = new PipeWireProcessLatency();

        Assert.AreEqual(0f, none.Quantum);
        Assert.AreEqual(0, none.Samples);
        Assert.AreEqual(TimeSpan.Zero, none.Time);
        Assert.AreEqual(none, PipeWireProcessLatency.From(none.ToParameter()));

        var justNs = new PipeWireProcessLatency(Time: Ns.Time(5_000_000L));
        Assert.AreEqual(justNs, PipeWireProcessLatency.From(justNs.ToParameter()));
    }

    // ------------------------------------------------------------------ tags
    [TestMethod]
    public void ATag_SurvivesTheRoundTripWithItsOrderIntact()
    {
        // Order is preserved deliberately: the info is a Struct, not a dictionary, and a producer
        // writing the same key twice is expressing something a set would discard.
        var written = new PipeWireTag(
            SpaDirection.Output,
            [
                new KeyValuePair<string, string>("media.title", "Something"),
                new KeyValuePair<string, string>("media.artist", "Someone"),
                new KeyValuePair<string, string>("media.title", "Something Else"),
            ]
        );

        var read = PipeWireTag.From(written.ToParameter());

        Assert.IsNotNull(read);
        Assert.AreEqual(SpaDirection.Output, read.Direction);
        Assert.AreSequenceEqual(written.Info, read.Info);
    }

    [TestMethod]
    public void ATagWhoseCountDisagreesWithItsPairs_ReadsThePairsThatAreThere()
    {
        // The count is the producer's word for how many pairs follow. Trusting it over the pairs
        // actually present reads past the end of the struct or invents empty entries.
        var lying = new SpaObject(
            SpaType.ObjectParamTag,
            SpaParamType.Tag,
            [
                new SpaPodProperty(
                    SpaParamTag.Direction,
                    SpaPodPropFlags.None,
                    new SpaId(SpaDirection.Input)
                ),
                new SpaPodProperty(
                    SpaParamTag.Info,
                    SpaPodPropFlags.None,
                    new SpaStruct([new SpaInt(99), new SpaString("k"), new SpaString("v")])
                ),
            ]
        );

        var read = PipeWireTag.From(lying);

        Assert.IsNotNull(read);
        Assert.HasCount(1, read.Info);
        Assert.AreEqual("k", read.Info[0].Key);
        Assert.AreEqual("v", read.Info[0].Value);
    }

    [TestMethod]
    public void ATagWithATrailingKeyAndNoValue_DropsTheIncompletePair()
    {
        var truncated = new SpaObject(
            SpaType.ObjectParamTag,
            SpaParamType.Tag,
            [
                new SpaPodProperty(
                    SpaParamTag.Info,
                    SpaPodPropFlags.None,
                    new SpaStruct([
                        new SpaInt(2),
                        new SpaString("k"),
                        new SpaString("v"),
                        new SpaString("orphan"),
                    ])
                ),
            ]
        );

        var read = PipeWireTag.From(truncated);

        Assert.IsNotNull(read);
        Assert.HasCount(1, read.Info);
    }

    [TestMethod]
    public void AnEmptyTag_IsReadAsEmptyRatherThanRefused()
    {
        var empty = new PipeWireTag(SpaDirection.Input, []);

        var read = PipeWireTag.From(empty.ToParameter());

        Assert.IsNotNull(read);
        Assert.IsEmpty(read.Info);
    }

    [TestMethod]
    public void ATagInfoWithNoLeadingCount_IsStillReadAsPairs()
    {
        // The struct's first field is the count in every pod the daemon sends, and reading pairs
        // from index 0 when it is absent costs one type check.
        var noCount = new SpaObject(
            SpaType.ObjectParamTag,
            SpaParamType.Tag,
            [
                new SpaPodProperty(
                    SpaParamTag.Info,
                    SpaPodPropFlags.None,
                    new SpaStruct([new SpaString("k"), new SpaString("v")])
                ),
            ]
        );

        var read = PipeWireTag.From(noCount);

        Assert.IsNotNull(read);
        Assert.HasCount(1, read.Info);
        Assert.AreEqual("k", read.Info[0].Key);
    }

    // ------------------------------------------------------------------ live session
    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("RequiresDaemon")]
    public async Task ALiveAdapterNode_AnswersLatencyAndTagQueries()
    {
        // What an adapter node actually does with these parameters, which is less than its
        // parameter table suggests: process latency reads back nothing, tags are not listed at
        // all, and writes are the follower's business (a null sink refuses them). What is under
        // test is this library's half: reads surface as null, refusals as errors carrying the
        // daemon's code, and neither hangs the round-trip.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40), TimeProvider.System);

        await using GraphSession session = await GraphSession.ConnectAsync(
            "pwnet-latency-live",
            cts.Token
        );
        PipeWireRegistry registry = session.Registry;

        PipeWireNode node = await registry.CreateVirtualSinkAsync(
            "LatencyLive",
            new()
            {
                Name = string.Create(
                    CultureInfo.InvariantCulture,
                    $"pwnet_lat_{Environment.ProcessId}_{Random.Shared.Next():x}"
                ),
            },
            cts.Token
        );

        await using PipeWireNodeProxy control = await registry.BindAsync(node, cts.Token);

        Assert.IsNull(
            await control.GetProcessLatencyAsync(cts.Token),
            "the adapter reported a process latency it was never given"
        );

        // Tags may or may not be announced yet: the adapter publishes its parameters in
        // stages after binding, so absence reads as a refusal when unannounced and as empty
        // when announced. Either is the adapter having no tags, and both must complete.
        ImmutableArray<PipeWireTag> tags;
        try
        {
            tags = await control.GetTagsAsync(cts.Token);
        }
        catch (PipeWireException ex) when (ex.IsObjectGone)
        {
            tags = [];
        }

        TestContext.WriteLine($"tags: {tags.Length}");

        PipeWireException latencyRefused =
            await Assert.ThrowsExactlyAsync<PipeWireRequestRefusedException>(() =>
                control.SetProcessLatencyAsync(new PipeWireProcessLatency(Quantum: 128f), cts.Token)
            );
        Assert.IsLessThan(0, latencyRefused.Result, "a refusal must carry the daemon's code");
        TestContext.WriteLine($"process latency write refused: {latencyRefused.Message}");

        PipeWireException tagRefused =
            await Assert.ThrowsExactlyAsync<PipeWireRequestRefusedException>(() =>
                control.SetTagAsync(
                    new PipeWireTag(
                        SpaDirection.Output,
                        [new KeyValuePair<string, string>("pwnet", "live")]
                    ),
                    cts.Token
                )
            );
        Assert.IsLessThan(0, tagRefused.Result, "a refusal must carry the daemon's code");
        TestContext.WriteLine($"tag write refused: {tagRefused.Message}");

        await registry.DestroyAsync(node.Id, cts.Token);
    }
}
