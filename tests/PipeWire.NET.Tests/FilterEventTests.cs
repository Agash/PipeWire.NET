using PipeWire.NET.Graph;
using PipeWire.NET.Interop;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>The events of a filter's cycle, in the bytes the graph passes on.</summary>
[TestClass]
public sealed class FilterEventTests
{
    [TestMethod]
    public void WhatIsWritten_IsReadBack()
    {
        byte[] buffer = new byte[512];
        spa_chunk chunk = default;
        var properties = new SpaObject(
            SpaType.ObjectProps,
            SpaParamType.Props,
            [new SpaPodProperty(SpaProp.Volume, SpaPodPropFlags.None, new SpaFloat(0.5f))]
        );
        using (var writer = new PipeWireEventWriter(buffer, ref chunk))
        {
            Assert.IsTrue(writer.TryAdd(3, SpaControlType.Midi, [0x90, 0x3C, 0x64]));
            Assert.IsTrue(writer.TryAdd(3, SpaControlType.Osc, []));
            Assert.IsTrue(writer.TryAdd(64, SpaControlType.Properties, properties));
        }

        ReadOnlySpan<byte> written = buffer.AsSpan(0, (int)chunk.size);
        List<(uint, SpaControlType, string, SpaValue?)> read = [];
        foreach (PipeWireEvent e in new PipeWireEventReader(written))
        {
            read.Add((e.Offset, e.Type, Convert.ToHexString(e.Data), e.ToValue()));
        }

        Assert.HasCount(3, read);
        Assert.AreEqual(
            (3u, SpaControlType.Midi, "903C64"),
            (read[0].Item1, read[0].Item2, read[0].Item3)
        );
        Assert.AreEqual(
            (3u, SpaControlType.Osc, ""),
            (read[1].Item1, read[1].Item2, read[1].Item3)
        );
        Assert.AreEqual(
            (64u, SpaControlType.Properties, ""),
            (read[2].Item1, read[2].Item2, read[2].Item3)
        );
        Assert.AreEqual(properties, read[2].Item4);

        // The same as the general reader of the library makes of it.
        Assert.IsTrue(SpaPod.TryParse(written, out SpaValue? value));
        Assert.HasCount(3, Assert.IsInstanceOfType<SpaSequence>(value).Controls);
    }

    [TestMethod]
    public void AFullBuffer_KeepsWhatFits()
    {
        // The sequence takes 16 bytes and each of these events 24.
        byte[] buffer = new byte[16 + 24 + 23];
        spa_chunk chunk = default;
        using (var writer = new PipeWireEventWriter(buffer, ref chunk))
        {
            Assert.IsTrue(writer.TryAdd(0, SpaControlType.Midi, [1, 2, 3]));
            Assert.IsFalse(writer.TryAdd(1, SpaControlType.Midi, [4, 5, 6]));
            Assert.IsFalse(writer.TryAdd(1, SpaControlType.Properties, new SpaInt(1)));
        }

        Assert.AreEqual(40u, chunk.size);
        PipeWireEventReader reader = new(buffer.AsSpan(0, (int)chunk.size));
        Assert.IsTrue(reader.MoveNext());
        Assert.IsFalse(reader.MoveNext());
    }

    [TestMethod]
    public void EventsOutOfOrder_AreRefused()
    {
        spa_chunk chunk = default;
        using var writer = new PipeWireEventWriter(new byte[128], ref chunk);
        Assert.IsTrue(writer.TryAdd(5, SpaControlType.Midi, [1]));

        // Not ThrowsExactly: a lambda cannot capture the writer.
        ArgumentOutOfRangeException? refusal = null;
        try
        {
            _ = writer.TryAdd(4, SpaControlType.Midi, [1]);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            refusal = ex;
        }

        Assert.IsNotNull(refusal, "an event before the last one was taken");
    }

    /// <summary>The peer writes these bytes, so no size in them may lead out of the buffer.</summary>
    [TestMethod]
    [DataRow("")]
    [DataRow("0800000010000000")]
    [DataRow("FFFFFFFF100000000000000000000000")]
    [DataRow("FFFFFFFF1000000000000000000000000000000003000000FFFFFFFF05000000")]
    [DataRow("0800000003000000000000000000000000000000030000000000000005000000")]
    public void MalformedBytes_HaveNoEvents(string hex)
    {
        PipeWireEventReader reader = new(Convert.FromHexString(hex));
        Assert.IsFalse(reader.MoveNext());
    }
}
