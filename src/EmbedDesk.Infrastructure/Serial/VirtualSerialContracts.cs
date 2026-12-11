using System.IO.Ports;
using EmbedDesk.Core.Models;

namespace EmbedDesk.Infrastructure.Serial;

/// <summary>Validation helpers for Windows COM port names.</summary>
public static class VirtualSerialPortNames
{
    public static bool IsComName(string? name) => name is { Length: > 3 and <= 12 }
        && name.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
        && name[3..].All(char.IsAsciiDigit)
        && int.TryParse(name[3..], out var number)
        && number > 0;
}

/// <summary>Represents a usbip-win2 virtual COM target (auto-create or existing managed port) for mappings and MCP.</summary>
public sealed record VirtualSerialPair(string PublicPort, string BridgePort, string PhysicalBridgePort, string Problem)
{
    public const string UsbIpBridgeDriver = "usbip-win2";
    public const string UsbIpAutoBridgePort = "USBIPAUTO";

    public bool IsUsbIp => string.Equals(PhysicalBridgePort, UsbIpBridgeDriver, StringComparison.OrdinalIgnoreCase)
        || BridgePort.StartsWith("USBIP", StringComparison.OrdinalIgnoreCase);

    public bool IsUsbIpAutoCreate => string.Equals(BridgePort, UsbIpAutoBridgePort, StringComparison.OrdinalIgnoreCase);

    public string DisplayName => IsUsbIpAutoCreate
        ? "自动新建虚拟串口 (usbip-win2 · 免测试签名)"
        : $"{PublicPort}  (usbip-win2 虚拟串口)";

    public static VirtualSerialPair CreateUsbIpAutoTarget() =>
        new("自动分配 COM", UsbIpAutoBridgePort, UsbIpBridgeDriver, string.Empty);

    public static VirtualSerialPair CreateUsbIpTarget(string comPort, string serialNumber, string problem = "") =>
        new(comPort, "USBIP" + serialNumber, UsbIpBridgeDriver, problem);
}

public sealed record VirtualSerialPeerState(
    bool IsOpen,
    int BaudRate,
    int DataBits,
    Parity Parity,
    StopBits StopBits,
    bool Dtr,
    bool Rts)
{
    public SerialPortSettings ToSettings() => new()
    {
        BaudRate = BaudRate,
        DataBits = DataBits,
        Parity = Parity,
        StopBits = StopBits,
        DtrEnable = Dtr,
        RtsEnable = Rts,
        Handshake = Handshake.None
    };
}

/// <summary>A usbip-win2 backed virtual COM endpoint bridged by <see cref="VirtualSerialBridge"/>.</summary>
public interface IVirtualSerialEndpoint : IAsyncDisposable
{
    VirtualSerialPeerState GetPeerState();
    int Read(byte[] buffer);
    void Write(byte[] buffer);
    void SetReady(bool ready);
    void Discard();
}
