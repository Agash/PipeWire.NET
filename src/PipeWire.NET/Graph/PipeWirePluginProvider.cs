#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace PipeWire.NET.Graph;

/// <summary>A node or device that a SPA plugin implements, loaded into this process and published from it.</summary>
/// <remarks>
/// <para>
/// The plugin answers for its own formats, buffers, profiles and routes. A device monitor such as
/// <c>api.v4l2.enum.udev</c> or <c>api.bluez5.enum.dbus</c> enumerates the hardware itself.
/// </para>
/// <para>
/// To implement the object in managed code, use <see cref="PipeWireNodeProvider"/> or <see cref="PipeWireDeviceProvider"/>.
/// </para>
/// </remarks>
/// <param name="context">The context to publish on.</param>
/// <param name="factory">The SPA factory, such as <c>audiotestsrc</c>.</param>
/// <param name="provides">What the factory makes.</param>
/// <param name="library">
/// The SPA library with the factory, such as <c>audiotestsrc/libspa-audiotestsrc</c>. Without it the factory is looked up in
/// the client configuration's <c>context.spa-libs</c>, which lists only a few.
/// </param>
/// <param name="properties">Properties for the factory and for the published object.</param>
/// <exception cref="ArgumentException"><paramref name="factory"/> is empty.</exception>
[SupportedOSPlatform("linux")]
public sealed class PipeWirePluginProvider(
    PipeWireContext context,
    string factory,
    PipeWirePluginInterface provides,
    string? library = null,
    IReadOnlyDictionary<string, string>? properties = null
) : PipeWireProvider(context, factory)
{
    // SAFETY: the name and the properties are pinned for the call, and the export handle unloads the plugin after
    // the object is gone.
    // Copied: they are read when it is published.
    private readonly ImmutableDictionary<string, string> _properties = (
        properties ?? ImmutableDictionary<string, string>.Empty
    ).ToImmutableDictionary(StringComparer.Ordinal);

    /// <inheritdoc/>
    private protected override PipeWireObjectHandle CreateNative()
    {
        ReadOnlySpan<byte> type = provides switch
        {
            PipeWirePluginInterface.Node => NativeConstants.SPA_TYPE_INTERFACE_Node,
            PipeWirePluginInterface.Device => NativeConstants.SPA_TYPE_INTERFACE_Device,
            _ => throw new InvalidOperationException($"a plugin has no interface {provides}."),
        };

        ImmutableDictionary<string, string> settings = library is null
            ? _properties
            : _properties.SetItem("library.name", library);
        var native = new NativeDictionary(settings);
        ReadOnlySpan<byte> name = Encoding.UTF8.GetBytes(Name + '\0');
        unsafe
        {
            spa_handle* plugin;
            fixed (byte* pinned = name)
            {
                plugin = Native.pw_context_load_spa_handle(
                    Context.ContextHandle,
                    (sbyte*)pinned,
                    native.Pointer
                );
            }

            int error = Marshal.GetLastSystemError();
            GC.KeepAlive(native);
            if (plugin is null)
            {
                throw new PipeWireInteropException(
                    "pw_context_load_spa_handle",
                    -error,
                    daemonMessage: $"the SPA factory '{Name}' could not be loaded."
                );
            }

            try
            {
                void* loaded = null;
                int result;
                fixed (byte* wanted = type)
                {
                    result = plugin->get_interface(plugin, (sbyte*)wanted, &loaded);
                }

                if (result < 0 || loaded is null)
                {
                    throw new PipeWireInteropException(
                        "spa_handle_get_interface",
                        result < 0 ? result : -NativeLibc.ENOENT,
                        daemonMessage: $"the SPA factory '{Name}' does not make a {provides}."
                    );
                }

                return PipeWireExportHandle.Export(Context, type, loaded, settings, plugin: plugin);
            }
            catch
            {
                PipeWireExportHandle.Unload(plugin);
                throw;
            }
        }
    }
}
