// What a private session has in it and which PipeWire it runs.
sealed record SessionOptions
{
    // Where the daemons' logs go.
    public required string LogFolder { get; init; }

    // Leaves the sound cards to the desktop session of the same machine. Two session managers that want one card retry
    // opening it in a loop, which starves the whole session.
    public bool WithoutHardware { get; init; }

    // Two null devices to play to and record from, for a session without cards.
    public bool NullAudio { get; init; }

    // A folder with modules that replace the installed ones.
    public string? ModuleFolder { get; init; }

    // A folder with a libpipewire the daemon loads instead of the installed one.
    public string? LibraryFolder { get; init; }
}
