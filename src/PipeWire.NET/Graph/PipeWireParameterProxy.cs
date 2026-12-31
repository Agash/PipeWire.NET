#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Graph;

/// <summary>
/// A bound object whose settings are SPA parameters: a node, a device or a port.
/// </summary>
/// <remarks>
/// <para>
/// The registry reports what an object is. Parameters are what it can do and what it is currently
/// doing - a node's volume and mute, a device's profiles and routes - and reaching them needs a
/// proxy bound to that object rather than to the registry.
/// </para>
/// <para>
/// Enumerating is a request/answer exchange, not a return value: the daemon replies with one
/// <c>param</c> event per value and never says it has finished, so the end is found by round-tripping
/// the core afterwards. That is what <see cref="EnumerateParametersAsync"/> hides.
/// </para>
/// <para>
/// Writing is asynchronous and unacknowledged. A parameter the object does not support is dropped
/// silently, which is why <see cref="SetParameterAsync"/> confirms by reading back rather than by
/// trusting the call.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
public abstract class PipeWireParameterProxy : PipeWireProxy
{
    // SAFETY: the callbacks are static functions, what PipeWire hands them is valid for the call, and the user
    // data is a handle that is freed after the listener is removed. A call reaches the proxy under the loop's
    // lock, while its handle is held, and strings and pods are pinned for it.
    // Concurrent rather than a dictionary behind a lock, and deliberately so. A param event is
    // dispatched by the loop thread with the loop lock already held, so anything it waits on must
    // never be held by a thread that is itself waiting for the loop lock.
    private readonly ConcurrentDictionary<int, List<SpaObject>> _answers = new();

    // The array reference, not the ImmutableArray wrapping it. A struct assignment has no atomicity
    // guarantee and cannot be published with Volatile; the single reference inside it can.
    private PipeWireParameterInfo[] _parameters = [];
    private int _nextTag;

    private protected PipeWireParameterProxy(PipeWireContext context, uint id, ILogger logger)
        : base(context, id, logger) { }

    /// <summary>
    /// Which parameters this object has, and whether each may be read or written.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Worth checking before enumerating. Asking for a parameter an object does not have is an
    /// error the daemon reports, not an empty answer.
    /// </para>
    /// </remarks>
    public ImmutableArray<PipeWireParameterInfo> Parameters =>
        ImmutableCollectionsMarshal.AsImmutableArray(Volatile.Read(ref _parameters));

    /// <summary>Whether this object has a parameter, and it may be read.</summary>
    /// <param name="parameter">The parameter to look for.</param>
    public bool CanRead(SpaParamType parameter)
    {
        foreach (PipeWireParameterInfo info in Parameters)
        {
            if (info.Parameter == parameter)
                return info.CanRead;
        }

        return false;
    }

    /// <summary>Whether this object has a parameter, and it may be written.</summary>
    /// <param name="parameter">The parameter to look for.</param>
    public bool CanWrite(SpaParamType parameter)
    {
        foreach (PipeWireParameterInfo info in Parameters)
        {
            if (info.Parameter == parameter)
                return info.CanWrite;
        }

        return false;
    }

    /// <summary>Raised when the daemon re-describes the object.</summary>
    /// <remarks>
    /// Fires when a device switches profile, or a node gains ports - anything that changes what the
    /// object is. Handlers run on the PipeWire loop thread.
    /// </remarks>
    public event EventHandler? InfoChanged;

    /// <summary>Raised when a subscribed parameter changes.</summary>
    /// <remarks>
    /// Only fires for parameters passed to <see cref="SubscribeParameters"/>. Handlers run on the
    /// PipeWire loop thread; one that throws is reported and does not stop the others.
    /// </remarks>
    public event EventHandler<SpaObject>? ParameterChanged;

    /// <summary>
    /// A number to hand to <c>enum_params</c>. Only for tracing: the protocol does not echo it.
    /// </summary>
    private int NextRequestTag() =>
        Interlocked.Increment(ref _nextTag) & NativeConstants.SPA_ASYNC_SEQ_MASK;

    /// <summary>Dispatches this interface's <c>enum_params</c>.</summary>
    private protected abstract unsafe int EnumParamsNative(
        void* proxy,
        int seq,
        uint id,
        uint start,
        uint num,
        spa_pod* filter
    );

    /// <summary>Dispatches this interface's <c>set_param</c>.</summary>
    private protected abstract unsafe int SetParamNative(
        void* proxy,
        uint id,
        uint flags,
        spa_pod* param
    );

    /// <summary>Dispatches this interface's <c>subscribe_params</c>.</summary>
    private protected abstract unsafe int SubscribeParamsNative(void* proxy, uint* ids, uint count);

