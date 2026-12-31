#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Graph;

/// <summary>
/// A metadata store bound for reading and writing: the daemon's shared settings.
/// </summary>
/// <remarks>
/// <para>
/// The session manager's <see langword="default"/> store says which devices new streams go to (<see cref="PipeWireDefaultDevices"/>),
/// the daemon's <c>settings</c> store holds the clock of the graph (<see cref="PipeWireClockSettings"/>).
/// </para>
/// <para>
/// Entries are plain strings, usually with a JSON value, and need none of the parameter machinery
/// nodes and devices do. A store another program serves sends its entries through the daemon, so they can
/// arrive shortly after the bind: follow <see cref="EntryChanged"/>.
/// </para>
/// <para>
/// Writing needs permission the daemon grants to a session manager, not to an ordinary client.
/// A refused write is reported on the core's error stream, which is why
/// <see cref="SetAsync"/> round-trips rather than returning as soon as the call is made.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1031",
    Justification = "An exception that leaves a native callback ends the process, so what the callback raised is recorded instead."
)]
public sealed class PipeWireMetadataProxy : PipeWireProxy
{
    // SAFETY: the callbacks are static functions, what PipeWire hands them is valid for the call, and the user
    // data is a handle that is freed after the listener is removed. A call reaches the proxy under the loop's
    // lock, while its handle is held, and strings and pods are pinned for it.

    /// <summary>The subject that means "the daemon", used for settings that are not about one object.</summary>
    public const uint SubjectCore = NativeConstants.PW_ID_CORE;

    // Replaced as a whole under _clearGate, so a reader on any thread sees a clear done or not done, never half of one.
    private volatile ImmutableDictionary<
        (uint Subject, string Key),
        PipeWireMetadataEntry
    > _entries = ImmutableDictionary<(uint Subject, string Key), PipeWireMetadataEntry>.Empty;

    private readonly MetadataReconciler _reconciler = new(TimeSpan.FromSeconds(5));

    // Bumped by every clear. A write issued before a clear must not apply after it: the local
    // apply is optimistic and can land out of order with one, which puts a cleared entry back.
    private long _epoch;

    internal PipeWireMetadataProxy(PipeWireContext context, uint id, ILogger logger)
        : base(context, id, logger) { }

    /// <summary>Raised when an entry is added, changed or removed.</summary>
    /// <remarks>
    /// A removal arrives as an entry whose value is <see langword="null"/>. Handlers run on the
    /// PipeWire loop thread; one that throws is reported and does not stop the others.
    /// </remarks>
    public event EventHandler<PipeWireMetadataEntry>? EntryChanged;

    private protected override string InterfaceType => PipeWireInterfaces.Metadata;

    private protected override uint InterfaceVersion => NativeConstants.PW_VERSION_METADATA;

    private protected override int EventsSize
    {
        get
        {
            unsafe
            {
                return sizeof(pw_metadata_events);
            }
        }
    }

    private protected override unsafe void FillEvents(void* events)
    {
        unsafe
        {
            var table = (pw_metadata_events*)events;
            table->version = NativeConstants.PW_VERSION_METADATA_EVENTS;
            table->property = &OnPropertyCallback;
        }
    }

    private protected override unsafe int AddListener(
        void* proxy,
        spa_hook* hook,
        void* events,
        void* data
    )
    {
        unsafe
        {
            return Native.pw_metadata_add_listener(
                (pw_metadata*)proxy,
                hook,
                (pw_metadata_events*)events,
                data
            );
        }
    }

    /// <summary>Every entry the store currently holds.</summary>
    public IReadOnlyCollection<PipeWireMetadataEntry> Entries => [.. _entries.Values];

    private static void ThrowIfContainsNul(string? text, string paramName)
    {
        if (text is not null && text.Contains('\0'))
            throw new ArgumentException("metadata fields cannot contain NUL bytes.", paramName);
    }

