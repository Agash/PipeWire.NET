namespace PipeWire.NET.Interop;

/// <summary>What the result of a SPA method says, which the headers have as macros with parameters.</summary>
/// <remarks>
/// A method that only sends a request returns the request's sequence with <c>SPA_ASYNC_BIT</c> set. The outcome comes later,
/// with the same sequence.
/// </remarks>
internal static class SpaResult
{
    /// <summary><c>SPA_RESULT_IS_ASYNC</c>.</summary>
    internal static bool IsPending(int result) =>
        (result & NativeConstants.SPA_ASYNC_MASK) == NativeConstants.SPA_ASYNC_BIT;

    /// <summary><c>SPA_RESULT_ASYNC_SEQ</c>: the sequence, with or without the bit.</summary>
    internal static int Sequence(int result) => result & NativeConstants.SPA_ASYNC_SEQ_MASK;
}