    /// <summary>
    /// Reads every value of one parameter that matches a filter object.
    /// </summary>
    /// <param name="parameter">Which parameter to read, such as <see cref="SpaParamType.Profile"/>.</param>
    /// <param name="filter">
    /// An object whose scalar properties constrain the results: a candidate is reported only when
    /// every scalar property here equals the candidate's property with the same key. Non-scalar
    /// constraints (choices, ranges, nested objects) are not applied and leave the candidate in,
    /// erring toward a superset the caller can narrow itself; a wrong reject would lose results.
    /// </param>
    /// <param name="cancellationToken">Abandons the wait; the request itself cannot be recalled.</param>
    /// <returns>
    /// The matching values, in the order the daemon sent them. Whether the daemon or this
    /// library's own provider applies the filter depends on who serves the object; either way the
    /// answer contains only matches.
    /// </returns>
    /// <remarks>
    /// Values can arrive normalized: a daemon serving from its cache projects them through the
    /// request filter, so a plain string may come back as a fixed single-default choice. Read
    /// through choice defaults rather than asserting exact shapes.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The binding has been disposed.</exception>
    public Task<ImmutableArray<SpaObject>> EnumerateParametersAsync(
        SpaParamType parameter,
        SpaObject? filter = null,
        CancellationToken cancellationToken = default
    )
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        return EnumerateAsync(
            parameter,
            filter is null ? null : SpaPod.ToBytes(filter),
            cancellationToken
        );
    }

    private async Task<ImmutableArray<SpaObject>> EnumerateAsync(
        SpaParamType parameter,
        byte[]? filter,
        CancellationToken cancellationToken
    )
    {
        // The answers carry the number of the message that asked for them, which the call returns, and not the one it was
        // given. There is no "that was the last one": events are ordered, so a round-trip made afterwards is answered
        // once they have all arrived.
        int? key = null;
        try
        {
            await RequestAsync(
                    () =>
                    {
                        int result = RequestParameters(parameter, filter);

                        // Filed while the loop lock is held, so no answer has been dispatched yet. A result without a
                        // number means nothing was asked.
                        if (SpaResult.IsPending(result))
                        {
                            key = SpaResult.Sequence(result);
                            _answers[key.Value] = [];
                        }

                        return result;
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (key is not { } asked || !_answers.TryGetValue(asked, out List<SpaObject>? got))
                return [];

            // The list is its own lock and nothing else is taken with it, so the loop thread never waits here for long.
            lock (got)
                return [.. got];
        }
        finally
        {
            if (key is { } asked)
                _answers.TryRemove(asked, out _);
        }
    }

    private int RequestParameters(SpaParamType parameter, byte[]? filter)
    {
        using NativeCall call = Enter();
        unsafe
        {
            // Every value the object has. The number is only for tracing: the protocol does not send it on.
            fixed (byte* pod = filter)
                return EnumParamsNative(
                    call.Proxy,
                    NextRequestTag(),
                    (uint)parameter,
                    0,
                    uint.MaxValue,
                    (spa_pod*)pod
                );
        }
    }

    /// <summary>Whether a refused enumeration means the object has no such parameter.</summary>
    /// <remarks>
    /// Both "no such parameter" and "no such object" are <c>-ENOENT</c>; upstream tells them apart
    /// by where it raises them. A missing parameter is raised on the object's own resource
    /// (impl-node.c, impl-port.c, impl-device.c: "enum params id:%d (%s) failed"); an object that is
    /// gone is raised on the core by the protocol ("unknown resource %d op:%u"). Only the first is
    /// an empty answer; the second stays an error the caller can read as
    /// <see cref="PipeWireException.IsObjectGone"/>.
    /// </remarks>
    private static bool IsNoSuchParameter(PipeWireRequestRefusedException ex) =>
        ex.Result == -NativeLibc.ENOENT
        && ex.ObjectId is { } id
        && id != NativeConstants.PW_ID_CORE;

    /// <summary>
    /// Like <see cref="GetParameterAsync"/>, but an object that does not have the parameter at all
    /// answers <see langword="null"/> instead of being refused.
    /// </summary>
    /// <remarks>
    /// For the readers whose documented answer for "this object has no such setting" is empty - a
    /// MIDI node's channel map, a filter's volume - where refusing would turn an ordinary node into
    /// an error. Every other failure, including an object that is gone, still throws.
    /// </remarks>
    private protected async Task<SpaObject?> GetParameterOrNullAsync(
        SpaParamType parameter,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await GetParameterAsync(parameter, cancellationToken).ConfigureAwait(false);
        }
        catch (PipeWireRequestRefusedException ex) when (IsNoSuchParameter(ex))
        {
            // Deliberately not logged or rethrown: the object not having the parameter is the
            // answer the caller asked for, spelled as null.
            return null;
        }
    }

    /// <summary>
    /// Reads the single value of a parameter that has one, or <see langword="null"/> if it has none.
    /// </summary>
    /// <param name="parameter">Which parameter to read.</param>
    /// <param name="cancellationToken">Abandons the wait.</param>
    public async Task<SpaObject?> GetParameterAsync(
        SpaParamType parameter,
        CancellationToken cancellationToken = default
    )
    {
        ImmutableArray<SpaObject> all = await EnumerateParametersAsync(
                parameter,
                cancellationToken: cancellationToken
            )
            .ConfigureAwait(false);
        return all.IsDefaultOrEmpty ? null : all[0];
    }

    /// <summary>
    /// Writes a parameter.
    /// </summary>
    /// <param name="parameter">Which parameter to write.</param>
    /// <param name="value">The value, which must be an object pod of the matching type.</param>
    /// <param name="cancellationToken">
    /// Abandons the wait. The request is already on its way, so cancelling does not recall
    /// it: the daemon can still apply the change after this throws.
    /// </param>
    /// <remarks>
    /// Returns once the daemon has processed the write, not once it has taken effect: an object may
    /// legitimately clamp a volume or ignore a property it does not support. Read the parameter back
    /// if the resulting value matters.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    /// <exception cref="ObjectDisposedException">The binding has been disposed.</exception>
    public Task SetParameterAsync(
        SpaParamType parameter,
        SpaObject value,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(value);
        byte[] pod = SpaPod.ToBytes(value);
        return RequestAsync(() => WriteParameter(parameter, pod), cancellationToken);
    }

    private int WriteParameter(SpaParamType parameter, byte[] value)
    {
        using NativeCall call = Enter();
        unsafe
        {
            fixed (byte* pod = value)
                return SetParamNative(call.Proxy, (uint)parameter, 0, (spa_pod*)pod);
        }
    }

    private SpaParamType[] _subscribed = [];

    /// <summary>The parameters currently subscribed to, in the order they were asked for.</summary>
    /// <remarks>
    /// Empty until <see cref="SubscribeParameters"/> succeeds. The daemon keeps one set per bound
    /// object and each call replaces it, so this is the whole subscription rather than a history.
    /// </remarks>
    public ImmutableArray<SpaParamType> SubscribedParameters => [.. Volatile.Read(ref _subscribed)];

    /// <summary>Stops watching every parameter this binding had subscribed to.</summary>
    /// <remarks>
    /// The daemon takes an empty set as "watch nothing", which is the same call with no ids.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The binding has been disposed.</exception>
    public void UnsubscribeParameters() => SubscribeParameters();

    /// <summary>
    /// Asks the daemon to raise <see cref="ParameterChanged"/> whenever one of these parameters
    /// changes, rather than only when asked.
    /// </summary>
    /// <param name="parameters">The parameters to watch. Replaces any previous subscription.</param>
    /// <exception cref="ObjectDisposedException">The binding has been disposed.</exception>
    public void SubscribeParameters(params ReadOnlySpan<SpaParamType> parameters)
    {
        int result;
        using (NativeCall call = Enter())
        {
            unsafe
            {
                fixed (SpaParamType* ids = parameters)
                    result = SubscribeParamsNative(call.Proxy, (uint*)ids, (uint)parameters.Length);
            }

            if (result >= 0)
                Volatile.Write(ref _subscribed, parameters.ToArray());
        }

        if (result < 0)
            throw new PipeWireInteropException("subscribe_params", result);
    }

    /// <summary>
    /// Files one <c>param</c> event, from the loop thread.
    /// </summary>
    /// <remarks>
    /// An unsolicited event - one whose sequence number matches no request in flight - is a
    /// subscription firing, so it is raised rather than dropped. A pod that does not parse is
    /// dropped: there is nothing useful to hand a caller, and throwing here would cross a reverse
    /// P/Invoke boundary and abort the process.
    /// </remarks>
    private protected unsafe void OnParam(int seq, spa_pod* param)
    {
        unsafe
        {
            if (ForeignPod.Object(param) is not { } parsed)
            {
                return;
            }

            bool filed = _answers.TryGetValue(SpaResult.Sequence(seq), out List<SpaObject>? into);
            if (filed)
            {
                lock (into!)
                    into.Add(parsed);
            }
            else
            {
                Raise(ParameterChanged, parsed);
            }
        }
    }

    /// <summary>
    /// Files one <c>info</c> event, from the loop thread.
    /// </summary>
    /// <param name="parameters">The object's <c>spa_param_info</c> array.</param>
    /// <param name="count">How many entries it has.</param>
    private protected unsafe void OnInfo(spa_param_info* parameters, uint count)
    {
        var described = new PipeWireParameterInfo[parameters is null ? 0 : count];
        unsafe
        {
            for (uint i = 0; i < described.Length; i++)
            {
                described[i] = new PipeWireParameterInfo(
                    (SpaParamType)parameters[i].id,
                    ((SpaParamInfoFlags)parameters[i].flags & SpaParamInfoFlags.Read) != 0,
                    ((SpaParamInfoFlags)parameters[i].flags & SpaParamInfoFlags.Write) != 0
                );
            }
        }

        Volatile.Write(ref _parameters, described);

        Raise(InfoChanged);
    }
}
