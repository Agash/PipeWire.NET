using System.Runtime.InteropServices;

namespace PipeWire.NET.Media;

/// <summary>The outcome of a timeline wait, and the errno when it did not succeed.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct SyncWait(SyncWaitOutcome Outcome, int Errno)
{
    /// <summary>Gets a value indicating whether the point was reached.</summary>
    public bool Reached => Outcome == SyncWaitOutcome.Reached;
}
