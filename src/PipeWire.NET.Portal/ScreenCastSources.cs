namespace PipeWire.NET.Portal;

/// <summary>What a screen cast may share (the portal's <c>types</c> and <c>AvailableSourceTypes</c>).</summary>
[Flags]
public enum ScreenCastSources
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>Existing monitors.</summary>
    Monitor = 1 << 0,

    /// <summary>Application windows.</summary>
    Window = 1 << 1,

    /// <summary>A new virtual monitor that extends the desktop.</summary>
    Virtual = 1 << 2,
}