    /// <summary>The value of one entry, or <see langword="null"/> if the store has no such entry.</summary>
    /// <param name="key">The entry key, such as <c>default.audio.sink</c>.</param>
    /// <param name="subject">Which object the entry is about; <see cref="SubjectCore"/> for the daemon.</param>
    public string? Get(string key, uint subject = SubjectCore)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _entries.TryGetValue((subject, key), out PipeWireMetadataEntry? entry)
            ? entry.Value
            : null;
    }

    /// <summary>
    /// Sets an entry, or removes it when <paramref name="value"/> is <see langword="null"/>.
    /// </summary>
    /// <param name="key">The entry key.</param>
    /// <param name="value">The value, normally JSON. <see langword="null"/> removes the entry.</param>
    /// <param name="type">The value's type, or <see langword="null"/> to let the daemon decide.</param>
    /// <param name="subject">Which object the entry is about.</param>
    /// <param name="cancellationToken">
    /// Abandons the wait. The request is already on its way, so cancelling does not recall
    /// it: the daemon can still apply the change after this throws.
    /// </param>
    /// <remarks>
    /// <para>
    /// Returns once the daemon has processed the write, and <see cref="Get"/> reflects it straight
    /// away. The store's own report of the change can arrive after the sync that proves the write
    /// landed, so the value is applied locally rather than waited for.
    /// </para>
    /// <para>
    /// While writes to a key are outstanding, a report carrying one of this client's own superseded
    /// values is ignored - that is its older write catching up. A report carrying anything else is
    /// another client's change and is applied normally, so the store never goes deaf to the rest of
    /// the session.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">A field contains an embedded NUL byte.</exception>
    /// <exception cref="InvalidOperationException">The daemon refused the write.</exception>
    public async Task SetAsync(
        string key,
        string? value,
        string? type = null,
        uint subject = SubjectCore,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(key);
        ThrowIfContainsNul(key, nameof(key));
        ThrowIfContainsNul(value, nameof(value));
        ThrowIfContainsNul(type, nameof(type));
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        // Applied locally rather than waited for. The store does echo every change back, but that
        // event can be dispatched after the sync that proves the write was processed - so a read
        // straight after this call would otherwise see the old value, or none at all. Waiting for
        // the echo instead is not an option either: writing the value a key already holds is applied
        // without being echoed at all, which would hang.
        //
        // The marker goes in BEFORE the write. Set afterwards it is set too late to be matched by
        // its own echo, and then sits there permanently - silently discarding every later change
        // another client makes to the same key.
        long epoch = Volatile.Read(ref _epoch);
        MetadataReconciler.PendingWrite pending = _reconciler.NoteWrite(subject, key, type, value);

        // Whether the request actually went out decides what a failure means in the catch below.
        bool issued = false;

        // What the cache held before the optimistic apply, so a refusal can be undone.
        var applied = new PipeWireMetadataEntry(subject, key, type, value);
        PipeWireMetadataEntry? previous = null;
        bool didApply = false;

        try
        {
            // Permission is refused out of band, on the core's error stream, so the call returning
            // without a negative code proves nothing on its own - and the write has to go out with
            // the listener already attached, or a refusal answered in between is never seen.
            Task roundTrip = RequestAsync(
                () =>
                {
                    issued = true;
                    return Write(subject, key, type, value);
                },
                cancellationToken
            );

            // Raised here, not when the echo lands. A write superseded before its echo arrives
            // never gets one, and a caller should still be told about a change it made. Skipped
            // when a clear happened while this was in flight, since the clear is the later intent.
            //
            // Checked and applied under one gate, which ClearAsync also takes. Separately, the
            // check could pass against the old epoch and the apply then land after the clear had
            // emptied the store, putting a cleared entry back.
            lock (_clearGate)
            {
                if (Volatile.Read(ref _epoch) == epoch)
                {
                    _entries.TryGetValue((subject, key), out previous);
                    Apply(applied);
                    Raise(applied);
                    didApply = true;
                }
            }

            await roundTrip.ConfigureAwait(false);
            _reconciler.Settle(subject, key);
        }
        catch (PipeWireRequestRefusedException)
        {
            // A refusal, not a cancellation. The value was applied optimistically and the daemon
            // said no, so nothing will ever correct it: no echo is coming for a write that did not
            // happen, and the key reads back as the value it was refused. Cancellation deliberately
            // does not roll back - the request is already on its way and the daemon may still apply
            // it, so the optimistic value remains the better guess there.
            Rollback(subject, key, applied, previous, didApply);
            if (!issued)
                _reconciler.Forget(subject, key, pending);
            else
                _reconciler.Settle(subject, key);
            throw;
        }
        catch
        {
            // Only a write that never went out is forgotten. One that was issued and then failed,
            // which is what cancelling gives you, is still going to be echoed: the daemon was never
            // told to stop. Forgetting it makes that echo read as another client's change, so it
            // gets applied - after any newer write, which it then overwrites. A cancelled write
            // followed by a successful one leaves the cancelled value in the cache.
            //
            // Left outstanding, the record does its job: the echo is recognised as ours and, being
            // superseded by the later write, suppressed. It expires with the window if the echo
            // never comes at all.
            //
            // By identity, not by value: removing every entry with the same value would discard the
            // bookkeeping of an identical write that is still in flight.
            // Records age from acknowledgement, and a write that went out and then failed will
            // never get one. Starting the clock here is what keeps it from being kept for ever;
            // it stays recognisable for the window, which is the whole reason it was not forgotten.
            if (!issued)
                _reconciler.Forget(subject, key, pending);
            else
                _reconciler.Settle(subject, key);
            throw;
        }
    }

    /// <summary>Serialises the optimistic apply against a store-wide clear.</summary>
    private readonly Lock _clearGate = new();

    /// <summary>Undoes an optimistic apply the daemon refused.</summary>
    /// <remarks>
    /// Only when the cache still holds exactly what this write put there. A later write that
    /// succeeded, or an external change that arrived meanwhile, is the newer truth and must not be
    /// replaced by a value from before a write that never happened.
    /// </remarks>
    private void Rollback(
        uint subject,
        string key,
        PipeWireMetadataEntry applied,
        PipeWireMetadataEntry? previous,
        bool didApply
    )
    {
        if (!didApply)
            return;

        lock (_clearGate)
        {
            _entries.TryGetValue((subject, key), out PipeWireMetadataEntry? now);

            bool stillOurs = now is null
                ? applied.Value is null
                : string.Equals(now.Value, applied.Value, StringComparison.Ordinal)
                    && string.Equals(now.Type, applied.Type, StringComparison.Ordinal);

            if (!stillOurs)
                return;

            if (previous is null)
                _entries = _entries.Remove((subject, key));
            else
                _entries = _entries.SetItem((subject, key), previous);
        }

        // The subscriber was told that the value changed, so it has to be told that it changed back. Outside the gate, as
        // subscribers are the application's code.
        Raise(previous ?? new PipeWireMetadataEntry(subject, key, null, null));
    }

    private void Apply(PipeWireMetadataEntry entry)
    {
        if (entry.Value is null)
            _entries = _entries.Remove((entry.Subject, entry.Key));
        else
            _entries = _entries.SetItem((entry.Subject, entry.Key), entry);
    }

    /// <summary>Removes every entry in the store.</summary>
    /// <param name="cancellationToken">
    /// Abandons the wait. The request is already on its way, so cancelling does not recall
    /// it: the daemon can still apply the change after this throws.
    /// </param>
    /// <exception cref="InvalidOperationException">The daemon refused.</exception>
    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        await RequestAsync(ClearNative, cancellationToken).ConfigureAwait(false);

        // The bump and the emptying are one step, under the gate a write takes to apply itself, so
        // a write in flight either lands entirely before this or sees the new epoch and declines.
        // Split apart, a write can pass its epoch check against the old value and then apply into a
        // store this has already emptied, putting a cleared entry back.
        //
        // The in-flight records go too: left alone, echoes of writes issued before the clear are
        // still recognised as ours and their values go back into an emptied store.
        lock (_clearGate)
        {
            Interlocked.Increment(ref _epoch);
            _entries = _entries.Clear();
            _reconciler.Clear();
        }
    }

    private int ClearNative()
    {
        using NativeCall call = Enter();
        unsafe
        {
            return Native.pw_metadata_clear((pw_metadata*)call.Proxy);
        }
    }

    /// <summary>Gets an entry about the daemon, null when the store has none.</summary>
    internal PipeWireMetadataEntry? Find(string key) =>
        _entries.TryGetValue((SubjectCore, key), out PipeWireMetadataEntry? entry) ? entry : null;

    private int Write(uint subject, string key, string? type, string? value)
    {
        ReadOnlySpan<byte> keyUtf8 = Encoding.UTF8.GetBytes(key + '\0');
        ReadOnlySpan<byte> typeUtf8 = type is null ? default : Encoding.UTF8.GetBytes(type + '\0');
        ReadOnlySpan<byte> valueUtf8 = value is null
            ? default
            : Encoding.UTF8.GetBytes(value + '\0');

        using NativeCall call = Enter();
        unsafe
        {
            fixed (byte* k = keyUtf8)
            fixed (byte* t = typeUtf8)
            fixed (byte* v = valueUtf8)
                return Native.pw_metadata_set_property(
                    (pw_metadata*)call.Proxy,
                    subject,
                    (sbyte*)k,
                    (sbyte*)t,
                    (sbyte*)v
                );
        }
    }

    private void OnProperty(uint subject, string? key, string? type, string? value)
    {
        // Sampled at the top, before anything is decided. A clear is issued from a caller thread
        // and completes its round trip there, while this runs on the loop thread: the daemon
        // dispatches in order, but the two threads do not, so an echo that was dispatched before
        // the clear can still be executing here when the clear empties the store. Comparing the
        // epoch under the same gate the clear takes is what separates "arrived before the clear"
        // from "arrived after it", which the event itself carries no way to tell.
        long epoch = Volatile.Read(ref _epoch);

        // A null key means "every entry for this subject is gone", which is how a store reports a
        // bulk removal. Anything else is one entry set or, with a null value, removed.
        if (key is null)
        {
            // SPA_ID_INVALID means every subject, not a subject numbered 0xFFFFFFFF. Comparing it
            // to a stored subject matches nothing, so a store-wide clear would drop no entries at
            // all and the cache would keep reporting values the server no longer has.
            bool everySubject = subject == NativeConstants.SPA_ID_INVALID;

            // The server cleared them in one step and reports it with one event (impl-metadata.c,
            // clear_subjects), so every entry goes before any is reported: a listener woken by the
            // first removal must not still find the others, a state the store never had. They are
            // then reported one at a time, since a consumer that only listens would otherwise never
            // learn that the entries went.
            PipeWireMetadataEntry[] cleared;
            lock (_clearGate)
            {
                cleared =
                [
                    .. _entries.Values.Where(entry => everySubject || entry.Subject == subject),
                ];
                _entries = _entries.RemoveRange(
                    cleared.Select(entry => (entry.Subject, entry.Key))
                );
            }

            foreach (PipeWireMetadataEntry removed in cleared)
                Raise(new PipeWireMetadataEntry(removed.Subject, removed.Key, removed.Type, null));

            return;
        }

        var entry = new PipeWireMetadataEntry(subject, key, type, value);

        MetadataReconciler.EchoAction action = _reconciler.Classify(subject, key, type, value);
        if (action == MetadataReconciler.EchoAction.Drop)
            return;

        lock (_clearGate)
        {
            // A clear landed between this event being dispatched and being handled, so whatever
            // this reports is from before the store was emptied. Applying it now would put a
            // cleared entry back, and the correcting event for that never comes.
            if (Volatile.Read(ref _epoch) != epoch)
                return;

            Apply(entry);
        }

        // Outside the gate. Subscribers are user code running on the loop thread, and holding a
        // lock across them lets one that waits on anything else stall every writer.
        if (action != MetadataReconciler.EchoAction.AlreadyKnown)
            Raise(entry);
    }

    private void Raise(PipeWireMetadataEntry entry) => Raise(EntryChanged, entry);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnPropertyCallback(
        void* data,
        uint subject,
        sbyte* key,
        sbyte* type,
        sbyte* value
    )
    {
        unsafe
        {
            if (FromUserData<PipeWireMetadataProxy>(data) is not { } self)
                return 0;

            try
            {
                self.OnProperty(
                    subject,
                    DaemonText.String(key),
                    DaemonText.String(type),
                    DaemonText.String(value)
                );
            }
            catch (Exception exception)
            {
                self.OnCallbackFaulted(exception);
            }

            return 0;
        }
    }
}
