#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.InteropServices;
using System.Text;

namespace PipeWire.NET.Spa;

/// <summary>A <c>spa_dict</c> of managed strings, in memory the collector does not move.</summary>
/// <remarks>
/// The native dictionary points into the arrays of this object, so the object has to outlive the call that reads it:
/// follow the call with <see cref="GC.KeepAlive"/>.
/// </remarks>
internal sealed class NativeDictionary
{
    // SAFETY: the text, the items and the dictionary are in pinned arrays of this object, which the caller keeps
    // alive over the call.
    private readonly byte[] _text;
    private readonly spa_dict_item[] _items;
    private readonly spa_dict[] _dictionary;

    /// <param name="entries">The keys with their values.</param>
    /// <exception cref="ArgumentException">A key or a value contains a NUL character.</exception>
    internal NativeDictionary(IReadOnlyCollection<KeyValuePair<string, string>> entries)
    {
        int bytes = 0;
        foreach ((string key, string value) in entries)
            bytes += Size(key) + Size(value);

        _text = GC.AllocateArray<byte>(bytes, pinned: true);
        _items = GC.AllocateArray<spa_dict_item>(entries.Count, pinned: true);
        _dictionary = GC.AllocateArray<spa_dict>(1, pinned: true);

        int used = 0;
        int index = 0;
        unsafe
        {
            foreach ((string key, string value) in entries)
            {
                _items[index++] = new spa_dict_item
                {
                    key = Write(key, ref used),
                    value = Write(value, ref used),
                };
            }

            // The flags stay zero: SPA_DICT_FLAG_SORTED would allow PipeWire a binary search in these unsorted items.
            _dictionary[0] = new spa_dict
            {
                n_items = (uint)_items.Length,
                items =
                    _items.Length == 0
                        ? null
                        : (spa_dict_item*)Marshal.UnsafeAddrOfPinnedArrayElement(_items, 0),
            };
        }
    }

    /// <summary>The dictionary, valid while this object is alive.</summary>
    /// <safety>
    /// The pointer is valid while this object is: follow the call that uses it with <see cref="GC.KeepAlive"/>.
    /// </safety>
    internal unsafe spa_dict* Pointer
    {
        get
        {
            unsafe
            {
                return (spa_dict*)Marshal.UnsafeAddrOfPinnedArrayElement(_dictionary, 0);
            }
        }
    }

    /// <summary>Copies the entries into properties of the daemon library, for a call that takes ownership of them.</summary>
    /// <param name="entries">The keys with their values.</param>
    /// <exception cref="ArgumentException">A key or a value contains a NUL character.</exception>
    /// <remarks>Never made from a <c>key=value</c> text: PipeWire splits one on white space and quotes, which values can have.</remarks>
    /// <safety>The caller owns the properties, and passes them on or frees them.</safety>
    internal static unsafe pw_properties* CopyToProperties(
        IReadOnlyCollection<KeyValuePair<string, string>> entries
    )
    {
        var dictionary = new NativeDictionary(entries);
        unsafe
        {
            pw_properties* properties = Native.pw_properties_new_dict(dictionary.Pointer);
            GC.KeepAlive(dictionary);
            return properties is null
                ? throw new PipeWireInteropException("pw_properties_new_dict", -NativeLibc.ENOMEM)
                : properties;
        }
    }

    private static int Size(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        // PipeWire reads C strings: it would take the text only up to the NUL.
        if (text.Contains('\0', StringComparison.Ordinal))
            throw new ArgumentException("a property cannot contain a NUL character.", nameof(text));
        return Encoding.UTF8.GetByteCount(text) + 1;
    }

    private unsafe sbyte* Write(string text, ref int used)
    {
        int start = used;

        // The array starts zeroed, so the byte left out after the text is its terminator.
        used += Encoding.UTF8.GetBytes(text, _text.AsSpan(start)) + 1;
        unsafe
        {
            return (sbyte*)Marshal.UnsafeAddrOfPinnedArrayElement(_text, start);
        }
    }
}
