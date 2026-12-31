using System.Collections.Immutable;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>
/// The parts of the control-plane contract that hold without a daemon: argument validation, the
/// shape of the pods the typed helpers build, and how the models answer when asked for something
/// that is not there.
/// </summary>
/// <remarks>
/// Building the pod is separable from sending it, and it is the half that can be wrong silently -
/// a volume written under the wrong key, or into the wrong object type, is accepted by the daemon
/// and does nothing. These pin the bytes rather than the outcome.
/// </remarks>
[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class ControlContractTests : PipeWireTestBase
{
    [TestMethod]
    public void AVolumePod_IsAPropsObjectUnderTheVolumeKey()
    {
        // What SetVolumeAsync sends. Under a different object type or key the daemon accepts it and
        // silently does nothing, so the shape is the thing worth pinning.
        SpaObject pod = Props(
            new SpaPodProperty(SpaProp.Volume, SpaPodPropFlags.None, new SpaFloat(0.5f))
        );

        Assert.IsTrue(SpaPod.TryParse(SpaPod.ToBytes(pod), out SpaValue? read));
        SpaObject parsed = Assert.IsInstanceOfType<SpaObject>(read);

        Assert.AreEqual(SpaType.ObjectProps, parsed.ObjectType);
        Assert.AreEqual(SpaParamType.Props, parsed.ObjectId);
        Assert.AreEqual(new SpaFloat(0.5f), parsed[SpaProp.Volume]);
    }

    [TestMethod]
    public void AChannelVolumePod_IsAnArrayOfFloatsNotAStructOfThem()
    {
        // The array's child type is what says how the daemon reads the values that follow. Declared
        // as anything else, the bytes are the same length and mean something different.
        SpaObject pod = Props(
            new SpaPodProperty(
                SpaProp.ChannelVolumes,
                SpaPodPropFlags.None,
                new SpaArray(SpaType.Float, [new SpaFloat(0.25f), new SpaFloat(0.75f)])
            )
        );

        Assert.IsTrue(SpaPod.TryParse(SpaPod.ToBytes(pod), out SpaValue? read));
        SpaArray array = Assert.IsInstanceOfType<SpaArray>(
            Assert.IsInstanceOfType<SpaObject>(read)[SpaProp.ChannelVolumes]
        );

        Assert.AreEqual(SpaType.Float, array.ChildType);
        Assert.HasCount(2, array.Items);
        Assert.AreEqual(new SpaFloat(0.25f), array.Items[0]);
    }

    [TestMethod]
    public void ARoutePod_CarriesItsVolumeNestedInsideRatherThanBesideIt()
    {
        // A route says both which jack is selected and what its mixer is set to, and the mixer is a
        // Props object nested in the Route. Flattened, the daemon reads the volume as a route field
        // it does not have.
        SpaObject props = Props(
            new SpaPodProperty(SpaProp.Mute, SpaPodPropFlags.None, new SpaBool(Value: false)),
            new SpaPodProperty(
                SpaProp.ChannelVolumes,
                SpaPodPropFlags.None,
                new SpaArray(SpaType.Float, [new SpaFloat(0.4f)])
            )
        );

        var route = new SpaObject(
            SpaType.ObjectParamRoute,
            SpaParamType.Route,
            [
                new SpaPodProperty(SpaParamRoute.Index, SpaPodPropFlags.None, new SpaInt(2)),
                new SpaPodProperty(SpaParamRoute.Device, SpaPodPropFlags.None, new SpaInt(1)),
                new SpaPodProperty(SpaParamRoute.Props, SpaPodPropFlags.None, props),
                new SpaPodProperty(
                    SpaParamRoute.Save,
                    SpaPodPropFlags.None,
                    new SpaBool(Value: true)
                ),
            ]
        );

        Assert.IsTrue(SpaPod.TryParse(SpaPod.ToBytes(route), out SpaValue? read));
        SpaObject parsed = Assert.IsInstanceOfType<SpaObject>(read);

        Assert.AreEqual(SpaType.ObjectParamRoute, parsed.ObjectType);
        Assert.AreEqual(new SpaInt(2), parsed[SpaParamRoute.Index]);

        SpaObject nested = Assert.IsInstanceOfType<SpaObject>(parsed[SpaParamRoute.Props]);
        Assert.AreEqual(
            SpaType.ObjectProps,
            nested.ObjectType,
            "the nested mixer must still be a Props object"
        );
        Assert.AreEqual(new SpaBool(Value: false), nested[SpaProp.Mute]);
    }

    [TestMethod]
    public void AProfilePod_CarriesOnlyTheIndex()
    {
        // Switching profile is one field. Sending more risks the daemon matching on something else.
        var pod = new SpaObject(
            SpaType.ObjectParamProfile,
            SpaParamType.Profile,
            [new SpaPodProperty(SpaParamProfile.Index, SpaPodPropFlags.None, new SpaInt(3))]
        );

        Assert.IsTrue(SpaPod.TryParse(SpaPod.ToBytes(pod), out SpaValue? read));
        SpaObject parsed = Assert.IsInstanceOfType<SpaObject>(read);

        Assert.HasCount(1, parsed.Properties);
        Assert.AreEqual(new SpaInt(3), parsed[SpaParamProfile.Index]);
    }

    // ------------------------------------------------------------------ what the models answer
    [TestMethod]
    public void ParameterInfo_DistinguishesReadableFromWritable()
    {
        // A node advertises Props as both and Format as write-only. Collapsing the two into
        // "supported" would make enumerating Format look legal, and it is an error.
        var readable = new PipeWireParameterInfo(SpaParamType.Props, CanRead: true, CanWrite: true);
        var writeOnly = new PipeWireParameterInfo(
            SpaParamType.Format,
            CanRead: false,
            CanWrite: true
        );

        Assert.IsTrue(readable.CanRead && readable.CanWrite);
        Assert.IsFalse(writeOnly.CanRead);
        Assert.IsTrue(writeOnly.CanWrite);
        Assert.AreNotEqual(readable, writeOnly);
    }

    [TestMethod]
    public void ParameterInfoFlags_MatchWhatSpaDefines()
    {
        // Read is bit 1 and Write is bit 2, with bit 0 taken by Serial. Getting these confused would
        // report every parameter as readable, since Serial is set on many of them. Compared through
        // a table so the values are read at runtime rather than folded away by the compiler.
        (string Name, uint Actual, uint Expected)[] flags =
        [
            ("Serial", (uint)SpaParamInfoFlags.Serial, 1u << 0),
            ("Read", (uint)SpaParamInfoFlags.Read, 1u << 1),
            ("Write", (uint)SpaParamInfoFlags.Write, 1u << 2),
        ];

        foreach ((string name, uint actual, uint expected) in flags)
        {
            Assert.AreEqual(expected, actual, $"SPA_PARAM_INFO_{name} is 0x{expected:x}");
        }

        // And they are distinct bits, so a parameter marked Serial does not read as readable.
        uint combined = flags.Aggregate(0u, (acc, f) => acc | f.Actual);
        Assert.AreEqual(7u, combined, "the three flags must occupy three separate bits");
    }

    [TestMethod]
    public void APermissionEntry_IsAbsoluteAndCarriesTheObjectItIsAbout()
    {
        var confine = new PipeWireObjectPermission(
            PipeWireClientProxy.AnyObject,
            PipeWirePermissions.None
        );
        var grant = new PipeWireObjectPermission(
            42,
            PipeWirePermissions.Read | PipeWirePermissions.Execute
        );

        Assert.AreEqual(uint.MaxValue, confine.ObjectId, "the catch-all id is the wildcard");
        Assert.AreEqual(PipeWirePermissions.None, confine.Permissions);
        Assert.IsTrue(grant.Permissions.HasFlag(PipeWirePermissions.Read));
        Assert.IsFalse(
            grant.Permissions.HasFlag(PipeWirePermissions.Write),
            "a permission set is exactly what was asked for, not a superset"
        );
    }

    [TestMethod]
    public void PermissionBits_MatchPipeWiresOctalDefinitions()
    {
        // Upstream writes these in octal; a transcription slip here silently grants the wrong thing.
        // Through a table, so the comparison happens at run time rather than being folded away.
        (PipeWirePermissions Permission, int Expected)[] bits =
        [
            (PipeWirePermissions.Metadata, 0x008),
            (PipeWirePermissions.Link, 0x010),
            (PipeWirePermissions.Execute, 0x040),
            (PipeWirePermissions.Write, 0x080),
            (PipeWirePermissions.Read, 0x100),
        ];

        foreach ((PipeWirePermissions permission, int expected) in bits)
        {
            Assert.AreEqual(expected, (int)permission, $"{permission} must be 0x{expected:x}");
        }

        // Every one is a distinct bit, so combining them loses nothing.
        int all = bits.Aggregate(0, (acc, b) => acc | (int)b.Permission);
        Assert.AreEqual(bits.Sum(b => b.Expected), all, "the permission bits must not overlap");
    }

    // ------------------------------------------------------------------ metadata value handling
    [TestMethod]
    public void AMetadataEntryReportsRemovalAsANullValue_AndKeepsItsSubject()
    {
        var removal = new PipeWireMetadataEntry(
            PipeWireMetadataProxy.SubjectCore,
            "default.audio.sink",
            Type: null,
            Value: null
        );

        Assert.IsNull(removal.Value, "a removal is a null value, not an empty string");
        Assert.IsNull(removal.NameValue);
        Assert.AreEqual(0u, removal.Subject, "the daemon-wide subject is zero");
    }

    [TestMethod]
    public void AJsonValueYieldsItsName_AndAnythingElseYieldsNothing()
    {
        // The daemon writes { "name": "..." } rather than a bare string, and writes whatever it likes
        // into other keys. Parsing must not throw on either.
        Assert.AreEqual(
            "alsa_output.x",
            new PipeWireMetadataEntry(
                0,
                "k",
                "Spa:String:JSON",
                """{ "name": "alsa_output.x" }"""
            ).NameValue
        );

        foreach (
            string? junk in (string?[])
                [
                    null,
                    "",
                    " ",
                    "not json",
                    "{",
                    "}",
                    "[]",
                    "[1,2]",
                    "\"bare\"",
                    "{\"other\":1}",
                    "{\"name\":42}",
                    "{\"name\":null}",
                    "{\"name\":{}}",
                ]
        )
        {
            Assert.IsNull(
                new PipeWireMetadataEntry(0, "k", Type: null, junk).NameValue,
                $"'{junk ?? "null"}' must not yield a name"
            );
        }
    }

    [TestMethod]
    public void ANameWithQuotesAndBackslashes_SurvivesTheJsonItIsWrappedIn()
    {
        // Node names are not sanitised anywhere, so a name containing the characters JSON uses to
        // delimit strings has to survive being written into one.
        foreach (string awkward in (string[])["a\"b", @"a\b", "a\"b\\c", "\\", "\"\"\""])
        {
            string json =
                $$"""{ "name": "{{awkward.Replace("\\", "\\\\", StringComparison.Ordinal)
                                                   .Replace("\"", "\\\"", StringComparison.Ordinal)}}" }""";

            Assert.AreEqual(
                awkward,
                new PipeWireMetadataEntry(0, "k", Type: null, json).NameValue,
                $"'{awkward}' did not survive"
            );
        }
    }

    // ------------------------------------------------------------------ snapshot answers
    [TestMethod]
    public void AnEmptySnapshot_AnswersEveryNewQueryWithoutThrowing()
    {
        // The graph before anything has been enumerated. Every accessor has to cope with
        // there being none of them.
        PipeWireGraphSnapshot graph = PipeWireGraphSnapshot.Empty;

        Assert.IsEmpty(graph.Objects);
        Assert.IsEmpty(graph.Devices);
        Assert.IsEmpty(graph.Clients);
        Assert.IsEmpty(graph.Factories);
        Assert.IsEmpty(graph.Modules);
        Assert.IsEmpty(graph.Metadata);
        Assert.IsNull(graph.Core);
        Assert.IsNull(graph.Profiler);
        Assert.IsNull(graph.SecurityContext);
        Assert.IsNull(graph.GetDevice(1));
        Assert.IsNull(graph.GetClient(1));
        Assert.IsNull(graph.GetFactory(1));
        Assert.IsNull(graph.GetModule(1));
        Assert.IsNull(graph.GetMetadata("default"));
        Assert.IsNull(graph.GetObject(1));
    }

    [TestMethod]
    public void TheTypedCollections_AreBuiltOnceAndReturnTheSameArray()
    {
        // Filtered on first read and kept, like the id indexes. Rebuilding per call would make a UI
        // that reads them each frame allocate for nothing.
        PipeWireDevice device = Announced.Device(10, ("device.name", "card"));
        var graph = new PipeWireGraphSnapshot(1, [device]);

        ImmutableArray<PipeWireDevice> first = graph.Devices;
        ImmutableArray<PipeWireDevice> second = graph.Devices;

        Assert.HasCount(1, first);
        Assert.AreEqual(first, second, "the filtered collection must be built once and kept");
    }

    [TestMethod]
    public void ManyThreadsReadingATypedCollectionAtOnce_AllSeeTheWholeThing()
    {
        // A racing first touch must build the collection once and publish it whole: two threads
        // arriving together must not each build or see a half-filled array.
        IEnumerable<PipeWireDevice> devices = Enumerable
            .Range(0, 50)
            .Select(i => Announced.Device((uint)i));

        var snapshot = new PipeWireGraphSnapshot(1, devices);

        var faults = new System.Collections.Concurrent.ConcurrentQueue<string>();
        Parallel.For(0, 64, _ =>
        {
            ImmutableArray<PipeWireDevice> read = snapshot.Devices;
            if (read.Length != 50)
            {
                faults.Enqueue($"saw {read.Length} devices");
            }

            ImmutableArray<PipeWireClient> clients = snapshot.Clients;
            if (clients.Length != 0)
            {
                faults.Enqueue($"saw {clients.Length} clients");
            }
        });

        Assert.IsTrue(faults.IsEmpty, string.Join("; ", faults));
    }

    // ------------------------------------------------------------------ the pods the helpers build
    private static SpaObject Props(params SpaPodProperty[] properties) =>
        new(SpaType.ObjectProps, SpaParamType.Props, [.. properties]);
}
