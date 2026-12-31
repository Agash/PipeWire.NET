using System.Buffers.Binary;
using System.Runtime.Versioning;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>The pod layer refusing malformed input, and failing in the documented way when it does.</summary>
/// <remarks>
/// <para>
/// Two separate contracts are pinned here. The parser's is that malformed bytes come back as
/// <see langword="false"/>: it runs inside native callbacks where an escaping exception ends the
/// process, so "reads a prefix and reports success" and "throws something the caller does not catch"
/// are both failures of the same rule.
/// </para>
/// <para>
/// The writer's is the mirror image. It writes into a caller's buffer, and what it leaves in the
/// padding goes on the wire.
/// </para>
/// </remarks>
[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class SpaPodHardeningTests : PipeWireTestBase
{
    private enum ByteWide : byte
    {
        Zero,
    }

    // - Writer -
    [TestMethod]
    public void PaddingWrittenIntoADirtyBuffer_IsZeroedRatherThanLeftAsItWas()
    {
        // The padding goes to the daemon with the rest, so it must not have what the buffer held before.
        Span<byte> buffer = new byte[64];
        buffer.Fill(0xAB);

        Assert.IsTrue(SpaPod.TryWrite(new SpaInt(1), buffer, out int written));

        Assert.AreEqual(16, written, "a header, four bytes and four of padding");
        Assert.IsFalse(buffer[12..16].ContainsAnyExcept((byte)0), "the padding is not zero");
        Assert.AreEqual((byte)0xAB, buffer[16], "nothing is written after it");
    }

    [TestMethod]
    public void AChoiceWithNothingToChooseFrom_IsRefused()
    {
        // A peer that reads one has nothing to select.
        Assert.ThrowsExactly<ArgumentException>(static () => _ = SpaChoice.OneOf());
        Assert.ThrowsExactly<ArgumentException>(static () =>
            _ = SpaChoice.OneOf(new SpaInt(1), new SpaLong(2))
        );
    }

    // - Parser -
    [TestMethod]
    public void AnArrayBodyThatIsNotAWholeNumberOfChildren_IsRefused()
    {
        // Dividing the remainder away parses a prefix and reports success, so bytes the producer
        // described as nothing become bytes nobody looked at.
        byte[] body = Concat(U32(4, (uint)SpaType.Int), U32(1), [0xDE, 0xAD]);
        Assert.IsFalse(SpaPod.TryParse(Pod(SpaType.Array, body), out SpaValue? value));
        Assert.IsNull(value);
    }

    [TestMethod]
    public void AnArrayWhoseChildSizeDisagreesWithItsChildType_IsRefusedBeforeAnythingIsSized()
    {
        // Int is four bytes. A declared child size of one makes the count one per byte, and the
        // builder is sized from that count before the first child fails to parse.
        byte[] body = Concat(U32(1, (uint)SpaType.Int), new byte[64]);
        Assert.IsFalse(SpaPod.TryParse(Pod(SpaType.Array, body), out SpaValue? value));
        Assert.IsNull(value);
    }

    [TestMethod]
    public void AnArrayThatTilesExactly_IsStillAccepted()
    {
        // The other side of the boundary, so the two checks above cannot pass by refusing all arrays.
        byte[] body = Concat(U32(4, (uint)SpaType.Int), U32(7, 8, 9));
        Assert.IsTrue(SpaPod.TryParse(Pod(SpaType.Array, body), out SpaValue? value));
        SpaArray array = Assert.IsInstanceOfType<SpaArray>(value);
        Assert.HasCount(3, array.Items);
    }

    [TestMethod]
    public void AStructOrSequenceEndingMidField_IsRefusedTheWayAnObjectAlreadyWas()
    {
        // The walk stops when fewer than a header remains, so leftovers mean a body that ended in
        // the middle of something. Accepting it dropped the tail and looked like a shorter message.
        byte[] structBody = Concat(Pod(SpaType.Int, U32(1)), [1, 2, 3]);
        Assert.IsFalse(SpaPod.TryParse(Pod(SpaType.Struct, structBody), out SpaValue? _));

        byte[] sequenceBody = Concat(U32(0, 0), U32(0, 0), Pod(SpaType.Int, U32(1)), [1, 2, 3]);
        Assert.IsFalse(SpaPod.TryParse(Pod(SpaType.Sequence, sequenceBody), out SpaValue? _));
    }

    [TestMethod]
    public void AWellFormedStructAndSequence_AreStillAccepted()
    {
        byte[] structBody = Pod(SpaType.Int, U32(1));
        Assert.IsTrue(SpaPod.TryParse(Pod(SpaType.Struct, structBody), out SpaValue? parsedStruct));
        Assert.HasCount(1, Assert.IsInstanceOfType<SpaStruct>(parsedStruct).Fields);

        byte[] sequenceBody = Concat(U32(0, 0), U32(0, 0), Pod(SpaType.Int, U32(1)));
        Assert.IsTrue(
            SpaPod.TryParse(Pod(SpaType.Sequence, sequenceBody), out SpaValue? parsedSequence)
        );
        Assert.HasCount(1, Assert.IsInstanceOfType<SpaSequence>(parsedSequence).Controls);
    }

    // - Value model -
    [TestMethod]
    public void AStringCarryingANul_IsRefusedWhereItIsConstructed()
    {
        // The wire form is NUL-terminated, so such a string does not survive its own round trip: it
        // comes back cut at the NUL and every reader past the daemon sees something else.
        Assert.ThrowsExactly<ArgumentException>(() => _ = new SpaString("before\0after"));
    }

    [TestMethod]
    public void FloatsCompareByTheirBits_BecauseThatIsWhatTheWireCarries()
    {
        // Reading a parameter back and comparing it against what was written is the one thing this
        // equality is for, and IEEE rules give the wrong answer at both ends: two NaNs differ, and
        // the two zeroes do not.
        Assert.AreEqual(new SpaFloat(float.NaN), new SpaFloat(float.NaN));
        Assert.AreNotEqual(new SpaFloat(0f), new SpaFloat(-0f));
        Assert.AreEqual(new SpaDouble(double.NaN), new SpaDouble(double.NaN));
        Assert.AreNotEqual(new SpaDouble(0d), new SpaDouble(-0d));
    }

    [TestMethod]
    public void AnIdReadAsAWronglySizedEnum_NamesBothTypesRatherThanTheReinterpret()
    {
        // The id side would otherwise reach a raw BitCast and throw a NotSupportedException naming
        // neither type, which is not something a caller can act on.
        Assert.ThrowsExactly<ArgumentException>(() => _ = SpaIdValue.FromRaw(1).As<ByteWide>());
    }

    /// <summary>A pod header followed by exactly the body bytes given.</summary>
    private static byte[] Pod(SpaType type, ReadOnlySpan<byte> body)
    {
        byte[] pod = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(pod.AsSpan(0, 4), (uint)body.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pod.AsSpan(4, 4), (uint)type);
        body.CopyTo(pod.AsSpan(8));
        return pod;
    }

    private static byte[] U32(params uint[] values)
    {
        byte[] bytes = new byte[values.Length * 4];
        for (int i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4, 4), values[i]);
        }

        return bytes;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        byte[] all = new byte[parts.Sum(static p => p.Length)];
        int offset = 0;
        foreach (byte[] part in parts)
        {
            part.CopyTo(all, offset);
            offset += part.Length;
        }

        return all;
    }
}
