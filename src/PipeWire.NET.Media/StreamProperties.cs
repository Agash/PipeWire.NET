#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
using System.Collections.Immutable;

namespace PipeWire.NET.Media;

/// <summary>The properties a stream introduces itself with.</summary>
internal static class StreamProperties
{
    /// <summary>Puts them together.</summary>
    /// <param name="direction">Whether the stream takes media in or gives it out.</param>
    /// <param name="media">What kind of media.</param>
    /// <param name="name">The name of the node.</param>
    /// <param name="target">What to connect to.</param>
    /// <param name="extra">What the application adds or replaces.</param>
    /// <returns>The properties by key.</returns>
    internal static Dictionary<string, string> For(
        SpaDirection direction,
        StreamMediaType media,
        string name,
        PipeWireTarget target,
        IReadOnlyDictionary<string, string>? extra
    )
    {
        bool isVideo = media == StreamMediaType.Video;
        var properties = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [PipeWireKeys.MediaType] = isVideo ? "Video" : "Audio",
            [PipeWireKeys.MediaCategory] = direction == SpaDirection.Input ? "Capture" : "Playback",
            [PipeWireKeys.MediaRole] = isVideo ? "Camera" : "Music",
            [PipeWireKeys.NodeName] = name,

            // What lists of devices show; a node without one is an empty row there.
            [PipeWireKeys.NodeDescription] = name,
        };
        foreach ((string key, string value) in extra ?? ImmutableDictionary<string, string>.Empty)
        {
            properties[key] = value;
        }

        // Asked for with this very connect, so it wins.
        if (target.ObjectName is { } objectName)
        {
            properties[PipeWireKeys.TargetObject] = objectName;
        }

        return properties;
    }
}
