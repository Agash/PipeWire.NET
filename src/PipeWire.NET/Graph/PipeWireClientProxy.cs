#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;

namespace PipeWire.NET.Graph;

/// <summary>
/// A client bound for changing what it is permitted to do.
/// </summary>
/// <remarks>
/// <para>
/// This is the session manager's side of sandboxing: a restricted client connects, and something
/// with the manager permission decides which objects it may see, read, write or link. Without that
/// decision a restricted client sees an empty graph.
/// </para>
/// <para>
/// The daemon checks the manager permission (<c>M</c>) on the client object being changed. A
/// restricted caller without it is refused, out of band, on the core's error stream, which is why
/// <see cref="UpdatePermissionsAsync"/> round-trips rather than returning as soon as the call is
/// made. An unrestricted client holds <c>M</c> on every other client by default
/// (<c>module-access</c>), so in an ordinary session the change is simply applied: this is a
/// session manager's tool, and it acts on whatever client it is pointed at.
/// </para>
/// <para>
/// <strong>On PipeWire 1.6.12 and earlier, withdrawing read access can abort the daemon.</strong> When a change
/// takes <c>R</c> away, <c>pw_global_update_permissions</c> destroys the client's resources on that
/// object while walking the object's resource list, called from a walk over every object. A destroy
/// can take other resources with it, and the object itself when the client exported it, so the walks
/// continue into destroyed or freed memory (<c>assert(!resource->destroyed)</c>, or a segfault).
/// Whether it happens depends on what the target holds and serves, the caller's own client included;
/// the round-trip then never answers and the caller sees a cancellation. The patch
/// <c>eng/patches/libpipewire-permissions.patch</c> of this repository fixes it.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
[SuppressMessage(
    "Design",
    "CA1031",
    Justification = "An exception that leaves a native callback ends the process, so what the callback raised is recorded instead."
)]
public sealed class PipeWireClientProxy : PipeWireProxy
{
    // SAFETY: the callbacks are static functions, what PipeWire hands them is valid for the call, and the user
    // data is a handle that is freed after the listener is removed. A call reaches the proxy under the loop's
    // lock, while its handle is held, and strings and pods are pinned for it.

    /// <summary>The object id that means "everything not named individually".</summary>
    /// <remarks>
    /// Permissions are matched most-specific-first, so a default of <c>None</c> plus a handful of
    /// explicit grants is how a client is confined to exactly the objects it needs.
    /// </remarks>
    public const uint AnyObject = uint.MaxValue;

    // Written on the loop thread, read from anywhere.
    private volatile PipeWireProperties _properties = PipeWireProperties.Empty;
    private volatile PipeWireObjectPermission[] _permissions = [];

    internal PipeWireClientProxy(PipeWireContext context, uint id, ILogger logger)
        : base(context, id, logger) { }

    /// <summary>This client's properties, as the daemon last reported them.</summary>
    /// <remarks>
    /// A client's properties change while it runs - an application that retags itself through
    /// <see cref="PipeWireContext.UpdateProperties"/> is the ordinary case - and the daemon sends a
    /// fresh <c>info</c> to every bound resource when they do, which is what keeps this current.
    /// </remarks>
    public PipeWireProperties Properties => _properties;

    private protected override string InterfaceType => PipeWireInterfaces.Client;

    private protected override uint InterfaceVersion => NativeConstants.PW_VERSION_CLIENT;

    private protected override int EventsSize
    {
        get
        {
            unsafe
            {
                return sizeof(pw_client_events);
            }
        }
    }

    private protected override unsafe void FillEvents(void* events)
    {
        unsafe
        {
            var table = (pw_client_events*)events;
            table->version = NativeConstants.PW_VERSION_CLIENT_EVENTS;
            table->info = &OnInfoCallback;
            table->permissions = &OnPermissionsCallback;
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
            return Native.pw_client_add_listener(
                (pw_client*)proxy,
                hook,
                (pw_client_events*)events,
                data
            );
        }
    }

