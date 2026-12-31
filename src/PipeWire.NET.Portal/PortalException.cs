namespace PipeWire.NET.Portal;

/// <summary>A portal request that did not succeed.</summary>
public sealed class PortalException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="PortalException"/> class. Creates an exception for a request that ended without success.</summary>
    /// <param name="response">How the request ended.</param>
    /// <param name="message">What was asked.</param>
    public PortalException(PortalResponse response, string message)
        : base(message) => Response = response;

    /// <summary>Initializes a new instance of the <see cref="PortalException"/> class.</summary>
    public PortalException()
        : this(PortalResponse.Failed, "The portal request failed.") { }

    /// <summary>Initializes a new instance of the <see cref="PortalException"/> class.</summary>
    /// <param name="message">The message.</param>
    public PortalException(string message)
        : this(PortalResponse.Failed, message) { }

    /// <summary>Initializes a new instance of the <see cref="PortalException"/> class.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public PortalException(string message, Exception innerException)
        : base(message, innerException) => Response = PortalResponse.Failed;

    /// <summary>Gets how the request ended.</summary>
    public PortalResponse Response { get; }
}
