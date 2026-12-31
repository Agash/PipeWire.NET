using System.Diagnostics.CodeAnalysis;

namespace PipeWire.NET.Tests;

/// <summary>Collections a test asks for, to see what happens to what nobody disposed.</summary>
[SuppressMessage(
    "ApiDesign",
    "RS0030",
    Justification = "What finalizers do, and what a collection frees, is what these tests are about."
)]
internal static class Garbage
{
    /// <summary>Queues the finalizers of everything unreachable, without waiting for them.</summary>
    public static void Collect() => GC.Collect();

    /// <summary>Runs the finalizers of everything unreachable and frees what they released.</summary>
    public static void CollectAndFinalize()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }
}
