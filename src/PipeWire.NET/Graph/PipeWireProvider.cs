using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Graph;

/// <summary>An object of the graph that lives in this process: a node, a device or a metadata store other clients use.</summary>
/// <remarks>
/// <para>
/// A provider is created, given its handlers and first values, and then published. From then on other clients see it, and
/// what they ask of it arrives here.
/// </para>
/// <para>
/// Dispose it to take the object out of the graph. One an application drops without disposing it stops answering at some
/// point and disappears.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
public abstract partial class PipeWireProvider : IDisposable, IAsyncDisposable
{
    private readonly ILogger _logger;

    private Task _teardown = Task.CompletedTask;
    private int _disposed;

    private protected PipeWireProvider(PipeWireContext context, string name)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(name);
        Context = context;
        Name = name;
        _logger = context.LoggerFactory.CreateLogger(GetType());
    }

    /// <summary>Gets the name other clients find the object by.</summary>
    public string Name { get; }

    /// <summary>Gets a value indicating whether the object has been published.</summary>
    public bool IsPublished => Handle is not null;

    private protected PipeWireContext Context { get; }

    private protected bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Gets what keeps the object in the graph, null until it is published.</summary>
    private protected PipeWireObjectHandle? Handle { get; private set; }

    /// <summary>Puts the object into the graph and waits until the daemon has it, so other clients can find it.</summary>
    /// <param name="cancellationToken">Abandons the wait. The object may be in the graph; disposing takes it out.</param>
    /// <exception cref="InvalidOperationException">The context is not started, or the object is already published.</exception>
    /// <exception cref="ObjectDisposedException">The provider or its context has been disposed.</exception>
    /// <exception cref="PipeWireException">PipeWire refused the object.</exception>
    public async Task PublishAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        using (Context.Lock())
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (Handle is not null)
            {
                throw new InvalidOperationException($"'{Name}' is already published.");
            }

            if (Context.CoreOwner is null)
            {
                throw new InvalidOperationException("Start the context before publishing on it.");
            }

            Handle = CreateNative();
            OnPublished();
        }

        LogPublished(GetType().Name, Name);
        await CoreSync.RoundTripAsync(Context, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Takes the object out of the graph.</summary>
    /// <remarks>On the loop thread, in a handler for example, it goes once the handler has returned.</remarks>
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Takes the object out of the graph and waits until it is gone here.</summary>
    /// <returns>A task that ends once the native object is destroyed.</returns>
    public ValueTask DisposeAsync()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
        return new ValueTask(_teardown);
    }

    /// <summary>Takes the object out of the graph.</summary>
    /// <param name="disposing">Whether <see cref="Dispose()"/> called this.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (!disposing || Interlocked.Exchange(ref _disposed, 1) != 0 || Handle is not { } handle)
        {
            return;
        }

        // On the loop thread the daemon library may be inside a call to the object right now. Another thread waits for the
        // loop's lock, which it gets when that call is over.
        if (Context.IsOnLoopThread)
        {
            _teardown = Task.Run(handle.Dispose);
        }
        else
        {
            handle.Dispose();
        }
    }

    /// <summary>Makes the native object and publishes it, under the loop's lock.</summary>
    private protected abstract PipeWireObjectHandle CreateNative();

    /// <summary>Called once the object is published, still under the lock.</summary>
    private protected virtual void OnPublished() { }

    [LoggerMessage(
        EventId = 1430,
        Level = LogLevel.Information,
        Message = "published {Provider} '{Name}'"
    )]
    private partial void LogPublished(string provider, string name);
}
