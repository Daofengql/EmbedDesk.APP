namespace EmbedDesk.Core.Models;

public enum BluetoothTransportRole
{
    BleCentral,
    BlePeripheral,
    ClassicSppClient,
    ClassicSppServer
}

public enum BluetoothDeviceKind
{
    Ble,
    Classic
}

public enum BleAddressType
{
    Unspecified,
    Public,
    Random
}

[Flags]
public enum BleGattProperties
{
    None = 0,
    Broadcast = 1 << 0,
    Read = 1 << 1,
    WriteWithoutResponse = 1 << 2,
    Write = 1 << 3,
    Notify = 1 << 4,
    Indicate = 1 << 5,
    AuthenticatedSignedWrites = 1 << 6,
    ExtendedProperties = 1 << 7
}

public sealed record BluetoothAdapterCapabilities
{
    public bool HasAdapter { get; init; }
    public bool IsRadioOn { get; init; }
    public string AdapterName { get; init; } = "未检测到蓝牙适配器";
    public ulong RawAddress { get; init; }
    public string BluetoothAddressFormatted { get; init; } = "00:00:00:00:00:00";
    public bool IsLowEnergySupported { get; init; }
    public bool IsClassicSupported { get; init; }
    public bool IsCentralRoleSupported { get; init; }
    public bool IsPeripheralRoleSupported { get; init; }
    public bool IsAdvertisingSupported { get; init; }
    public uint MaxAdvertisementDataLength { get; init; }
    public string StatusMessage { get; init; } = string.Empty;
}

public sealed record BleAdStructure(byte Type, string TypeName, byte[] Data, string Summary);

public sealed record BleAdvertisementFrame
{
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;
    public ulong BluetoothAddress { get; init; }
    public string AddressFormatted { get; init; } = string.Empty;
    public BleAddressType AddressType { get; init; }
    public string DeviceName { get; init; } = string.Empty;
    public short Rssi { get; init; }
    public bool IsConnectable { get; init; }
    public bool IsScanResponse { get; init; }
    public short? TxPowerLevelDbm { get; init; }
    public IReadOnlyList<Guid> ServiceUuids { get; init; } = [];
    public ushort? ManufacturerCompanyId { get; init; }
    public string ManufacturerCompanyName { get; init; } = string.Empty;
    public byte[] ManufacturerPayload { get; init; } = [];
    public byte[] RawPayload { get; init; } = [];
    public IReadOnlyList<BleAdStructure> Structures { get; init; } = [];
}

public sealed record BluetoothMappedComPort(string PortName, string Direction, string Description);

public sealed record BluetoothPairedDeviceInfo
{
    public string DeviceId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public ulong RawAddress { get; init; }
    public string AddressFormatted { get; init; } = string.Empty;
    public BluetoothDeviceKind Kind { get; init; } = BluetoothDeviceKind.Classic;
    public bool IsPaired { get; init; }
    public bool IsConnected { get; init; }
    public IReadOnlyList<string> ServiceSummaries { get; init; } = [];
    public IReadOnlyList<BluetoothMappedComPort> MappedComPorts { get; init; } = [];
}

public sealed record BleGattDescriptorInfo(Guid Uuid, string Name);

public sealed record BleGattCharacteristicInfo
{
    public ushort Handle { get; init; }
    public Guid Uuid { get; init; }
    public string Name { get; init; } = string.Empty;
    public BleGattProperties Properties { get; init; }
    public bool IsNotifyEnabled { get; init; }
    public bool IsIndicateEnabled { get; init; }
    public IReadOnlyList<BleGattDescriptorInfo> Descriptors { get; init; } = [];
}

public sealed record BleGattServiceInfo
{
    public ushort Handle { get; init; }
    public Guid Uuid { get; init; }
    public string Name { get; init; } = string.Empty;
    public IReadOnlyList<BleGattCharacteristicInfo> Characteristics { get; init; } = [];
}

public sealed record BleUartPreset(
    string Id,
    string Name,
    Guid ServiceUuid,
    Guid TxCharacteristicUuid,
    Guid RxCharacteristicUuid,
    bool PreferWriteWithoutResponse = true);

public sealed record BlePeripheralCharacteristicSpec
{
    public Guid Uuid { get; init; }
    public string Name { get; init; } = string.Empty;
    public BleGattProperties Properties { get; init; } = BleGattProperties.Read | BleGattProperties.Write | BleGattProperties.Notify;
    public byte[] InitialValue { get; init; } = [];
}

public sealed record BlePeripheralConfig
{
    public string LocalName { get; init; } = "EmbedDesk-BLE";
    public Guid ServiceUuid { get; init; } = Guid.Parse("6E400001-B5A3-F393-E0A9-E50E24DCCA9E");
    public ushort? ManufacturerCompanyId { get; init; } = 0x02E5;
    public string ManufacturerHex { get; init; } = "45 44";
    public bool IsConnectable { get; init; } = true;
    public bool IsDiscoverable { get; init; } = true;
    public IReadOnlyList<BlePeripheralCharacteristicSpec> Characteristics { get; init; } = [];
}

public sealed record BluetoothSessionConfig
{
    public BluetoothTransportRole Role { get; init; } = BluetoothTransportRole.BleCentral;
    public string DeviceAddress { get; init; } = string.Empty;
    public string DeviceName { get; init; } = string.Empty;
    public string BleUartPresetId { get; init; } = "nus";
    public string BleServiceUuid { get; init; } = "6E400001-B5A3-F393-E0A9-E50E24DCCA9E";
    public string BleTxUuid { get; init; } = "6E400002-B5A3-F393-E0A9-E50E24DCCA9E";
    public string BleRxUuid { get; init; } = "6E400003-B5A3-F393-E0A9-E50E24DCCA9E";
    public string RfcommServiceUuid { get; init; } = "00001101-0000-1000-8000-00805F9B34FB";
    public string RfcommServiceName { get; init; } = "EmbedDesk SPP";
    public string PreferredViewMode { get; init; } = "Gatt";
}
