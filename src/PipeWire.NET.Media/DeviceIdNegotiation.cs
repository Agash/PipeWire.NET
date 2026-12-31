using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;

namespace PipeWire.NET.Media;

/// <summary>
/// The wire side of DMA-BUF device-ID negotiation: the Capability param a stream advertises and the
/// PeerCapability param it is answered with.
/// </summary>
/// <remarks>
/// <para>
/// Upstream's protocol (<c>doc/dox/internals/dma-buf.dox</c>, <c>video-src-fixate.c</c>,
/// <c>video-play-fixate.c</c>): each end connects inactive with a bare format and a
/// <c>SPA_PARAM_Capability</c> ParamDict carrying <c>pipewire.device-id-negotiation = 1</c>; a producer
/// may add <c>pipewire.device-ids</c>, a JSON object whose <c>available-devices</c> lists hex-encoded
/// <c>dev_t</c>s. Each end then receives the other's as <c>SPA_PARAM_PeerCapability</c> - a PeerParam
/// object keyed by peer id - and, if both take part, offers one format per device with
/// <c>SPA_FORMAT_VIDEO_deviceId</c> before activating. A stream always receives a PeerCapability:
/// when the daemon sends none, pw_stream synthesises one on the first Latency param
/// (<c>stream.c, emit_dummy_peer_capability</c>), so waiting for it cannot stall.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
internal static class DeviceIdNegotiation
{
    // SAFETY: the bytes are those of one number, and both sides have its length.
    private const string AvailableDevicesKey = "available-devices";

    private static string NegotiationKey =>
        Encoding.UTF8.GetString(NativeConstants.PW_CAPABILITY_DEVICE_ID_NEGOTIATION);

    private static string DeviceIdsKey =>
        Encoding.UTF8.GetString(NativeConstants.PW_CAPABILITY_DEVICE_IDS);

    /// <summary>The Capability param announcing negotiation, and the devices when a producer names them.</summary>
    /// <remarks><c>spa_param_dict_build_dict(b, SPA_PARAM_Capability, ...)</c>, field for field.</remarks>
    /// <param name="devices">The devices, none for a consumer.</param>
    internal static SpaObject Capability(ReadOnlySpan<DrmDevice> devices)
    {
        ImmutableArray<SpaValue> fields = devices.IsEmpty
            ? [new SpaInt(1), new SpaString(NegotiationKey), new SpaString("1")]
            :
            [
                new SpaInt(2),
                new SpaString(NegotiationKey),
                new SpaString("1"),
                new SpaString(DeviceIdsKey),
                new SpaString(DeviceIdsJson(devices)),
            ];
        return new SpaObject(
            SpaType.ObjectParamDict,
            SpaParamType.Capability,
            [new(SpaParamDict.Info, SpaPodPropFlags.HintDict, new SpaStruct(fields))]
        );
    }

    /// <summary>Reads what the peers can do.</summary>
    /// <remarks>
    /// Any peer that takes part is enough, as in the upstream examples; the device lists of all the
    /// peers that name one are combined.
    /// </remarks>
    /// <param name="param">The PeerCapability param, null when there is none that can be read.</param>
    internal static PeerCapabilities Parse(SpaObject? param)
    {
        if (param is not { ObjectType: SpaType.ObjectPeerParam })
        {
            return default;
        }

        bool negotiates = false;
        ImmutableArray<ulong>.Builder devices = ImmutableArray.CreateBuilder<ulong>();
        foreach (SpaPodProperty peer in param.Properties)
        {
            // Keyed by peer id; the value is that peer's Capability ParamDict, or None.
            if (peer.Value is not SpaObject { ObjectType: SpaType.ObjectParamDict } dictionary)
            {
                continue;
            }

            ImmutableDictionary<string, string> info = dictionary.Info(SpaParamDict.Info);
            negotiates |=
                info.TryGetValue(NegotiationKey, out string? version)
                && int.TryParse(
                    version,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int number
                )
                && number >= 1;
            if (info.TryGetValue(DeviceIdsKey, out string? list))
            {
                ReadDeviceIds(list, devices);
            }
        }

        return new PeerCapabilities(negotiates, devices.ToImmutable());
    }

