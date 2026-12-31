#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.InteropServices;

namespace PipeWire.NET.Media;

/// <summary>The negotiated audio format extracted from a Format pod.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct AudioFormatInfo(
    AudioSampleFormat Format,
    int SampleRate,
    int Channels
);
