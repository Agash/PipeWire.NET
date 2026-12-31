namespace PipeWire.NET.Portal;

/// <summary>How long the user's choice is remembered (the portal's <c>persist_mode</c>).</summary>
public enum ScreenCastPersistence
{
    /// <summary>Not remembered: the user chooses again next time.</summary>
    None = 0,

    /// <summary>Remembered while the application runs.</summary>
    WhileRunning = 1,

    /// <summary>Remembered until the user revokes it; restored with <see cref="ScreenCastSession.RestoreToken"/>.</summary>
    UntilRevoked = 2,
}
