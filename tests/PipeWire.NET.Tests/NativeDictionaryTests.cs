#pragma warning disable IDE0028 // The comparer cannot be named in a collection expression of C# 14.
using System.Globalization;
using System.Runtime.Versioning;
using PipeWire.NET.Graph;
using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>The native property dictionary behind every call that passes properties.</summary>
[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class NativeDictionaryTests : PipeWireTestBase
{
    [TestMethod]
    public void Pointer_AsciiAndOtherText_ReadsBackAsWritten()
    {
        Dictionary<string, string> expected = new(StringComparer.Ordinal)
        {
            ["node.name"] = "example",
            ["node.description"] = "Gerät – Ünïcödé",
            ["nøn-ascii"] = "vålue",
            ["empty"] = string.Empty,
        };

        AssertReadsBack(expected);
    }

    [TestMethod]
    public void Pointer_MoreThanAnyFixedBufferWouldHold_KeepsEveryProperty()
    {
        Dictionary<string, string> expected = new(StringComparer.Ordinal);
        for (int i = 0; i < 200; i++)
        {
            expected[string.Create(CultureInfo.InvariantCulture, $"key.{i}")] = new string(
                'v',
                i * 10
            );
        }

        AssertReadsBack(expected);
    }

    [TestMethod]
    public void Pointer_Items_AreNotMarkedAsSorted()
    {
        var dictionary = new NativeDictionary([new("z", "1"), new("a", "2")]);
        unsafe
        {
            Assert.AreEqual(0u, dictionary.Pointer->flags);
            Assert.AreEqual(2u, dictionary.Pointer->n_items);
        }

        GC.KeepAlive(dictionary);
    }

    [TestMethod]
    public void Pointer_WithoutEntries_HasNoItems()
    {
        var dictionary = new NativeDictionary([]);
        unsafe
        {
            Assert.AreEqual(0u, dictionary.Pointer->n_items);
            Assert.IsTrue(dictionary.Pointer->items is null);
        }

        GC.KeepAlive(dictionary);
    }

    [TestMethod]
    public void Constructor_NulInAKeyOrAValue_IsRefused()
    {
        Assert.ThrowsExactly<ArgumentException>(() =>
            _ = new NativeDictionary([new("key", "before\0after")])
        );
        Assert.ThrowsExactly<ArgumentException>(() =>
            _ = new NativeDictionary([new("before\0after", "value")])
        );
    }

    // ! Refusing null is what is tested.
    [TestMethod]
    public void Constructor_NullValue_IsRefused() =>
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            _ = new NativeDictionary([new("key", null!)])
        );

    private static void AssertReadsBack(Dictionary<string, string> expected)
    {
        var dictionary = new NativeDictionary(expected);
        PipeWireProperties actual;
        unsafe
        {
            // The library's own reader of the daemon's dictionaries.
            actual = PipeWireProperties.From(dictionary.Pointer);
        }

        GC.KeepAlive(dictionary);
        Assert.HasCount(expected.Count, actual);
        foreach ((string key, string value) in expected)
        {
            Assert.AreEqual(value, actual.GetValueOrDefault(key), key);
        }
    }
}
