#pragma warning disable RS0030 // The rule holds for every type of the assembly, including ones added later.
using System.Reflection;

namespace PipeWire.NET.Tests;

/// <summary>
/// What the packages offer. The documentation's own claims are checked by compiling them, in
/// <see cref="DocumentationExampleTests"/>.
/// </summary>
[TestClass]
public sealed class PublicSurfaceTests : PipeWireTestBase
{
    private static readonly Assembly[] _shipped =
    [
        typeof(Graph.PipeWireRegistry).Assembly,
        typeof(Media.PipeWireAudioCapture).Assembly,
    ];

    [TestMethod]
    public void EveryPublicControl_CanBeObtainedFromSomewhereInThePublicSurface()
    {
        // A public type with no factory reachable from the surface cannot be obtained by any
        // caller, and the compiler has no opinion about that.
        var factories = new HashSet<string>(StringComparer.Ordinal);

        foreach (Assembly assembly in _shipped)
        {
            foreach (Type type in assembly.GetExportedTypes())
            {
                foreach (
                    MethodInfo method in type.GetMethods(
                        BindingFlags.Public
                            | BindingFlags.Instance
                            | BindingFlags.Static
                            | BindingFlags.DeclaredOnly
                    )
                )
                {
                    factories.Add(Unwrap(method.ReturnType).Name);
                }

                foreach (
                    PropertyInfo property in type.GetProperties(
                        BindingFlags.Public
                            | BindingFlags.Instance
                            | BindingFlags.Static
                            | BindingFlags.DeclaredOnly
                    )
                )
                {
                    factories.Add(Unwrap(property.PropertyType).Name);
                }
            }
        }

        var unreachable = new List<string>();

        foreach (Assembly assembly in _shipped)
        {
            foreach (Type type in assembly.GetExportedTypes())
            {
                // Every bound-object type, identified by what makes it one: an internal static
                // Bind and no public constructor.
                if (type.GetConstructors(BindingFlags.Public | BindingFlags.Instance).Length > 0)
                {
                    continue;
                }

                if (type.GetMethod("Bind", BindingFlags.Static | BindingFlags.NonPublic) is null)
                {
                    continue;
                }

                if (!factories.Contains(type.Name))
                {
                    unreachable.Add(type.Name);
                }
            }
        }

        Assert.IsEmpty(
            unreachable,
            "these public types cannot be obtained from anywhere in the public surface: "
                + string.Join(", ", unreachable)
        );
    }

    internal static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PipeWire.NET.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.IsNotNull(dir, "could not find the repository root from the test output directory");
        return dir.FullName;
    }

    /// <summary>Looks through Task, ValueTask and Nullable to the type actually handed back.</summary>
    private static Type Unwrap(Type type)
    {
        while (type.IsGenericType)
        {
            Type definition = type.GetGenericTypeDefinition();
            if (
                definition != typeof(Task<>)
                && definition != typeof(ValueTask<>)
                && definition != typeof(Nullable<>)
            )
            {
                break;
            }

            type = type.GetGenericArguments()[0];
        }

        return type;
    }
}
