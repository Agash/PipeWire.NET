namespace PipeWire.NET.Portal;

/// <summary>How a portal request ended, as its <c>Response</c> signal reports it.</summary>
public enum PortalResponse
{
    /// <summary>The request succeeded.</summary>
    Success = 0,

    /// <summary>The user cancelled the interaction, for example by closing the dialog.</summary>
    Cancelled = 1,

    /// <summary>The interaction ended some other way, for example because the portal refused it.</summary>
    Failed = 2,
}
