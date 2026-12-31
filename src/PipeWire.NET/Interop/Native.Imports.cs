#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
#pragma warning disable SA1300 // The C functions keep their own names.
#pragma warning disable IDE1006 // The C functions keep their own names.
#pragma warning disable CA1707 // The C functions keep their own names.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace PipeWire.NET.Interop;

/// <content>
/// The functions with a variable number of arguments, which ClangSharp leaves out, and the one of <c>pipewire/log.h</c>,
/// whose other declarations nothing here needs.
/// </content>
internal static partial class Native
{
    // SAFETY: the message is pinned for the call, and its percent signs are doubled, so it asks for no arguments.

    /// <summary>Puts a stream into the error state and tells the daemon why.</summary>
    /// <safety>The object exists, and the caller holds the loop's lock.</safety>
    internal static unsafe int pw_stream_set_error(pw_stream* stream, int result, string message)
    {
        unsafe
        {
            fixed (byte* format = Format(message))
            {
                return StreamSetError(stream, result, (sbyte*)format);
            }
        }
    }

    /// <summary>Puts a filter into the error state and tells the daemon why.</summary>
    /// <safety>The object exists, and the caller holds the loop's lock.</safety>
    internal static unsafe int pw_filter_set_error(pw_filter* filter, int result, string message)
    {
        unsafe
        {
            fixed (byte* format = Format(message))
            {
                return FilterSetError(filter, result, (sbyte*)format);
            }
        }
    }

    /// <safety>The library is loaded; the level is a plain number.</safety>
    [LibraryImport("libpipewire-0.3")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static unsafe partial void pw_log_set_level(int level);

    // The message goes in as the format string, and no arguments follow it.
    private static byte[] Format(string message) =>
        Encoding.UTF8.GetBytes(message.Replace("%", "%%", StringComparison.Ordinal) + '\0');

    /// <safety>The stream is live, the caller holds the loop's lock, and the format ends with a NUL and asks for no arguments.</safety>
    [LibraryImport("libpipewire-0.3", EntryPoint = "pw_stream_set_error")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe partial int StreamSetError(pw_stream* stream, int result, sbyte* format);

    /// <safety>The filter is live, the caller holds the loop's lock, and the format ends with a NUL and asks for no arguments.</safety>
    [LibraryImport("libpipewire-0.3", EntryPoint = "pw_filter_set_error")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe partial int FilterSetError(pw_filter* filter, int result, sbyte* format);
}
