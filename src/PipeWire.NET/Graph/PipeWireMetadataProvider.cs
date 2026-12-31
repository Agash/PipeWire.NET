#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Graph;

/// <summary>
/// A metadata store this client owns and other clients can read and write.
/// </summary>
/// <remarks>
/// <para>
/// The counterpart to <see cref="PipeWireMetadataProxy"/>, which consumes somebody else's store.
/// The session's <c>"default"</c> store is shared by everything on the machine, so an application
/// with state of its own wants a store of its own rather than a key prefix in the shared one.
/// </para>
/// <para>
/// The store is implemented here: this class is the <c>pw_metadata</c> the daemon talks to, so every
/// change, from this client or any other, and every client binding the store comes through it. That is
/// also the only safe way to own a store: asking the daemon to create one through the <c>metadata</c>
/// factory produces an object the daemon then expects this client to serve, and a client that does
/// not leaves the daemon waiting on it, unresponsive to everyone.
/// </para>
/// <para>
/// Exported by default, so other clients can bind it. The export type for Metadata comes from
/// <c>libpipewire-module-metadata</c>, which <c>client.conf</c> loads into a client context unless
/// <c>module.metadata</c> is turned off.
/// </para>
/// <para>
/// <b>Changes reach every client, binding ones included.</b> The daemon's metadata module, from a
/// client binding the store until this store has answered the ping that follows the bind, passes
/// changes only to the client binding, and every client already bound misses them for good. The store
/// works around it: a change is resent, as the store then holds it, unless a round trip proved the
/// daemon had it before any bind, and changes made while a bind is in progress are held until it is
/// over. The cost is one core round trip for each burst of changes.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1003",
    Justification = "The event hands over one value, and EventHandler<T> takes any type: a class around it would only be unwrapped again."
)]
[SuppressMessage(
    "Design",
    "CA1031",
    Justification = "An exception that leaves a native callback ends the process, so what the callback raised is recorded instead."
)]
public sealed partial class PipeWireMetadataProvider : PipeWireProvider
{
    // SAFETY: the methods are static functions with the signatures of pw_metadata_methods, the object is a handle
    // that is freed after the store is withdrawn, and strings are pinned for the listeners.
    // Changes encoded on the stack up to this size; larger ones rent.
    private const int StackEncoding = 1024;

    private readonly ILogger _logger;
    private readonly bool _export;
    private readonly MetadataDelivery? _delivery;

    // Replaced as a whole under the loop lock, so a reader on any thread sees a clear done or not done.
    private volatile ImmutableDictionary<
        (uint Subject, string Key),
        PipeWireMetadataEntry
    > _entries = [];

    [SuppressMessage(
        "Usage",
        "CA2213",
        Justification = "The handle of the exported object owns it and disposes it."
    )]
    private NativeInterface? _served;
    private int _binds;

    /// <summary>Initializes a new instance of the <see cref="PipeWireMetadataProvider"/> class, an empty store.</summary>
    /// <param name="context">The context to publish on.</param>
    /// <param name="name">Its <c>metadata.name</c>.</param>
    /// <param name="export">
    /// Whether other clients can use the store. <see langword="false"/> publishes it in this client's own context only.
    /// </param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty.</exception>
    /// <remarks>
    /// Entries set before publishing are there when the first client looks. Keep one store for as long as it is needed:
    /// taking stores out of the graph and putting them back while the session manager rebuilds a device can leave the daemon
    /// with a client it never reads from again, and then it answers nobody until the session restarts.
    /// </remarks>
    public PipeWireMetadataProvider(PipeWireContext context, string name, bool export = true)
        : base(context, name)
    {
        _export = export;
        _logger = context.LoggerFactory.CreateLogger<PipeWireMetadataProvider>();
        _delivery = export
            ? new MetadataDelivery(
                context,
                name,
                EmitCurrent,
                subject => _entries.Values.All(entry => entry.Subject != subject),
                _logger
            )
            : null;
    }

    /// <summary>Raised when anyone changes an entry, including this client.</summary>
    /// <remarks>Handlers run on the PipeWire loop thread; one that throws is reported and does not stop the others.</remarks>
    public event EventHandler<PipeWireMetadataEntry>? EntryChanged;

    /// <summary>
    /// Raised when a client binds the store, once it has been sent everything the store holds.
    /// </summary>
    /// <remarks>Handlers run on the PipeWire loop thread; one that throws is reported and does not stop the others.</remarks>
    public event EventHandler? ClientBound;

    /// <summary>Gets how many times a client has bound the store.</summary>
    public int BindCount => Volatile.Read(ref _binds);

