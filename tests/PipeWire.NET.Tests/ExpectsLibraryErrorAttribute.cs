namespace PipeWire.NET.Tests;

/// <summary>
/// Declares that a test provokes library errors on purpose, and which ones.
/// </summary>
/// <remarks>
/// The substring is matched against the logged line. Anything a test logs at Error that it has not
/// declared fails it: a fault swallowed into a log entry otherwise passes every assertion while
/// doing nothing, which is how a parser that dropped every report it was given stayed green.
/// </remarks>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = true)]
internal sealed class ExpectsLibraryErrorAttribute(string substring) : Attribute
{
    public string Substring { get; } = substring;
}
