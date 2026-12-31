namespace PipeWire.NET.Portal;

/// <summary>How the cursor reaches the stream (the portal's <c>cursor_mode</c> and <c>AvailableCursorModes</c>).</summary>
[Flags]
public enum ScreenCastCursorModes
{
    /// <summary>None stated.</summary>
    None = 0,

    /// <summary>The cursor is not part of the stream.</summary>
    Hidden = 1 << 0,

    /// <summary>The cursor is drawn into the stream's buffers.</summary>
    Embedded = 1 << 1,

    /// <summary>The cursor is sent as PipeWire stream metadata (<c>SPA_META_Cursor</c>), apart from the image.</summary>
    Metadata = 1 << 2,
}
