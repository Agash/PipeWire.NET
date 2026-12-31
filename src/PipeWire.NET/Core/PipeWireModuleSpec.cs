namespace PipeWire.NET;

/// <summary>A PipeWire module that a context loads when it starts.</summary>
/// <param name="Name">The module, such as <c>libpipewire-module-link-factory</c>.</param>
/// <param name="Arguments">Its arguments, in the format of PipeWire's configuration files.</param>
public sealed record PipeWireModuleSpec(string Name, string? Arguments = null);
