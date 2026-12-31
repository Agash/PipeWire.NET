namespace PipeWire.NET.Graph;

/// <summary>A client has written a parameter of an object this program provides.</summary>
/// <param name="Parameter">Which parameter.</param>
/// <param name="Value">The new value, null when the client cleared the parameter.</param>
public readonly record struct PipeWireParameterWrite(SpaParamType Parameter, SpaObject? Value);
