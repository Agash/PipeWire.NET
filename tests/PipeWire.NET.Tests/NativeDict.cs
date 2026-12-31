#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using PipeWire.NET.Interop;

namespace PipeWire.NET.Tests;

/// <summary>Builds a native <c>spa_dict</c> from managed pairs, freed when the test ends.</summary>
/// <remarks>
/// Shared by every test that feeds the parser a dictionary a daemon might send, including the ones
/// that send a dictionary no daemon would.
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed class NativeDict : IDisposable
{
    public spa_dict Dict;

    private readonly List<nint> _allocations = [];
    private readonly unsafe spa_dict_item* _items;

    public NativeDict(params (string Key, string? Value)[] pairs)
    {
        unsafe
        {
            _items = (spa_dict_item*)
                NativeMemory.AllocZeroed(
                    (nuint)(sizeof(spa_dict_item) * Math.Max(pairs.Length, 1))
                );

            for (int i = 0; i < pairs.Length; i++)
            {
                _items[i].key = (sbyte*)Utf8(pairs[i].Key);
                // A null value is legal in a spa_dict and must not be dereferenced.
                // ! Checked in the condition.
                _items[i].value = pairs[i].Value is null ? null : (sbyte*)Utf8(pairs[i].Value!);
            }

            Dict = new spa_dict
            {
                flags = 0,
                n_items = (uint)pairs.Length,
                items = _items,
            };
        }
    }

    public void Dispose()
    {
        unsafe
        {
            foreach (nint p in _allocations)
            {
                Marshal.FreeHGlobal(p);
            }
        }

        unsafe
        {
            NativeMemory.Free(_items);
        }
    }

    private nint Utf8(string s)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(s);
        nint p = Marshal.AllocHGlobal(bytes.Length + 1);
        unsafe
        {
            Marshal.Copy(bytes, 0, p, bytes.Length);
        }

        unsafe
        {
            ((byte*)p)[bytes.Length] = 0;
        }

        _allocations.Add(p);
        return p;
    }
}