    private protected override void OnProperties(PipeWireProperties properties) =>
        _properties = properties;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnInfoCallback(void* data, pw_client_info* info)
    {
        unsafe
        {
            if (info is null || FromUserData<PipeWireClientProxy>(data) is not { } self)
                return;

            try
            {
                self.ObserveProperties(info->props);
            }
            catch (Exception exception)
            {
                self.OnCallbackFaulted(exception);
            }
        }
    }

    /// <summary>Reads what this client is currently permitted to do.</summary>
    /// <param name="cancellationToken">Abandons the wait for the daemon's answer.</param>
    /// <returns>The entries the daemon answered with, in its order.</returns>
    /// <remarks>
    /// <para>
    /// The counterpart to <see cref="UpdatePermissionsAsync"/>: without it a caller can confine a
    /// client and never see what it actually holds, which is the half that matters when checking
    /// that a sandbox came out as intended. The daemon answers on the client's <c>permissions</c>
    /// event, so this is a round trip rather than a read of local state.
    /// </para>
    /// <para>
    /// An entry with <see cref="AnyObject"/> as its id is the default applied to everything with no
    /// entry of its own.
    /// </para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The proxy has been disposed.</exception>
    public async Task<ImmutableArray<PipeWireObjectPermission>> GetPermissionsAsync(
        CancellationToken cancellationToken = default
    )
    {
        // The answer is an event, and events are ordered: it has arrived when the round-trip is over.
        await RequestAsync(RequestPermissions, cancellationToken).ConfigureAwait(false);
        return [.. _permissions];
    }

