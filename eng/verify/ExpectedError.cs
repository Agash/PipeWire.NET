using System.Text.RegularExpressions;

// An error the daemon logs because a test asks for what it refuses. Test is null for one any test can meet.
sealed record ExpectedError(string? Test, string Pattern)
{
    // An entry needs the error explained: an allowance for one nobody understands lets a defect through.
    public static IReadOnlyList<ExpectedError> All { get; } =
    [
        // Two DMA-BUF ends with no device in common: the link that fails to negotiate is the answer the test wants.
        new("EndsWithNoDeviceInCommon_DoNotSettleOnOne", ""),
        // A client that closes with data unread. The kernel sets the error on the daemon's socket after the shutdown, so
        // a poll between the two reports the error without the hangup, and protocol-native then logs -EIO where it
        // logs a plain disconnect otherwise. Seen once in about 410,000 closes.
        new(
            null,
            @"^mod\.protocol-native: .*connection_data: client.* error -\d+ \(Input/output error\)$"
        ),
        // The tests of pw_stream_set_error: the daemon logging the message shows that the call arrived.
        new("AStreamThatCannotGoOn_CanSaySoAndDisposeEitherWay", "a test said so"),
        new(
            "EveryStreamMember_WorksConnectedAndIsQuietAfterDisposal",
            "a deliberate error, to prove the call reaches the daemon"
        ),
        // An allocator that declines leaves its buffer unbacked, and the daemon refuses the whole pool.
        new("AnAllocatorThatMisbehaves_LeavesTheBufferUnbacked", "invalid memory type"),
    ];

    public bool Covers(string test, string error) =>
        (Test is null || Test == test) && Regex.IsMatch(error, Pattern);
}
