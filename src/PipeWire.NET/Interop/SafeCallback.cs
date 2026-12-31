namespace PipeWire.NET.Interop;

/// <summary>
/// Raises events from the PipeWire loop thread, so that a handler that throws neither ends the process nor keeps the
/// others from being called.
/// </summary>
/// <remarks>
/// The loop thread is inside a native callback, and an exception that leaves one aborts the process.
/// </remarks>
internal static class SafeCallback
{
    /// <summary>Calls each handler of an event without arguments.</summary>
    /// <param name="handlers">The event, or null when nobody listens.</param>
    /// <param name="sender">The object that raises it.</param>
    /// <param name="onFault">Records what a handler threw. Must not throw itself.</param>
    internal static void Raise(EventHandler? handlers, object sender, Action<Exception> onFault)
    {
        if (handlers is null)
            return;

        foreach (EventHandler handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler(sender, EventArgs.Empty);
            }
#pragma warning disable CA1031 // An exception that leaves a native callback ends the process; the caller records it.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                onFault(exception);
            }
        }
    }

    /// <summary>Calls each handler of an event.</summary>
    /// <typeparam name="T">What the event carries.</typeparam>
    /// <param name="handlers">The event, or null when nobody listens.</param>
    /// <param name="sender">The object that raises it.</param>
    /// <param name="value">What the event carries.</param>
    /// <param name="onFault">Records what a handler threw. Must not throw itself.</param>
    internal static void Raise<T>(
        EventHandler<T>? handlers,
        object sender,
        T value,
        Action<Exception> onFault
    )
    {
        if (handlers is null)
            return;

        foreach (EventHandler<T> handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler(sender, value);
            }
#pragma warning disable CA1031 // An exception that leaves a native callback ends the process; the caller records it.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                onFault(exception);
            }
        }
    }
}
