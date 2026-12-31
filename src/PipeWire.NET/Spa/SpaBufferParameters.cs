namespace PipeWire.NET.Spa;

/// <summary>The parameters that say what the buffers of a port carry beside their data.</summary>
internal static class SpaBufferParameters
{
    // SAFETY: only the size of a struct is taken.

    /// <summary>Gets the request for a header, which has the presentation time.</summary>
    internal static SpaObject Header
    {
        get
        {
            unsafe
            {
                return Metadata(SpaMetaType.Header, sizeof(spa_meta_header));
            }
        }
    }

    /// <summary>Asks for a kind of metadata. Buffers have only what was asked for.</summary>
    /// <param name="type">The kind.</param>
    /// <param name="size">Its size in bytes.</param>
    internal static SpaObject Metadata(SpaMetaType type, int size) =>
        new(
            SpaType.ObjectParamMeta,
            SpaParamType.Meta,
            [new(SpaParamMeta.Type, new SpaId(type)), new(SpaParamMeta.Size, new SpaInt(size))]
        );
}
