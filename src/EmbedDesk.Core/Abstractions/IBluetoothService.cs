using EmbedDesk.Core.Models;

namespace EmbedDesk.Core.Abstractions;

public interface IBluetoothService
{
    Task<BluetoothAdapterCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default);
    Task<bool> SetRadioPowerAsync(bool turnOn, CancellationToken cancellationToken = default);
    IBleAdvertisementScanner CreateBleScanner();
    Task<IReadOnlyList<BluetoothPairedDeviceInfo>> DiscoverClassicDevicesAsync(bool includeUnpaired = true, CancellationToken cancellationToken = default);
    Task<bool> TryPairDeviceAsync(string deviceId, ulong? bluetoothAddress = null, CancellationToken cancellationToken = default);
    Task<IBleClientSession> ConnectBleAsync(ulong bluetoothAddress, CancellationToken cancellationToken = default);
    Task<IBlePeripheralServer> CreateBlePeripheralAsync(BlePeripheralConfig config, CancellationToken cancellationToken = default);
    Task<IRfcommStreamSession> ConnectRfcommAsync(ulong bluetoothAddress, Guid? serviceUuid = null, string? deviceId = null, CancellationToken cancellationToken = default);
    Task<IRfcommServerSession> StartRfcommServerAsync(Guid serviceUuid, string serviceName, CancellationToken cancellationToken = default);
}

public interface IBleAdvertisementScanner : IAsyncDisposable
{
    bool IsScanning { get; }
    event EventHandler<BleAdvertisementFrame>? AdvertisementReceived;
    event EventHandler<string?>? Stopped;
    Task StartAsync(CancellationToken cancellationToken = default);
    Task StopAsync();
}

public sealed record BleCharacteristicNotification(Guid ServiceUuid, Guid CharacteristicUuid, byte[] Value);

public interface IBleClientSession : IAsyncDisposable
{
    bool IsConnected { get; }
    ulong BluetoothAddress { get; }
    string DeviceName { get; }
    int Mtu { get; }
    event EventHandler<int>? MtuChanged;
    event EventHandler<bool>? ConnectionChanged;
    event EventHandler<BleCharacteristicNotification>? CharacteristicValueChanged;
    Task<IReadOnlyList<BleGattServiceInfo>> DiscoverServicesAsync(bool uncached = true, CancellationToken cancellationToken = default);
    Task<byte[]> ReadCharacteristicAsync(Guid serviceUuid, Guid characteristicUuid, bool uncached = true, CancellationToken cancellationToken = default);
    Task WriteCharacteristicAsync(Guid serviceUuid, Guid characteristicUuid, ReadOnlyMemory<byte> data, bool withoutResponse = false, CancellationToken cancellationToken = default);
    Task SetNotifyAsync(Guid serviceUuid, Guid characteristicUuid, bool enable, bool preferIndicate = false, CancellationToken cancellationToken = default);
}

public sealed record BlePeripheralWriteRequest(Guid CharacteristicUuid, byte[] Value, bool ResponseNeeded, string ClientLabel);
public sealed record BlePeripheralSubscription(Guid CharacteristicUuid, int SubscribedClientCount);

public interface IBlePeripheralServer : IAsyncDisposable
{
    bool IsRunning { get; }
    int SubscribedClientCount { get; }
    string StatusMessage { get; }
    event EventHandler<BlePeripheralWriteRequest>? WriteReceived;
    event EventHandler<BlePeripheralSubscription>? SubscriptionChanged;
    event EventHandler<string>? LogMessage;
    Task StartAsync(CancellationToken cancellationToken = default);
    Task StopAsync();
    Task UpdateCharacteristicValueAsync(Guid characteristicUuid, byte[] value, bool notifyClients = true, CancellationToken cancellationToken = default);
}

public interface IRfcommStreamSession : IAsyncDisposable
{
    bool IsConnected { get; }
    string PeerName { get; }
    string PeerAddress { get; }
    string ServiceName { get; }
    event EventHandler<ReadOnlyMemory<byte>>? DataReceived;
    event EventHandler<string?>? Disconnected;
    Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);
}

public interface IRfcommServerSession : IAsyncDisposable
{
    bool IsListening { get; }
    bool HasClient { get; }
    Guid ServiceUuid { get; }
    string ServiceName { get; }
    string ConnectedPeerLabel { get; }
    event EventHandler<string>? ClientConnected;
    event EventHandler<string?>? ClientDisconnected;
    event EventHandler<ReadOnlyMemory<byte>>? DataReceived;
    event EventHandler<string>? StatusMessage;
    Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);
}
