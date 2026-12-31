namespace PipeWire.NET.Portal;

/// <summary>What to ask the user to share.</summary>
public sealed record ScreenCastRequest
{
    /// <summary>Gets or initializes the kinds of source offered; monitors by default.</summary>
    public ScreenCastSources Sources { get; init; } = ScreenCastSources.Monitor;

    /// <summary>Gets or initializes a value indicating whether the user may pick several sources, each a stream of its own.</summary>
    public bool Multiple { get; init; }

    /// <summary>
    /// Gets or initializes how the cursor reaches the stream; null leaves the portal's default. It must be one of the
    /// portal's <see cref="ScreenCastPortal.AvailableCursorModes"/>.
    /// </summary>
    public ScreenCastCursorModes? CursorMode { get; init; }

    /// <summary>Gets or initializes how long the choice is remembered. Needs version 4 of the portal.</summary>
    public ScreenCastPersistence Persistence { get; init; }

    /// <summary>
    /// Gets or initializes a token from an earlier session's <see cref="ScreenCastSession.RestoreToken"/>, to share the same
    /// sources again without asking. Needs version 4 of the portal.
    /// </summary>
    public string? RestoreToken { get; init; }

    /// <summary>
    /// Gets or initializes the window the dialog belongs to, in the portal's form (<c>x11:XID</c> or <c>wayland:HANDLE</c>);
    /// empty for none.
    /// </summary>
    public string ParentWindow { get; init; } = string.Empty;
}
