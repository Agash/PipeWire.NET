#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
namespace PipeWire.NET.Interop;

/// <summary>Runs a function where it cannot meet the callbacks of a loop.</summary>
internal static class LoopCalls
{
    // SAFETY: the function is static, and the call waits until it has run.

    /// <summary>Runs a function on the calling thread while the loop runs nothing.</summary>
    /// <remarks>
    /// How state that a realtime callback reads is changed: audioconvert sets the areas of its ports this way
    /// (<c>do_set_port_io</c>).
    /// </remarks>
    /// <param name="loop">The loop, which may be null.</param>
    /// <param name="function">What to run.</param>
    /// <param name="userData">What it gets last.</param>
    /// <returns>What the function returned, or EOPNOTSUPP when the loop cannot do this or there is none.</returns>
    /// <safety>The loop exists, and the function accepts what it is given and lets no exception out.</safety>
    internal static unsafe int Locked(
        pw_loop* loop,
        delegate* unmanaged[Cdecl]<spa_loop*, bool, uint, void*, nuint, void*, int> function,
        void* userData
    )
    {
        unsafe
        {
            return loop is null || loop->loop is null
                ? -NativeLibc.EOPNOTSUPP
                : Native.spa_loop_locked(
                    loop->loop,
                    function,
                    NativeConstants.SPA_ID_INVALID,
                    data: null,
                    size: 0,
                    userData
                );
        }
    }

    /// <summary>Runs a function on the loop's thread, after everything queued before it, and waits for its end.</summary>
    /// <param name="loop">The loop, which may be null.</param>
    /// <param name="function">What to run.</param>
    /// <returns>What the function returned, or EOPNOTSUPP when the loop cannot do this or there is none.</returns>
    /// <safety>The loop exists, and the function accepts what it is given and lets no exception out.</safety>
    internal static unsafe int Invoke(
        pw_loop* loop,
        delegate* unmanaged[Cdecl]<spa_loop*, bool, uint, void*, nuint, void*, int> function
    )
    {
        unsafe
        {
            return loop is null || loop->loop is null
                ? -NativeLibc.EOPNOTSUPP
                : Native.spa_loop_invoke(
                    loop->loop,
                    function,
                    NativeConstants.SPA_ID_INVALID,
                    data: null,
                    size: 0,
                    block: true,
                    user_data: null
                );
        }
    }
}
