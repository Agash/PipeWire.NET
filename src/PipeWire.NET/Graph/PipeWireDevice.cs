using System.Runtime.Versioning;

namespace PipeWire.NET.Graph;

/// <summary>
/// A hardware device: a sound card, a camera, a Bluetooth headset.
/// </summary>
/// <remarks>
/// <para>
/// A device is not a node. It is the thing nodes are created <em>from</em>: choosing a profile on
/// a card is what makes its sinks and sources appear in the graph, and switching profiles
/// replaces them. A UI that lets someone pick "Pro Audio" over "Analog Stereo" is talking to a
/// device; one that routes audio between applications is talking to nodes.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
public sealed record PipeWireDevice : PipeWireObject
{
    internal PipeWireDevice(
        uint id,
        PipeWirePermissions permissions,
        uint interfaceVersion,
        PipeWireProperties properties
    )
        : base(id, permissions, interfaceVersion, properties) { }

    /// <summary>The module that provides this device.</summary>
    public uint? ModuleId => Properties.Id(PipeWireKeys.ModuleId);

    /// <summary>Stable name, such as <c>alsa_card.pci-0000_e4_00.1</c>.</summary>
    public string? Name => Properties.Text(PipeWireKeys.DeviceName);

    /// <summary>Human-readable name as the device reports it.</summary>
    public string? Description => Properties.Text(PipeWireKeys.DeviceDescription);

    /// <summary>Short display name, where the device offers one.</summary>
    public string? Nick => Properties.Text(PipeWireKeys.DeviceNick);

    /// <summary>Which backend owns it: <c>alsa</c>, <c>v4l2</c>, <c>bluez5</c>, <c>libcamera</c>.</summary>
    public string? Api => Properties.Text(PipeWireKeys.DeviceApi);

    /// <summary>What it carries, such as <c>Audio/Device</c> or <c>Video/Device</c>.</summary>
    public string? MediaClass => Properties.Text(PipeWireKeys.MediaClass);

    /// <summary>The path its backend identifies it by.</summary>
    public string? ObjectPath => Properties.Text(PipeWireKeys.ObjectPath);

    /// <summary>The factory that created it, where the daemon said.</summary>
    public uint? FactoryId => Properties.Id(PipeWireKeys.FactoryId);

    /// <summary>The client that created it, where the daemon said.</summary>
    public uint? ClientId => Properties.Id(PipeWireKeys.ClientId);
}
