using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PipeWire.NET;

/// <summary>The libpipewire this process uses.</summary>
[SupportedOSPlatform("linux")]
public static class PipeWireLibrary
{
    // SAFETY: the version is a constant of the library, which stays loaded.
    // pw_init counts, and the pw_deinit that reaches zero unloads the plugins under every handle that still uses one, those
    // of other libraries in the process included. So it is called once and never undone.
    private static readonly Lazy<Version?> _loaded = new(Load);

    /// <summary>Gets the oldest libpipewire this library works with: the release its bindings are generated from.</summary>
    public static Version MinimumVersion { get; } = new(1, 6);

    /// <summary>Gets the version of the libpipewire that is loaded, or <see langword="null"/> when it does not say.</summary>
    public static Version? Version
    {
        get
        {
            unsafe
            {
                // "1.6.8", with a suffix in some builds.
                string? text = Marshal.PtrToStringUTF8((nint)Native.pw_get_library_version());
                ReadOnlySpan<char> numbers = text;
                int end = numbers.IndexOfAnyExcept("0123456789.");
                return Version.TryParse(end < 0 ? numbers : numbers[..end], out Version? version)
                    ? version
                    : null;
            }
        }
    }

    /// <summary>Initializes libpipewire for this process, once.</summary>
    /// <exception cref="PipeWireException">
    /// It is too old. The structures differ from the ones the bindings have, and the first request would wait for an answer
    /// that is never delivered.
    /// </exception>
    internal static void Initialize()
    {
        if (_loaded.Value is { } version && version < MinimumVersion)
        {
            throw new PipeWireException(
                $"libpipewire {version} is too old: this library needs {MinimumVersion} or later."
            );
        }
    }

    private static Version? Load()
    {
        unsafe
        {
            Native.pw_init(argc: null, argv: null);
        }

        return Version;
    }
}
