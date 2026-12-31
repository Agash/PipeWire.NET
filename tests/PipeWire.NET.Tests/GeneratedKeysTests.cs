#pragma warning disable RS0030 // The generated constants are found by reflection.
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using PipeWire.NET.Graph;
using PipeWire.NET.Interop;

namespace PipeWire.NET.Tests;

/// <summary>
/// The property keys: ClangSharp gives each as UTF-8 for the native side, and the generator derives the strings
/// callers read properties with.
/// </summary>
/// <remarks>
/// A difference between the two throws nothing: the library would write a key under one spelling and look it up under
/// another.
/// </remarks>
[TestClass]
[SupportedOSPlatform("linux")]
[OSCondition(OperatingSystems.Linux)]
public sealed class GeneratedKeysTests
{
    private delegate ReadOnlySpan<byte> SpanGetter();

    [TestMethod]
    public void EveryKeyOfTheHeaders_HasItsString()
    {
        Dictionary<string, string> strings = StringKeys();
        int compared = 0;
        foreach ((string native, byte[] utf8) in NativeSpans())
        {
            string? key = native switch
            {
                ['P', 'W', '_', 'K', 'E', 'Y', '_', .. string rest] => rest,
                ['S', 'P', 'A', '_', 'K', 'E', 'Y', '_', .. string rest] => rest,
                _ => null,
            };
            if (key is null)
            {
                continue;
            }

            // Names differ by case and underscores alone, so PipeWire's and SPA's keys of one name meet here, and
            // both have to be the same property.
            string name = key.Replace("_", string.Empty, StringComparison.Ordinal);
            string value = strings
                .Single(k =>
                    k.Key.Replace("_", string.Empty, StringComparison.Ordinal)
                        .Equals(name, StringComparison.OrdinalIgnoreCase)
                )
                .Value;
            Assert.AreEqual(Encoding.UTF8.GetString(utf8), value, native);
            compared++;
        }

        Assert.IsGreaterThan(250, compared, "The headers name hundreds of keys.");
    }

    /// <summary>
    /// A generated span is NUL-terminated past its length, which is what lets it reach C unchanged.
    /// </summary>
    /// <remarks>
    /// The reason these reach <c>spa_dict</c> without transcoding is that a <c>u8</c> literal's
    /// representation carries a NUL beyond its logical length, so a pointer to one is already a
    /// valid C string. Nothing in the type system says so, and a change in how the generator emits
    /// them would break every native call at once, silently, by passing a string that runs on into
    /// whatever follows it.
    /// </remarks>
    [TestMethod]
    public void AGeneratedSpan_IsNulTerminatedForC()
    {
        Assert.AreEqual((byte)0, After(NativeConstants.PW_KEY_NODE_NAME));
        Assert.AreEqual((byte)0, After(NativeConstants.PW_TYPE_INTERFACE_Node));
    }

    /// <summary>The keys are well formed: a property name with whitespace or a NUL in it is a bug.</summary>
    [TestMethod]
    public void EveryStringKey_IsAPlausiblePropertyName()
    {
        Dictionary<string, string> keys = StringKeys();
        Assert.IsGreaterThan(250, keys.Count, $"only {keys.Count} keys were generated");

        foreach ((string name, string value) in keys)
        {
            Assert.AreNotEqual(0, value.Length, $"{name} is empty");
            Assert.IsFalse(
                value.Contains('\0', StringComparison.Ordinal),
                $"{name} contains a NUL"
            );
            Assert.DoesNotContain(
                char.IsWhiteSpace,
                value,
                $"{name} contains whitespace: '{value}'"
            );
        }
    }

    /// <summary>Every <c>ReadOnlySpan&lt;byte&gt;</c> constant on <c>NativeConstants</c>, by name.</summary>
    /// <remarks>
    /// A span cannot be boxed, so <see cref="PropertyInfo.GetValue(object)"/> throws on these. The
    /// getter is bound as a delegate and the result copied out instead.
    /// </remarks>
    // ! The members were chosen by having one.
    private static List<(string Name, byte[] Utf8)> NativeSpans() =>
        [
            .. typeof(NativeConstants)
                .GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .Where(p => p.PropertyType == typeof(ReadOnlySpan<byte>))
                .OrderBy(p => p.Name, StringComparer.Ordinal)
                .Select(p =>
                    (
                        p.Name,
                        (
                            (SpanGetter)
                                Delegate.CreateDelegate(
                                    typeof(SpanGetter),
                                    p.GetGetMethod(nonPublic: true)!
                                )
                        )()
                            .ToArray()
                    )
                ),
        ];

    // ! The members were chosen by having one.
    private static Dictionary<string, string> StringKeys() =>
        typeof(PipeWireKeys)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .ToDictionary(
                f => f.Name,
                f => (string)f.GetRawConstantValue()!,
                StringComparer.Ordinal
            );

    // The byte behind a literal, which the compiler puts there for native readers.
    private static byte After(ReadOnlySpan<byte> literal)
    {
        unsafe
        {
            fixed (byte* p = literal)
            {
                return p[literal.Length];
            }
        }
    }
}
