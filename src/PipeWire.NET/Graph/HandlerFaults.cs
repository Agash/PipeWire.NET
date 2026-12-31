namespace PipeWire.NET.Graph;

/// <summary>What handlers threw on a processing thread, where logging would itself cause an xrun.</summary>
internal sealed class HandlerFaults
{
    private Exception? _last;
    private long _count;

    /// <summary>Gets the newest exception, null when there was none.</summary>
    internal Exception? Last => Volatile.Read(ref _last);

    /// <summary>Gets how many there were.</summary>
    internal long Count => Interlocked.Read(ref _count);

    /// <summary>Takes in an exception.</summary>
    /// <param name="exception">What a handler threw.</param>
    internal void Record(Exception exception)
    {
        // The exception before the count that announces it: whoever sees the new count finds its exception.
        Volatile.Write(ref _last, exception);
        Interlocked.Increment(ref _count);
    }
}