    private int RequestPermissions()
    {
        using NativeCall call = Enter();
        unsafe
        {
            // From the first to the last: the daemon cuts the count down to what there is.
            return Native.pw_client_get_permissions((pw_client*)call.Proxy, 0, uint.MaxValue);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnPermissionsCallback(
        void* data,
        uint index,
        uint count,
        pw_permission* permissions
    )
    {
        unsafe
        {
            if (FromUserData<PipeWireClientProxy>(data) is not { } self)
                return;

            try
            {
                var entries = new PipeWireObjectPermission[permissions is null ? 0 : count];
                for (int i = 0; i < entries.Length; i++)
                    entries[i] = new PipeWireObjectPermission(
                        permissions[i].id,
                        (PipeWirePermissions)permissions[i].permissions
                    );

                self._permissions = entries;
            }
            catch (Exception exception)
            {
                self.OnCallbackFaulted(exception);
            }
        }
    }

    /// <summary>
    /// Replaces what this client may do with the objects named.
    /// </summary>
    /// <param name="permissions">
    /// One entry per object, or <see cref="AnyObject"/> for the default applied to everything else.
    /// </param>
    /// <param name="cancellationToken">Abandons the wait for the daemon to catch up.</param>
    /// <remarks>
    /// <para>
    /// Absolute, not a delta: an object listed with fewer bits than it had loses the difference. An
    /// object not listed at all keeps what it had, which is why confining a client starts by setting
    /// <see cref="AnyObject"/> to <see cref="PipeWirePermissions.None"/>.
    /// </para>
    /// <para>
    /// Three rules of the daemon's own, none of them visible from the call. An
    /// <see cref="AnyObject"/> entry changes the default and re-applies it only to objects that have
    /// no entry of their own, so it does not undo grants made in the same array whichever order they
    /// appear in. An id naming an object the daemon does not have is skipped with a log line rather
    /// than reported, so a stale id looks like success. And a client changing its <em>own</em>
    /// permissions can only ever reduce them - the daemon intersects the request with what the
    /// client already had - so a self-directed grant silently does nothing.
    /// </para>
    /// <para>
    /// Withdrawing read access can abort a 1.6.9 or earlier daemon; see the remarks on this class.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="permissions"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">The daemon refused.</exception>
    public Task UpdatePermissionsAsync(
        ReadOnlySpan<PipeWireObjectPermission> permissions,
        CancellationToken cancellationToken = default
    )
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (permissions.IsEmpty)
            throw new ArgumentException(
                "at least one permission is required.",
                nameof(permissions)
            );

        foreach (PipeWireObjectPermission entry in permissions)
        {
            if ((entry.Permissions & ~PipeWirePermissions.All) == 0)
                continue;

            throw new ArgumentException(
                $"object {entry.ObjectId} carries permission bits this library does not define: "
                    + $"0x{(uint)(entry.Permissions & ~PipeWirePermissions.All):x}.",
                nameof(permissions)
            );
        }

        PipeWireObjectPermission[] written = permissions.ToArray();
        return RequestAsync(() => Write(written), cancellationToken);
    }

    /// <summary>
    /// Confines the client to exactly the objects listed, and nothing else.
    /// </summary>
    /// <param name="allowed">The objects it may see, and what it may do with each.</param>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <remarks>
    /// <para>
    /// The safe shape of <see cref="UpdatePermissionsAsync"/>: it writes the deny-everything default
    /// first, so nothing is left permitted by omission.
    /// </para>
    /// <para>
    /// The deny-everything default withdraws read access from everything not granted, which is the
    /// change that can abort a 1.6.9 or earlier daemon; see the remarks on this class.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// <paramref name="allowed"/> names <see cref="AnyObject"/>, which is not a grant.
    /// </exception>
    public Task ConfineToAsync(
        ReadOnlySpan<PipeWireObjectPermission> allowed,
        CancellationToken cancellationToken = default
    )
    {
        var all = new PipeWireObjectPermission[allowed.Length + 1];
        all[0] = new PipeWireObjectPermission(AnyObject, PipeWirePermissions.None);

        // The default is this method's own, and a second one in the grants contradicts the confining
        // it exists to do. Sending both leaves which one the daemon ends on to the array order,
        // which is not something a caller should have to reason about to get a sandbox.
        foreach (PipeWireObjectPermission grant in allowed)
        {
            if (grant.ObjectId == AnyObject)
            {
                throw new ArgumentException(
                    "AnyObject is the default this method writes for you; it cannot also be a grant. "
                        + "Use UpdatePermissionsAsync to set a default of your own.",
                    nameof(allowed)
                );
            }
        }

        allowed.CopyTo(all.AsSpan(1));
        return UpdatePermissionsAsync(all, cancellationToken);
    }

    /// <summary>
    /// Adds or replaces properties on the client, such as its reported application name.
    /// </summary>
    /// <param name="properties">The properties to write.</param>
    /// <param name="cancellationToken">Abandons the wait.</param>
    /// <exception cref="ArgumentNullException"><paramref name="properties"/> is <see langword="null"/>.</exception>
    public Task UpdatePropertiesAsync(
        IReadOnlyDictionary<string, string> properties,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(properties);
        var native = new NativeDictionary(properties);
        return RequestAsync(() => WriteProperties(native), cancellationToken);
    }

    private int Write(ReadOnlySpan<PipeWireObjectPermission> permissions)
    {
        Span<pw_permission> native =
            permissions.Length <= 16
                ? stackalloc pw_permission[permissions.Length]
                : new pw_permission[permissions.Length];

        for (int i = 0; i < permissions.Length; i++)
        {
            native[i].id = permissions[i].ObjectId;
            native[i].permissions = (uint)permissions[i].Permissions;
        }

        using NativeCall call = Enter();
        unsafe
        {
            fixed (pw_permission* entries = native)
                return Native.pw_client_update_permissions(
                    (pw_client*)call.Proxy,
                    (uint)native.Length,
                    entries
                );
        }
    }

    private int WriteProperties(NativeDictionary properties)
    {
        using NativeCall call = Enter();
        unsafe
        {
            int result = Native.pw_client_update_properties(
                (pw_client*)call.Proxy,
                properties.Pointer
            );
            GC.KeepAlive(properties);
            return result;
        }
    }
}