    /// <summary>
    /// Validates a set of device offers the way every public entry point needs them validated.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// No offers, an offer without formats, a format without modifiers or offered twice, or the same
    /// device offered twice.
    /// </exception>
    internal static void Validate(ReadOnlySpan<DmaBufDeviceOffer> offers, string paramName)
    {
        if (offers.IsEmpty)
        {
            throw new ArgumentException("At least one device must be offered.", paramName);
        }

        var devices = new HashSet<DrmDevice>();
        foreach (DmaBufDeviceOffer offer in offers)
        {
            if (!devices.Add(offer.Device))
            {
                throw new ArgumentException($"{offer.Device} is offered twice.", paramName);
            }

            ValidateFormats(offer, paramName);
        }
    }

    /// <summary>
    /// The negotiated device, described by the matching offer when there is one so its render node
    /// path comes with it.
    /// </summary>
    internal static DrmDevice? Resolve(ulong? negotiated, ReadOnlySpan<DmaBufDeviceOffer> offers)
    {
        if (negotiated is not { } id)
        {
            return null;
        }

        foreach (DmaBufDeviceOffer offer in offers)
        {
            if (offer.Device.Id == id)
            {
                return offer.Device;
            }
        }

        return new DrmDevice(id);
    }

    /// <summary>The bytes of a <c>dev_t</c> in host order, as hex - upstream's encode_hex over the value.</summary>
    internal static string EncodeDevice(ulong id)
    {
        unsafe
        {
            return Convert.ToHexStringLower(MemoryMarshal.AsBytes(new ReadOnlySpan<ulong>(ref id)));
        }
    }

    /// <summary>The inverse of <see cref="EncodeDevice"/>, or null for anything that is not eight bytes of hex.</summary>
    internal static ulong? DecodeDevice(string hex)
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        unsafe
        {
            return
                hex.Length == sizeof(ulong) * 2
                && Convert.FromHexString(hex, bytes, out _, out int written)
                    == System.Buffers.OperationStatus.Done
                && written == sizeof(ulong)
                ? MemoryMarshal.Read<ulong>(bytes)
                : null;
        }
    }

    /// <summary><c>{"available-devices": ["&lt;hex dev_t&gt;", ...]}</c>, as video-src-fixate writes it.</summary>
    private static string DeviceIdsJson(ReadOnlySpan<DrmDevice> devices)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteStartArray(AvailableDevicesKey);
            foreach (DrmDevice device in devices)
            {
                json.WriteStringValue(EncodeDevice(device.Id));
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void ValidateFormats(DmaBufDeviceOffer offer, string paramName)
    {
        if (offer.Formats.IsDefaultOrEmpty)
        {
            throw new ArgumentException(
                $"The offer for {offer.Device} names no pixel formats.",
                paramName
            );
        }

        var formats = new HashSet<PixelFormat>();
        foreach (DmaBufFormatModifiers format in offer.Formats)
        {
            if (format.Modifiers.IsDefaultOrEmpty)
            {
                throw new ArgumentException(
                    $"The offer for {offer.Device} names no DRM modifiers for {format.Format}.",
                    paramName
                );
            }

            if (!formats.Add(format.Format))
            {
                throw new ArgumentException(
                    $"The offer for {offer.Device} names {format.Format} twice.",
                    paramName
                );
            }
        }
    }

    /// <summary>Reads the device list; anything malformed is skipped, as upstream skips it.</summary>
    private static void ReadDeviceIds(string text, ImmutableArray<ulong>.Builder into)
    {
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(text));
            bool inDevices = false;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    inDevices = reader.ValueTextEquals(AvailableDevicesKey);
                }
                else if (
                    inDevices
                    && reader.TokenType == JsonTokenType.String
                    && reader.GetString() is { } hex
                    && DecodeDevice(hex) is { } id
                )
                {
                    into.Add(id);
                }
                else if (inDevices && reader.TokenType == JsonTokenType.EndArray)
                {
                    inDevices = false;
                }
            }
        }
        catch (JsonException)
        {
            // Deliberately not logged here: a peer whose list will not parse is treated as naming no
            // devices, which upstream's reader does too, and the negotiation result is logged by the
            // stream that asked.
        }
    }
}
