using System.Runtime.Versioning;
using System.Text.Json;

namespace PipeWire.NET.Graph;

/// <summary>The devices new streams go to, as the <see langword="default"/> store of the session manager has them.</summary>
/// <remarks>They are node names. Ids are given out again, so a default kept by id would move to another device.</remarks>
[SupportedOSPlatform("linux")]
public sealed class PipeWireDefaultDevices
{
    private const string AudioSinkKey = "default.audio.sink";
    private const string AudioSourceKey = "default.audio.source";

    private readonly PipeWireMetadataProxy _store;

    /// <summary>Initializes a new instance of the <see cref="PipeWireDefaultDevices"/> class.</summary>
    /// <param name="store">The bound <see langword="default"/> store. It stays the caller's.</param>
    public PipeWireDefaultDevices(PipeWireMetadataProxy store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <summary>Gets the name of the node new playback goes to, null without one.</summary>
    public string? AudioSink => _store.Find(AudioSinkKey)?.NameValue;

    /// <summary>Gets the name of the node new recordings come from, null without one.</summary>
    public string? AudioSource => _store.Find(AudioSourceKey)?.NameValue;

    /// <summary>Sends new playback to a node.</summary>
    /// <param name="nodeName">The node's name.</param>
    /// <param name="cancellationToken">Abandons the wait. The daemon may still make the change.</param>
    /// <exception cref="ArgumentException"><paramref name="nodeName"/> is empty.</exception>
    /// <exception cref="PipeWireRequestRefusedException">The daemon refused the write.</exception>
    public Task SetAudioSinkAsync(string nodeName, CancellationToken cancellationToken = default) =>
        WriteAsync(AudioSinkKey, nodeName, cancellationToken);

    /// <summary>Takes new recordings from a node.</summary>
    /// <param name="nodeName">The node's name.</param>
    /// <param name="cancellationToken">Abandons the wait. The daemon may still make the change.</param>
    /// <exception cref="ArgumentException"><paramref name="nodeName"/> is empty.</exception>
    /// <exception cref="PipeWireRequestRefusedException">The daemon refused the write.</exception>
    public Task SetAudioSourceAsync(
        string nodeName,
        CancellationToken cancellationToken = default
    ) => WriteAsync(AudioSourceKey, nodeName, cancellationToken);

    private Task WriteAsync(string key, string nodeName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(nodeName);
        return _store.SetAsync(
            key,
            $$"""{ "name": "{{JsonEncodedText.Encode(nodeName)}}" }""",
            "Spa:String:JSON",
            cancellationToken: cancellationToken
        );
    }
}
