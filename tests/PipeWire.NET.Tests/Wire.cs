using PipeWire.NET.Spa;

namespace PipeWire.NET.Tests;

/// <summary>Sends parameters the way they go between processes: as bytes.</summary>
internal static class Wire
{
    /// <summary>A parameter as its receiver reads it.</summary>
    /// <param name="parameter">The parameter.</param>
    internal static SpaObject Cross(SpaObject parameter)
    {
        byte[] pod = SpaPod.ToBytes(parameter);
        Assert.AreEqual(0, pod.Length % 8, "a pod ends on a boundary of eight bytes");
        Assert.IsTrue(SpaPod.TryParse(pod, out SpaValue? value), "what was written cannot be read");
        return Assert.IsInstanceOfType<SpaObject>(value);
    }
}