    /// <summary>Gets every entry the store currently holds.</summary>
    public IReadOnlyCollection<PipeWireMetadataEntry> Entries => [.. _entries.Values];

    /// <summary>Gets the id of the global the daemon made for this store, once it has; otherwise null.</summary>
    internal uint? ServedGlobalId => (Handle as PipeWireExportHandle)?.GlobalId;

    /// <summary>Reads one entry, or <see langword="null"/> if it is not set.</summary>
    public string? Get(string key, uint subject = PipeWireMetadataProxy.SubjectCore)
    {
        ArgumentNullException.ThrowIfNull(key);
        return _entries.TryGetValue((subject, key), out PipeWireMetadataEntry? entry)
            ? entry.Value
            : null;
    }

    /// <summary>
    /// Sets, or with a null value removes, an entry.
    /// </summary>
    /// <param name="key">The entry's key.</param>
    /// <param name="value">Its value, or <see langword="null"/> to remove it.</param>
    /// <param name="type">
    /// The value's type, such as <c>Spa:String:JSON</c>, or <see langword="null"/> for none.
    /// Null by default, matching <see cref="PipeWireMetadataProxy.SetAsync"/> and
    /// <c>pw-metadata</c>. The type takes part in echo matching, so the two halves of this library
    /// have to agree on it.
    /// </param>
    /// <param name="subject">The object the entry is about; 0 is the session itself.</param>
    /// <exception cref="ObjectDisposedException">The store has been disposed.</exception>
    public void Set(
        string key,
        string? value,
        string? type = null,
        uint subject = PipeWireMetadataProxy.SubjectCore
    )
    {
        ArgumentNullException.ThrowIfNull(key);

        // Native strings end at the first NUL while the cache keys on the whole string, so an
        // embedded NUL would file one entry here and another in the daemon and never reconcile.
        ThrowIfContainsNul(key, nameof(key));
        ThrowIfContainsNul(value, nameof(value));
        ThrowIfContainsNul(type, nameof(type));
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        // The store is this object, so the change is made here and announced before this returns.
        using (Context.Lock())
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            Change(subject, key, type, value);
        }
    }

    /// <summary>Removes every entry.</summary>
    /// <remarks>
    /// One announcement per subject the store holds, not one per entry, inside one hold of the loop
    /// lock, so no reader observes the store half-cleared.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The store has been disposed.</exception>
    public void Clear()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        using (Context.Lock())
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            ClearAll();
        }
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Context.ServedStores.TryRemove(this, out _);
        }

        base.Dispose(disposing);
    }

    /// <inheritdoc/>
    private protected override PipeWireObjectHandle CreateNative()
    {
        unsafe
        {
            var served = new NativeInterface(
                NativeConstants.PW_TYPE_INTERFACE_Metadata,
                NativeConstants.PW_VERSION_METADATA,
                (nuint)sizeof(pw_metadata_methods),
                this
            );
            var methods = (pw_metadata_methods*)served.Methods;
            methods->version = NativeConstants.PW_VERSION_METADATA_METHODS;
            methods->add_listener = &OnAddListener;
            methods->set_property = &OnSetProperty;
            methods->clear = &OnClear;
            try
            {
                _served = served;

                // The properties become the global's, and metadata.name there is how other clients find it.
                KeyValuePair<string, string>[] properties = [new(PipeWireKeys.MetadataName, Name)];
                return _export
                    ? PipeWireExportHandle.Export(
                        Context,
                        NativeConstants.PW_TYPE_INTERFACE_Metadata,
                        served.Pointer,
                        properties,
                        served
                    )
                    : Register(served, properties);
            }
            catch
            {
                _served = null;
                served.Dispose();
                throw;
            }
        }
    }

    /// <inheritdoc/>
    private protected override void OnPublished()
    {
        if (_export)
        {
            Context.ServedStores.TryAdd(this, 0);
        }
    }

    private static void ThrowIfContainsNul(string? text, string paramName)
    {
        if (text?.Contains('\0', StringComparison.Ordinal) is true)
        {
            throw new ArgumentException("metadata fields cannot contain NUL bytes.", paramName);
        }
    }

    private static int Utf8Length(string? text) =>
        text is null ? 0 : Encoding.UTF8.GetByteCount(text) + 1;

    private static void Encode(string? text, Span<byte> into)
    {
        if (text is null)
        {
            return;
        }

        int written = Encoding.UTF8.GetBytes(text, into);
        into[written] = 0;
    }

    // The methods of the interface. Called on the loop thread, with the loop's lock held.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnAddListener(
        void* obj,
        spa_hook* hook,
        pw_metadata_events* events,
        void* data
    )
    {
        unsafe
        {
            PipeWireMetadataProvider? self = NativeInterface.Owner<PipeWireMetadataProvider>(obj);
            if (self is null || self.IsDisposed || hook is null || events is null)
            {
                return -NativeLibc.EINVAL;
            }

            try
            {
                if (self._served is not { } served)
                {
                    return -NativeLibc.EINVAL;
                }

                // As libpipewire's own store does (impl_add_listener), the new listener alone is sent everything there is.
                served.AddListener(hook, events, data, () =>
                {
                    foreach (PipeWireMetadataEntry entry in self._entries.Values)
                    {
                        self.Emit(entry.Subject, entry.Key, entry.Type, entry.Value);
                    }
                });

                // The listeners the store adds itself while it is published come first; any after are a
                // client binding it.
                if (self.IsPublished)
                {
                    Interlocked.Increment(ref self._binds);
                    self._delivery?.OnBinding();
                    SafeCallback.Raise(self.ClientBound, self, ex =>
                        self.LogHandlerFaulted(self.Name, ex)
                    );
                }

                return 0;
            }
            catch (Exception ex)
            {
                // A native callback frame: an escaping exception aborts the process.
                self.LogDispatchFailed(ex);
                return -NativeLibc.EIO;
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnSetProperty(
        void* obj,
        uint subject,
        sbyte* key,
        sbyte* type,
        sbyte* value
    )
    {
        unsafe
        {
            PipeWireMetadataProvider? self = NativeInterface.Owner<PipeWireMetadataProvider>(obj);
            if (self is null || self.IsDisposed)
            {
                return 0;
            }

            try
            {
                self.Change(
                    subject,
                    DaemonText.String(key),
                    DaemonText.String(type),
                    DaemonText.String(value)
                );
            }
            catch (Exception ex)
            {
                self.LogDispatchFailed(ex);
            }
        }

        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnClear(void* obj)
    {
        unsafe
        {
            PipeWireMetadataProvider? self = NativeInterface.Owner<PipeWireMetadataProvider>(obj);
            if (self is null || self.IsDisposed)
            {
                return 0;
            }

            try
            {
                self.ClearAll();
            }
            catch (Exception ex)
            {
                self.LogDispatchFailed(ex);
            }
        }

        return 0;
    }

    // pw_metadata_emit_property: to every listener on the list, safe against one removing itself. The
    // strings are encoded once, on the stack when they fit.
    private void Emit(uint subject, string? key, string? type, string? value)
    {
        if (_served is not { } served)
        {
            return;
        }

        int keyBytes = Utf8Length(key);
        int typeBytes = Utf8Length(type);
        int valueBytes = Utf8Length(value);
        int total = keyBytes + typeBytes + valueBytes;
        byte[]? rented = total <= StackEncoding ? null : ArrayPool<byte>.Shared.Rent(total);
        Span<byte> buffer = rented is null ? stackalloc byte[StackEncoding] : rented;
        try
        {
            Encode(key, buffer);
            Encode(type, buffer[keyBytes..]);
            Encode(value, buffer[(keyBytes + typeBytes)..]);
            unsafe
            {
                fixed (byte* text = buffer)
                {
                    sbyte* k = key is null ? null : (sbyte*)text;
                    sbyte* t = type is null ? null : (sbyte*)(text + keyBytes);
                    sbyte* v = value is null ? null : (sbyte*)(text + keyBytes + typeBytes);
                    foreach (spa_hook* hook in SpaHookList.Walk(served.Listeners))
                    {
                        var events = (pw_metadata_events*)hook->cb.funcs;
                        if (events is not null && events->property is not null)
                        {
                            events->property(hook->cb.data, subject, k, t, v);
                        }
                    }
                }
            }
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    // A global in this client's own context, with this store behind it in place of libpipewire's.
    private PipeWireImplMetadataHandle Register(
        NativeInterface served,
        KeyValuePair<string, string>[] properties
    )
    {
        ReadOnlySpan<byte> name = Encoding.UTF8.GetBytes(Name + '\0');
        unsafe
        {
            pw_impl_metadata* metadata;
            fixed (byte* pinned = name)
            {
                metadata = Native.pw_context_create_metadata(
                    Context.ContextHandle,
                    (sbyte*)pinned,
                    NativeDictionary.CopyToProperties(properties),
                    user_data_size: 0
                );
            }

            if (metadata is null)
            {
                throw new PipeWireInteropException(
                    "pw_context_create_metadata",
                    -NativeLibc.ENOMEM
                );
            }

            try
            {
                int result = Native.pw_impl_metadata_set_implementation(
                    metadata,
                    (pw_metadata*)served.Pointer
                );
                if (result < 0)
                {
                    throw new PipeWireInteropException(
                        "pw_impl_metadata_set_implementation",
                        result
                    );
                }

                result = Native.pw_impl_metadata_register(
                    metadata,
                    NativeDictionary.CopyToProperties(properties)
                );
                return result < 0
                    ? throw new PipeWireInteropException("pw_impl_metadata_register", result)
                    : new PipeWireImplMetadataHandle(metadata, Context.LoopOwner, served);
            }
            catch
            {
                Native.pw_impl_metadata_destroy(metadata);
                throw;
            }
        }
    }

    // - The store, under the loop lock -
    //
    // The semantics are libpipewire's own implementation's (impl-metadata.c): a change is announced
    // only when it changes something, a removal carries no type, a key-less change clears a subject
    // and is announced once for it, and a clear does that for every subject.
    private void Change(uint subject, string? key, string? type, string? value)
    {
        if (key is null)
        {
            ClearSubject(subject);
            return;
        }

        bool exists = _entries.TryGetValue((subject, key), out PipeWireMetadataEntry? current);
        PipeWireMetadataEntry entry;
        if (value is null)
        {
            if (!exists)
            {
                return;
            }

            _entries = _entries.Remove((subject, key));
            entry = new PipeWireMetadataEntry(subject, key, Type: null, Value: null);
        }
        else
        {
            type ??= current?.Type;
            // ! Set when the entry exists.
            if (exists && current!.Type == type && current.Value == value)
            {
                return;
            }

            entry = new PipeWireMetadataEntry(subject, key, type, value);
            _entries = _entries.SetItem((subject, key), entry);
        }

        Raise(entry);
        Announce(subject, key);
    }

    private void ClearSubject(uint subject)
    {
        PipeWireMetadataEntry[] cleared =
        [
            .. _entries.Values.Where(entry => entry.Subject == subject),
        ];
        if (cleared.Length > 0)
        {
            Remove(cleared);
            AnnounceClear(subject, cleared);
        }
    }

    private void ClearAll()
    {
        PipeWireMetadataEntry[] cleared = [.. _entries.Values];
        Remove(cleared);
        foreach (
            IGrouping<uint, PipeWireMetadataEntry> subject in cleared.GroupBy(static entry =>
                entry.Subject
            )
        )
        {
            AnnounceClear(subject.Key, subject);
        }
    }

    // All of them go before the first is reported: a handler must not find a state the store never had.
    private void Remove(PipeWireMetadataEntry[] cleared)
    {
        _entries = _entries.RemoveRange(cleared.Select(static entry => (entry.Subject, entry.Key)));
        foreach (PipeWireMetadataEntry entry in cleared)
        {
            Raise(entry with { Value = null });
        }
    }

    private void Announce(uint subject, string key)
    {
        if (_delivery is not null && IsPublished)
        {
            _delivery.Send(subject, key);
        }
        else
        {
            EmitCurrent(subject, key);
        }
    }

    private void AnnounceClear(uint subject, IEnumerable<PipeWireMetadataEntry> cleared)
    {
        if (_delivery is not null && IsPublished)
        {
            _delivery.SendClear(subject, cleared.Select(static entry => entry.Key));
        }
        else
        {
            EmitCurrent(subject, key: null);
        }
    }

    // A change as the store holds it now: an entry as its value or its removal, a cleared subject as the clear and then
    // whatever it has been given since.
    private void EmitCurrent(uint subject, string? key)
    {
        if (key is not null)
        {
            PipeWireMetadataEntry? entry = _entries.GetValueOrDefault((subject, key));
            Emit(subject, key, entry?.Type, entry?.Value);
            return;
        }

        Emit(subject, key: null, type: null, value: null);
        foreach (PipeWireMetadataEntry entry in _entries.Values)
        {
            if (entry.Subject == subject)
            {
                Emit(subject, entry.Key, entry.Type, entry.Value);
            }
        }
    }

    private void Raise(PipeWireMetadataEntry entry) =>
        SafeCallback.Raise(EntryChanged, this, entry, ex => LogHandlerFaulted(Name, ex));

    [LoggerMessage(
        EventId = 1443,
        Level = LogLevel.Error,
        Message = "dispatching a metadata change failed"
    )]
    private partial void LogDispatchFailed(Exception ex);

    [LoggerMessage(
        EventId = 1444,
        Level = LogLevel.Error,
        Message = "a handler for metadata store {Name} threw"
    )]
    private partial void LogHandlerFaulted(string name, Exception ex);
}
