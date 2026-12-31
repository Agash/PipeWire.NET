using System.Text.RegularExpressions;

// Properties name a channel by the end of its C name: "FL" for SPA_AUDIO_CHANNEL_FL.
static partial class ChannelNames
{
    private const string Prefix = "SPA_AUDIO_CHANNEL_";

    public static string Write(IReadOnlyDictionary<string, string> nativeNames)
    {
        (string Member, string Text)[] channels =
        [
            .. nativeNames
                .Where(static n =>
                    n.Value.StartsWith(Prefix, StringComparison.Ordinal)
                    && Channel().IsMatch(n.Value[Prefix.Length..])
                )
                .Select(static n => (n.Key, n.Value[Prefix.Length..])),
        ];
        return $$"""
            namespace PipeWire.NET.Spa;

            /// <summary>The names channels have in the properties of the graph.</summary>
            internal static class SpaAudioChannelNames
            {
                /// <summary>The name of a channel, such as <c>FL</c>; null for one without a name.</summary>
                /// <param name="channel">The channel.</param>
                internal static string? NameOf(SpaAudioChannel channel) =>
                    channel switch
                    {
            {{Lines(channels.Select(static c => $"{c.Member} => \"{c.Text}\","))}}
                        _ => null,
                    };

                /// <summary>The channel a name stands for; unknown for a name PipeWire does not have.</summary>
                /// <param name="name">The name.</param>
                internal static SpaAudioChannel Parse(string name) =>
                    name switch
                    {
            {{Lines(channels.Select(static c => $"\"{c.Text}\" => {c.Member},"))}}
                        _ => SpaAudioChannel.Unknown,
                    };
            }

            """;
    }

    private static string Lines(IEnumerable<string> arms) =>
        string.Join('\n', arms.Select(static a => $"            {a}"));

    // Capitals and digits: the ends of a range are SPA_AUDIO_CHANNEL_START_Aux.
    [GeneratedRegex("^(?!UNKNOWN$)[A-Z0-9]+$")]
    private static partial Regex Channel();
}
