using EmbedDesk.Core.Models;

namespace EmbedDesk.Core.Abstractions;

public interface ISerialPortChannel : IAsyncDisposable
{
    string Id { get; }
    SerialPortSettings Settings { get; }
    bool IsOpen { get; }
    event EventHandler<ReadOnlyMemory<byte>>? DataReceived;
    Task OpenAsync(CancellationToken cancellationToken = default);
    Task CloseAsync(CancellationToken cancellationToken = default);
    Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);
}

public interface ISerialPortFaultNotifier
{
    event EventHandler<string>? Faulted;
}

public interface ISerialPortService
{
    Task<IReadOnlyList<SerialPortDescriptor>> ScanAsync(CancellationToken cancellationToken = default);
    ISerialPortChannel CreateChannel(SerialPortSettings settings);
}

/// <summary>Optional notification raised when the local serial device list may have changed.</summary>
public interface ISerialPortChangeNotifier
{
    event EventHandler? PortsChanged;
}

/// <summary>Optional live controls for bootloaders using a local serial adapter.</summary>
public interface ISerialPortControl
{
    Task SetControlLinesAsync(bool dtrEnable, bool rtsEnable, CancellationToken cancellationToken = default);
    Task SetBaudRateAsync(int baudRate, CancellationToken cancellationToken = default);
}

/// <summary>Live modem input line state reported by a serial channel.</summary>
public readonly record struct SerialPinState(bool CtsHolding, bool DsrHolding, bool CarrierDetect);

/// <summary>Optional live modem pin status and Break signal support for local serial channels.</summary>
public interface ISerialPortPinStatus
{
    SerialPinState PinState { get; }
    event EventHandler<SerialPinState>? PinStateChanged;
    Task SendBreakAsync(int durationMilliseconds = 250, CancellationToken cancellationToken = default);
}

/// <summary>Applies framing and control lines to an already open serial port.</summary>
public interface ISerialPortConfiguration
{
    Task ConfigureAsync(SerialPortSettings settings, CancellationToken cancellationToken = default);
}

public interface IVirtualSerialMapper
{
    Task<IReadOnlyList<string>> CreatePairAsync(string displayName, CancellationToken cancellationToken = default);
    Task RemovePairAsync(IReadOnlyList<string> portNames, CancellationToken cancellationToken = default);
}

public interface ISerialBridgeService
{
    Task<string> StartAsync(SerialBridgeProfile profile, CancellationToken cancellationToken = default);
    Task StopAsync(string bridgeId, CancellationToken cancellationToken = default);
}
