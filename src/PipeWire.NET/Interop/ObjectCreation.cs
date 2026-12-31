#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PipeWire.NET.Interop;

/// <summary>An object being made by one of the daemon's factories.</summary>
/// <remarks>
/// Two answers have to arrive. The proxy's <c>bound</c> event gives the object its id. A round trip after it proves that the
/// registry has announced the object, with the properties <c>bound</c> does not have: a link's ends, for one.
/// </remarks>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1031",
    Justification = "An exception that leaves a native callback ends the process, so what the callback raised is recorded instead."
)]
internal sealed class ObjectCreation : CoreRequest
{
    // SAFETY: the names are pinned for the call, the callbacks are static functions, and the user data is a handle
    // that is freed after the listener is removed.
    private readonly Action<uint> _onBound;
    private readonly TaskCompletionSource<uint> _bound = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );
    private readonly TaskCompletionSource _announced = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    // All under the loop lock.
    private uint _proxyId = NativeConstants.SPA_ID_INVALID;
    private int _created;
    private int? _barrier;
    private int _lastResult;
    private string? _lastMessage;

    private ObjectCreation(PipeWireContext context, Action<uint> onBound)
        : base(context) => _onBound = onBound;

    /// <summary>Creates an object and waits until the registry has been told about it.</summary>
    /// <param name="context">The connection.</param>
    /// <param name="factoryName">The factory that makes the object, ending in a zero.</param>
    /// <param name="interfaceType">The interface of the object, ending in a zero.</param>
    /// <param name="interfaceVersion">The version of the interface.</param>
    /// <param name="properties">What the factory is told.</param>
    /// <param name="onBound">
    /// Called on the loop thread with the id of the object, before the loop dispatches anything else about it.
    /// </param>
    /// <param name="cancellationToken">Abandons the wait and destroys the object.</param>
    /// <returns>The id of the object, and its proxy.</returns>
    internal static Task<(uint Id, PipeWireProxyHandle Proxy)> CreateAsync(
        PipeWireContext context,
        ReadOnlySpan<byte> factoryName,
        ReadOnlySpan<byte> interfaceType,
        uint interfaceVersion,
        IReadOnlyCollection<KeyValuePair<string, string>> properties,
        Action<uint> onBound,
        CancellationToken cancellationToken
    )
    {
        var creation = new ObjectCreation(context, onBound);
        try
        {
            PipeWireProxyHandle proxy = creation.Send(
                factoryName,
                interfaceType,
                interfaceVersion,
                properties
            );
            return creation.CompleteAsync(proxy, cancellationToken);
        }
        catch
        {
            creation.Dispose();
            throw;
        }
    }

    /// <inheritdoc/>
    private protected override void OnDone(int sequence)
    {
        if (sequence == _barrier)
        {
            _announced.TrySetResult();
        }
        else if (sequence == _created)
        {
            // Events are ordered, so an object that was created is bound by now.
            _bound.TrySetException(
                new PipeWireRequestRefusedException(
                    "create",
                    _lastResult != 0 ? _lastResult : -NativeLibc.EINVAL,
                    objectId: null,
                    _lastMessage ?? "the daemon did not create the object"
                )
            );
        }
    }

    /// <inheritdoc/>
    private protected override void OnError(uint id, int sequence, int result, string? message)
    {
        if (id == _proxyId)
        {
            Fail(new PipeWireRequestRefusedException("create", result, id, message));
            return;
        }

        // About something else, or the refusal of an object that never got a proxy on the daemon's side. Only that the object
        // is not there afterwards tells, so this is no more than the reason to give then.
        _lastResult = result;
        _lastMessage = message;
    }

    /// <inheritdoc/>
    private protected override void Fail(Exception exception)
    {
        _bound.TrySetException(exception);

        // Observed here: a creation that fails before its object is bound does not get to this wait.
        if (_announced.TrySetException(exception))
        {
            _ = _announced.Task.Exception;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnBound(void* data, uint globalId)
    {
        unsafe
        {
            if (GCHandle.FromIntPtr((nint)data).Target is not ObjectCreation self)
            {
                return;
            }

            try
            {
                self._onBound(globalId);
                self._bound.TrySetResult(globalId);
            }
            catch (Exception exception)
            {
                self.Fail(exception);
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnProxyError(void* data, int seq, int result, sbyte* message)
    {
        unsafe
        {
            if (GCHandle.FromIntPtr((nint)data).Target is not ObjectCreation self)
            {
                return;
            }

            try
            {
                self.Fail(
                    new PipeWireRequestRefusedException(
                        "create",
                        result,
                        objectId: null,
                        DaemonText.String(message)
                    )
                );
            }
            catch (Exception exception)
            {
                self.Fail(exception);
            }
        }
    }

    private PipeWireProxyHandle Send(
        ReadOnlySpan<byte> factoryName,
        ReadOnlySpan<byte> interfaceType,
        uint interfaceVersion,
        IReadOnlyCollection<KeyValuePair<string, string>> properties
    )
    {
        var dictionary = new NativeDictionary(properties);
        using (Context.Lock())
        {
            Listen();
            unsafe
            {
                pw_proxy* native;
                fixed (byte* factory = factoryName)
                fixed (byte* type = interfaceType)
                {
                    native = (pw_proxy*)
                        Native.pw_core_create_object(
                            Context.CoreHandle,
                            (sbyte*)factory,
                            (sbyte*)type,
                            interfaceVersion,
                            dictionary.Pointer,
                            0
                        );
                }

                GC.KeepAlive(dictionary);
                if (native is null)
                {
                    throw new PipeWireInteropException("pw_core_create_object", -NativeLibc.ENOMEM);
                }

                var proxy = new PipeWireProxyHandle(native, Context.LoopOwner, Context.CoreOwner);
                try
                {
                    var events = (pw_proxy_events*)
                        proxy.AllocateListener((nuint)sizeof(pw_proxy_events), out spa_hook* hook);
                    events->version = NativeConstants.PW_VERSION_PROXY_EVENTS;
                    events->bound = &OnBound;
                    events->error = &OnProxyError;
                    Native.pw_proxy_add_listener(
                        native,
                        hook,
                        events,
                        proxy.CreateCallbackData(this)
                    );
                    _proxyId = Native.pw_proxy_get_id(native);
                    _created = Synchronize();
                    return proxy;
                }
                catch
                {
                    proxy.Dispose();
                    throw;
                }
            }
        }
    }

    private async Task<(uint Id, PipeWireProxyHandle Proxy)> CompleteAsync(
        PipeWireProxyHandle proxy,
        CancellationToken cancellationToken
    )
    {
        using (this)
        {
            try
            {
                await WaitAsync(_bound.Task, cancellationToken).ConfigureAwait(false);
                using (Context.Lock())
                {
                    _barrier = Synchronize();
                }

                await WaitAsync(_announced.Task, cancellationToken).ConfigureAwait(false);
                return (await _bound.Task.ConfigureAwait(false), proxy);
            }
            catch
            {
                proxy.Dispose();
                throw;
            }
        }
    }
}
