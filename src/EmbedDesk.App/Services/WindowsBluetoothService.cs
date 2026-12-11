using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Diagnostics;
using EmbedDesk.Core.Models;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace EmbedDesk.App.Services;

public sealed partial class WindowsBluetoothService : IBluetoothService
{
    private static readonly Regex BtPortComRegex = ComPortPattern();

    public async Task<BluetoothAdapterCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        BluetoothAdapter? adapter = null;
        try { adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(cancellationToken).ConfigureAwait(false); }
        catch (Exception) { adapter = null; }

        if (adapter is null)
        {
            return new BluetoothAdapterCapabilities
            {
                HasAdapter = false,
                IsRadioOn = false,
                AdapterName = "未检测到本机蓝牙适配器",
                StatusMessage = "未检测到本机蓝牙硬件或蓝牙驱动已禁用。"
            };
        }

        Radio? radio = null;
        try { radio = await adapter.GetRadioAsync().AsTask(cancellationToken).ConfigureAwait(false); }
        catch (Exception) { radio = null; }

        var radioOn = radio?.State == RadioState.On;
        var adapterName = string.IsNullOrWhiteSpace(radio?.Name) ? "Windows 蓝牙适配器" : radio!.Name;
        var roleSummary = (adapter.IsCentralRoleSupported, adapter.IsPeripheralRoleSupported) switch
        {
            (true, true) => "支持主机 (Central) + 从机广播 (Peripheral)",
            (true, false) => "支持主机 (Central) · 适配器不支持 BLE 从机角色",
            _ => "经典蓝牙模式"
        };

        return new BluetoothAdapterCapabilities
        {
            HasAdapter = true,
            IsRadioOn = radioOn,
            AdapterName = adapterName,
            RawAddress = adapter.BluetoothAddress,
            BluetoothAddressFormatted = BluetoothAddressFormatter.Format(adapter.BluetoothAddress),
            IsLowEnergySupported = adapter.IsLowEnergySupported,
            IsClassicSupported = adapter.IsClassicSupported,
            IsCentralRoleSupported = adapter.IsCentralRoleSupported,
            IsPeripheralRoleSupported = adapter.IsPeripheralRoleSupported,
            IsAdvertisingSupported = adapter.IsAdvertisementOffloadSupported || adapter.IsLowEnergySupported,
            MaxAdvertisementDataLength = adapter.MaxAdvertisementDataLength,
            StatusMessage = radioOn
                ? $"{adapterName} · 已开启 · {roleSummary}"
                : $"{adapterName} · 蓝牙开关处于关闭状态 ({radio?.State})"
        };
    }

    public async Task<bool> SetRadioPowerAsync(bool turnOn, CancellationToken cancellationToken = default)
    {
        var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(cancellationToken).ConfigureAwait(false);
        if (adapter is null) return false;

        var access = await Radio.RequestAccessAsync().AsTask(cancellationToken).ConfigureAwait(false);
        if (access != RadioAccessStatus.Allowed) return false;

        var radio = await adapter.GetRadioAsync().AsTask(cancellationToken).ConfigureAwait(false);
        if (radio is null) return false;

        var result = await radio.SetStateAsync(turnOn ? RadioState.On : RadioState.Off).AsTask(cancellationToken).ConfigureAwait(false);
        return result == RadioAccessStatus.Allowed;
    }

    public IBleAdvertisementScanner CreateBleScanner() => new WindowsBleAdvertisementScanner();

    public async Task<IReadOnlyList<BluetoothPairedDeviceInfo>> DiscoverClassicDevicesAsync(
        bool includeUnpaired = true,
        CancellationToken cancellationToken = default)
    {
        var mappedPorts = QueryBluetoothComPorts();
        var results = new Dictionary<ulong, BluetoothPairedDeviceInfo>();

        await CollectClassicBySelectorAsync(
            BluetoothDevice.GetDeviceSelectorFromPairingState(true),
            isPaired: true,
            mappedPorts,
            results,
            cancellationToken).ConfigureAwait(false);

        if (includeUnpaired)
        {
            await CollectClassicBySelectorAsync(
                BluetoothDevice.GetDeviceSelectorFromPairingState(false),
                isPaired: false,
                mappedPorts,
                results,
                cancellationToken).ConfigureAwait(false);
        }

        return results.Values
            .OrderByDescending(d => d.IsConnected)
            .ThenByDescending(d => d.IsPaired)
            .ThenByDescending(d => d.MappedComPorts.Count)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static async Task CollectClassicBySelectorAsync(
        string selector,
        bool isPaired,
        Dictionary<string, List<BluetoothMappedComPort>> mappedPorts,
        Dictionary<ulong, BluetoothPairedDeviceInfo> results,
        CancellationToken cancellationToken)
    {
        var infos = await DeviceInformation.FindAllAsync(selector).AsTask(cancellationToken).ConfigureAwait(false);
        foreach (var info in infos)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BluetoothDevice? bt = null;
            try
            {
                bt = await BluetoothDevice.FromIdAsync(info.Id).AsTask(cancellationToken).ConfigureAwait(false);
                if (bt is null) continue;
                var mac = bt.BluetoothAddress;
                var hexMac = mac.ToString("X12", CultureInfo.InvariantCulture);
                var coms = mappedPorts.TryGetValue(hexMac, out var list) ? [.. list] : Array.Empty<BluetoothMappedComPort>();
                var name = string.IsNullOrWhiteSpace(bt.Name) ? info.Name : bt.Name;
                if (string.IsNullOrWhiteSpace(name)) name = BluetoothAddressFormatter.Format(mac);

                var serviceNames = new List<string>();
                if (isPaired)
                {
                    try
                    {
                        var rf = await bt.GetRfcommServicesAsync(BluetoothCacheMode.Cached).AsTask(cancellationToken).ConfigureAwait(false);
                        foreach (var svc in rf.Services)
                        {
                            using (svc)
                            {
                                var desc = svc.ServiceId.Uuid == BluetoothUuidCatalog.SerialPortProfileUuid
                                    ? "SPP 串口 (1101)"
                                    : BluetoothUuidCatalog.FormatShortOrFull(svc.ServiceId.Uuid);
                                if (!serviceNames.Contains(desc)) serviceNames.Add(desc);
                            }
                        }
                    }
                    catch (Exception) { }
                }

                results[mac] = new BluetoothPairedDeviceInfo
                {
                    DeviceId = info.Id,
                    Name = name,
                    RawAddress = mac,
                    AddressFormatted = BluetoothAddressFormatter.Format(mac),
                    Kind = BluetoothDeviceKind.Classic,
                    IsPaired = isPaired || bt.DeviceInformation?.Pairing?.IsPaired == true,
                    IsConnected = bt.ConnectionStatus == BluetoothConnectionStatus.Connected,
                    ServiceSummaries = serviceNames,
                    MappedComPorts = coms
                };
            }
            catch (Exception)
            {
            }
            finally
            {
                bt?.Dispose();
            }
        }
    }

    public async Task<bool> TryPairDeviceAsync(string deviceId, ulong? bluetoothAddress = null, CancellationToken cancellationToken = default)
    {
        DeviceInformation? devInfo = null;
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            try { devInfo = await DeviceInformation.CreateFromIdAsync(deviceId).AsTask(cancellationToken).ConfigureAwait(false); }
            catch (Exception) { devInfo = null; }
        }

        BluetoothDevice? classicDev = null;
        BluetoothLEDevice? bleDev = null;
        try
        {
            if (devInfo is null && bluetoothAddress is { } addr)
            {
                try
                {
                    bleDev = await BluetoothLEDevice.FromBluetoothAddressAsync(addr).AsTask(cancellationToken).ConfigureAwait(false);
                    devInfo = bleDev?.DeviceInformation;
                }
                catch (Exception) { }

                if (devInfo is null)
                {
                    classicDev = await BluetoothDevice.FromBluetoothAddressAsync(addr).AsTask(cancellationToken).ConfigureAwait(false);
                    devInfo = classicDev?.DeviceInformation;
                }
            }

            if (devInfo is null) return false;
            if (devInfo.Pairing.IsPaired) return true;
            if (!devInfo.Pairing.CanPair) return false;

            var custom = devInfo.Pairing.Custom;
            custom.PairingRequested += OnCustomPairingRequested;
            try
            {
                var result = await custom.PairAsync(
                    DevicePairingKinds.ConfirmOnly | DevicePairingKinds.ProvidePin | DevicePairingKinds.ConfirmPinMatch)
                    .AsTask(cancellationToken).ConfigureAwait(false);
                return result.Status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired;
            }
            finally
            {
                custom.PairingRequested -= OnCustomPairingRequested;
            }
        }
        finally
        {
            classicDev?.Dispose();
            bleDev?.Dispose();
        }
    }

    private static void OnCustomPairingRequested(DeviceInformationCustomPairing sender, DevicePairingRequestedEventArgs args)
    {
        switch (args.PairingKind)
        {
            case DevicePairingKinds.ConfirmOnly:
            case DevicePairingKinds.ConfirmPinMatch:
                args.Accept();
                break;
            case DevicePairingKinds.ProvidePin:
                args.Accept("1234");
                break;
        }
    }

    public async Task<IBleClientSession> ConnectBleAsync(ulong bluetoothAddress, CancellationToken cancellationToken = default)
    {
        var session = new WindowsBleClientSession(bluetoothAddress);
        try
        {
            await session.ConnectAsync(cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<IBlePeripheralServer> CreateBlePeripheralAsync(BlePeripheralConfig config, CancellationToken cancellationToken = default)
    {
        var caps = await GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        if (!caps.HasAdapter)
            throw new InvalidOperationException("未检测到蓝牙适配器，无法启动 BLE 从机模式。");
        if (!caps.IsRadioOn)
            throw new InvalidOperationException("蓝牙开关处于关闭状态，请先开启系统蓝牙。");
        if (!caps.IsPeripheralRoleSupported)
            throw new NotSupportedException($"当前蓝牙适配器 ({caps.AdapterName}) 或驱动不支持 BLE 从机/外设 (Peripheral Role)。");

        return new WindowsBlePeripheralServer(config);
    }

    public async Task<IRfcommStreamSession> ConnectRfcommAsync(
        ulong bluetoothAddress,
        Guid? serviceUuid = null,
        string? deviceId = null,
        CancellationToken cancellationToken = default)
    {
        var session = new WindowsRfcommStreamSession();
        try
        {
            await session.ConnectAsync(bluetoothAddress, serviceUuid ?? BluetoothUuidCatalog.SerialPortProfileUuid, deviceId, cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<IRfcommServerSession> StartRfcommServerAsync(Guid serviceUuid, string serviceName, CancellationToken cancellationToken = default)
    {
        var server = new WindowsRfcommServerSession(serviceUuid, serviceName);
        try
        {
            await server.StartAsync(cancellationToken).ConfigureAwait(false);
            return server;
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static Dictionary<string, List<BluetoothMappedComPort>> QueryBluetoothComPorts()
    {
        var map = new Dictionary<string, List<BluetoothMappedComPort>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, PNPDeviceID, Description FROM Win32_PnPEntity WHERE PNPClass = 'Ports' AND PNPDeviceID LIKE 'BTHENUM%'");
            foreach (ManagementObject obj in searcher.Get())
            {
                var pnp = obj["PNPDeviceID"]?.ToString() ?? string.Empty;
                var name = obj["Name"]?.ToString() ?? string.Empty;
                var desc = obj["Description"]?.ToString() ?? name;
                var comMatch = BtPortComRegex.Match(name);
                if (!comMatch.Success) continue;
                var portName = comMatch.Groups[1].Value.ToUpperInvariant();

                // Extract 12-hex remote MAC from PNPDeviceID: e.g. BLUETOOTHDEVICE_XXXXXXXXXXXX or _XXXXXXXXXXXX\
                var mac = ExtractMacFromPnpId(pnp);
                if (string.IsNullOrEmpty(mac)) continue;

                var direction = name.Contains("传入", StringComparison.OrdinalIgnoreCase) || name.Contains("Incoming", StringComparison.OrdinalIgnoreCase)
                    ? "传入"
                    : "传出 SPP";
                if (!map.TryGetValue(mac, out var list))
                {
                    list = [];
                    map[mac] = list;
                }
                if (list.All(item => !string.Equals(item.PortName, portName, StringComparison.OrdinalIgnoreCase)))
                    list.Add(new BluetoothMappedComPort(portName, direction, desc));
            }
        }
        catch (Exception)
        {
        }
        return map;
    }

    private static string? ExtractMacFromPnpId(string pnp)
    {
        var idx = pnp.IndexOf("BLUETOOTHDEVICE_", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0 && idx + 16 + 12 <= pnp.Length)
        {
            var candidate = pnp.Substring(idx + 16, 12);
            if (candidate.All(Uri.IsHexDigit)) return candidate.ToUpperInvariant();
        }
        foreach (var part in pnp.Split('\\', '_', '&'))
        {
            if (part.Length == 12 && !part.Equals("000000000000", StringComparison.Ordinal) && part.All(Uri.IsHexDigit))
                return part.ToUpperInvariant();
        }
        return null;
    }

    [GeneratedRegex(@"\((COM\d+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex ComPortPattern();

    private sealed class WindowsBleAdvertisementScanner : IBleAdvertisementScanner
    {
        private BluetoothLEAdvertisementWatcher? _watcher;
        private bool _disposed;

        public bool IsScanning { get; private set; }
        public event EventHandler<BleAdvertisementFrame>? AdvertisementReceived;
        public event EventHandler<string?>? Stopped;

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_watcher is not null) return Task.CompletedTask;

            var watcher = new BluetoothLEAdvertisementWatcher
            {
                ScanningMode = BluetoothLEScanningMode.Active
            };
            watcher.Received += OnWatcherReceived;
            watcher.Stopped += OnWatcherStopped;
            _watcher = watcher;
            IsScanning = true;
            try
            {
                watcher.Start();
            }
            catch
            {
                IsScanning = false;
                watcher.Received -= OnWatcherReceived;
                watcher.Stopped -= OnWatcherStopped;
                _watcher = null;
                throw;
            }
            return Task.CompletedTask;
        }

        public Task StopAsync()
        {
            if (_watcher is { } watcher)
            {
                IsScanning = false;
                try { watcher.Stop(); }
                catch (Exception) { }
            }
            return Task.CompletedTask;
        }

        private void OnWatcherReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
        {
            try
            {
                var ad = args.Advertisement;
                var structures = new List<BleAdStructure>(ad.DataSections.Count);
                var raw = new List<byte>(64);
                foreach (var sec in ad.DataSections)
                {
                    var bytes = sec.Data.ToArray();
                    structures.Add(BleAdStructureParser.DescribeSection(sec.DataType, bytes));
                    raw.Add((byte)Math.Min(255, bytes.Length + 1));
                    raw.Add(sec.DataType);
                    raw.AddRange(bytes);
                }

                ushort? companyId = null;
                string companyName = string.Empty;
                byte[] mPayload = [];
                if (ad.ManufacturerData.Count > 0)
                {
                    var m = ad.ManufacturerData[0];
                    companyId = m.CompanyId;
                    companyName = BluetoothUuidCatalog.DescribeCompany(m.CompanyId);
                    mPayload = m.Data.ToArray();
                }

                var frame = new BleAdvertisementFrame
                {
                    Timestamp = args.Timestamp,
                    BluetoothAddress = args.BluetoothAddress,
                    AddressFormatted = BluetoothAddressFormatter.Format(args.BluetoothAddress),
                    AddressType = args.BluetoothAddressType switch
                    {
                        BluetoothAddressType.Public => BleAddressType.Public,
                        BluetoothAddressType.Random => BleAddressType.Random,
                        _ => BleAddressType.Unspecified
                    },
                    DeviceName = ad.LocalName ?? string.Empty,
                    Rssi = args.RawSignalStrengthInDBm,
                    IsConnectable = args.IsConnectable,
                    IsScanResponse = args.IsScanResponse,
                    TxPowerLevelDbm = args.TransmitPowerLevelInDBm,
                    ServiceUuids = [.. ad.ServiceUuids],
                    ManufacturerCompanyId = companyId,
                    ManufacturerCompanyName = companyName,
                    ManufacturerPayload = mPayload,
                    RawPayload = [.. raw],
                    Structures = structures
                };
                AdvertisementReceived?.Invoke(this, frame);
            }
            catch (Exception)
            {
            }
        }

        private void OnWatcherStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
        {
            IsScanning = false;
            var reason = args.Error == BluetoothError.Success ? null : $"扫描停止: {args.Error}";
            Stopped?.Invoke(this, reason);
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            await StopAsync().ConfigureAwait(false);
            if (_watcher is { } watcher)
            {
                watcher.Received -= OnWatcherReceived;
                watcher.Stopped -= OnWatcherStopped;
                _watcher = null;
            }
        }
    }

    private sealed class WindowsBleClientSession(ulong address) : IBleClientSession
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly List<GattDeviceService> _services = [];
        private readonly Dictionary<(Guid Svc, Guid Chr), GattCharacteristic> _charMap = [];
        private readonly HashSet<(Guid Svc, Guid Chr)> _subscribed = [];
        private BluetoothLEDevice? _device;
        private GattSession? _gattSession;
        private bool _disposed;

        public bool IsConnected => !_disposed && _device?.ConnectionStatus == BluetoothConnectionStatus.Connected;
        public ulong BluetoothAddress { get; } = address;
        public string DeviceName { get; private set; } = BluetoothAddressFormatter.Format(address);
        public int Mtu { get; private set; } = BleMtuStreamFramer.DefaultAttMtu;

        public event EventHandler<int>? MtuChanged;
        public event EventHandler<bool>? ConnectionChanged;
        public event EventHandler<BleCharacteristicNotification>? CharacteristicValueChanged;

        public async Task ConnectAsync(CancellationToken cancellationToken)
        {
            var device = await BluetoothLEDevice.FromBluetoothAddressAsync(BluetoothAddress).AsTask(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"无法创建蓝牙 LE 设备对象 ({BluetoothAddressFormatter.Format(BluetoothAddress)})，请确认设备在广播范围内且蓝牙已开启。");

            _device = device;
            if (!string.IsNullOrWhiteSpace(device.Name)) DeviceName = device.Name;
            device.ConnectionStatusChanged += OnDeviceConnectionStatusChanged;
            device.NameChanged += OnDeviceNameChanged;

            try
            {
                _gattSession = await GattSession.FromDeviceIdAsync(device.BluetoothDeviceId).AsTask(cancellationToken).ConfigureAwait(false);
                if (_gattSession is not null)
                {
                    _gattSession.MaintainConnection = true;
                    Mtu = _gattSession.MaxPduSize;
                    _gattSession.MaxPduSizeChanged += OnMaxPduSizeChanged;
                }
            }
            catch (Exception)
            {
            }

            // Force an initial uncached service discovery to trigger link establishment & surface connection errors immediately
            await DiscoverServicesAsync(uncached: true, cancellationToken).ConfigureAwait(false);
            ConnectionChanged?.Invoke(this, true);
        }

        public async Task<IReadOnlyList<BleGattServiceInfo>> DiscoverServicesAsync(bool uncached = true, CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed || _device is null, this);
                ClearCachedServicesLocked();

                var mode = uncached ? BluetoothCacheMode.Uncached : BluetoothCacheMode.Cached;
                var result = await _device!.GetGattServicesAsync(mode).AsTask(cancellationToken).ConfigureAwait(false);
                if (result.Status != GattCommunicationStatus.Success)
                    throw new InvalidOperationException($"GATT 服务发现失败: {result.Status}（设备可能离线、不可连接或需要系统配对）。");

                var svcInfos = new List<BleGattServiceInfo>(result.Services.Count);
                foreach (var svc in result.Services)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _services.Add(svc);
                    var chResult = await svc.GetCharacteristicsAsync(mode).AsTask(cancellationToken).ConfigureAwait(false);
                    var chInfos = new List<BleGattCharacteristicInfo>();
                    if (chResult.Status == GattCommunicationStatus.Success)
                    {
                        foreach (var ch in chResult.Characteristics)
                        {
                            _charMap[(svc.Uuid, ch.Uuid)] = ch;
                            ch.ValueChanged += OnCharacteristicValueChanged;

                            var descInfos = new List<BleGattDescriptorInfo>();
                            try
                            {
                                var descResult = await ch.GetDescriptorsAsync(mode).AsTask(cancellationToken).ConfigureAwait(false);
                                if (descResult.Status == GattCommunicationStatus.Success)
                                {
                                    foreach (var d in descResult.Descriptors)
                                        descInfos.Add(new BleGattDescriptorInfo(d.Uuid, BluetoothUuidCatalog.DescribeDescriptor(d.Uuid)));
                                }
                            }
                            catch (Exception) { }

                            chInfos.Add(new BleGattCharacteristicInfo
                            {
                                Handle = ch.AttributeHandle,
                                Uuid = ch.Uuid,
                                Name = BluetoothUuidCatalog.DescribeCharacteristic(ch.Uuid),
                                Properties = MapProperties(ch.CharacteristicProperties),
                                Descriptors = descInfos
                            });
                        }
                    }

                    svcInfos.Add(new BleGattServiceInfo
                    {
                        Handle = svc.AttributeHandle,
                        Uuid = svc.Uuid,
                        Name = BluetoothUuidCatalog.DescribeService(svc.Uuid),
                        Characteristics = chInfos
                    });
                }

                if (_gattSession is not null && _gattSession.MaxPduSize > 0)
                {
                    Mtu = _gattSession.MaxPduSize;
                }
                return svcInfos;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<byte[]> ReadCharacteristicAsync(Guid serviceUuid, Guid characteristicUuid, bool uncached = true, CancellationToken cancellationToken = default)
        {
            var ch = await ResolveCharacteristicAsync(serviceUuid, characteristicUuid, cancellationToken).ConfigureAwait(false);
            var res = await ch.ReadValueAsync(uncached ? BluetoothCacheMode.Uncached : BluetoothCacheMode.Cached).AsTask(cancellationToken).ConfigureAwait(false);
            if (res.Status != GattCommunicationStatus.Success)
                throw new InvalidOperationException($"读取特征 {BluetoothUuidCatalog.FormatShortOrFull(characteristicUuid)} 失败: {res.Status}（错误码: {res.ProtocolError?.ToString(CultureInfo.InvariantCulture) ?? "-"}）");
            return res.Value?.ToArray() ?? [];
        }

        public async Task WriteCharacteristicAsync(Guid serviceUuid, Guid characteristicUuid, ReadOnlyMemory<byte> data, bool withoutResponse = false, CancellationToken cancellationToken = default)
        {
            var ch = await ResolveCharacteristicAsync(serviceUuid, characteristicUuid, cancellationToken).ConfigureAwait(false);
            var option = withoutResponse && ch.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)
                ? GattWriteOption.WriteWithoutResponse
                : GattWriteOption.WriteWithResponse;

            var res = await ch.WriteValueWithResultAsync(data.ToArray().AsBuffer(), option).AsTask(cancellationToken).ConfigureAwait(false);
            if (res.Status != GattCommunicationStatus.Success)
                throw new InvalidOperationException($"写入特征 {BluetoothUuidCatalog.FormatShortOrFull(characteristicUuid)} 失败: {res.Status}（错误码: {res.ProtocolError?.ToString(CultureInfo.InvariantCulture) ?? "-"}）");
        }

        public async Task SetNotifyAsync(Guid serviceUuid, Guid characteristicUuid, bool enable, bool preferIndicate = false, CancellationToken cancellationToken = default)
        {
            var ch = await ResolveCharacteristicAsync(serviceUuid, characteristicUuid, cancellationToken).ConfigureAwait(false);
            var cccd = GattClientCharacteristicConfigurationDescriptorValue.None;
            if (enable)
            {
                if (preferIndicate && ch.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Indicate))
                    cccd = GattClientCharacteristicConfigurationDescriptorValue.Indicate;
                else if (ch.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify))
                    cccd = GattClientCharacteristicConfigurationDescriptorValue.Notify;
                else if (ch.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Indicate))
                    cccd = GattClientCharacteristicConfigurationDescriptorValue.Indicate;
                else
                    throw new InvalidOperationException("该特征值既不支持 Notify 也不支持 Indicate。");
            }

            var status = await ch.WriteClientCharacteristicConfigurationDescriptorAsync(cccd).AsTask(cancellationToken).ConfigureAwait(false);
            if (status != GattCommunicationStatus.Success)
                throw new InvalidOperationException($"设置 CCCD ({cccd}) 失败: {status}");

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (enable) _subscribed.Add((serviceUuid, characteristicUuid));
                else _subscribed.Remove((serviceUuid, characteristicUuid));
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<GattCharacteristic> ResolveCharacteristicAsync(Guid serviceUuid, Guid characteristicUuid, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed || _device is null, this);
                if (_charMap.TryGetValue((serviceUuid, characteristicUuid), out var ch)) return ch;
                if (serviceUuid == Guid.Empty)
                {
                    var match = _charMap.FirstOrDefault(kv => kv.Key.Chr == characteristicUuid).Value;
                    if (match is not null) return match;
                }
            }
            finally
            {
                _gate.Release();
            }
            throw new InvalidOperationException($"未在当前设备中找到特征值 {BluetoothUuidCatalog.FormatShortOrFull(characteristicUuid)}。请先刷新服务或检查 UUID。");
        }

        private void ClearCachedServicesLocked()
        {
            foreach (var ch in _charMap.Values) ch.ValueChanged -= OnCharacteristicValueChanged;
            _charMap.Clear();
            _subscribed.Clear();
            foreach (var svc in _services)
            {
                try { svc.Dispose(); }
                catch (Exception) { }
            }
            _services.Clear();
        }

        private void OnCharacteristicValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
        {
            try
            {
                var svcUuid = sender.Service?.Uuid ?? Guid.Empty;
                var val = args.CharacteristicValue?.ToArray() ?? [];
                CharacteristicValueChanged?.Invoke(this, new BleCharacteristicNotification(svcUuid, sender.Uuid, val));
            }
            catch (Exception)
            {
            }
        }

        private void OnMaxPduSizeChanged(GattSession sender, object args)
        {
            Mtu = sender.MaxPduSize;
            MtuChanged?.Invoke(this, Mtu);
        }

        private void OnDeviceConnectionStatusChanged(BluetoothLEDevice sender, object args)
        {
            ConnectionChanged?.Invoke(this, sender.ConnectionStatus == BluetoothConnectionStatus.Connected);
        }

        private void OnDeviceNameChanged(BluetoothLEDevice sender, object args)
        {
            if (!string.IsNullOrWhiteSpace(sender.Name)) DeviceName = sender.Name;
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                foreach (var key in _subscribed.ToArray())
                {
                    if (_charMap.TryGetValue(key, out var ch))
                    {
                        try { await ch.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.None).AsTask().ConfigureAwait(false); }
                        catch (Exception) { }
                    }
                }
                ClearCachedServicesLocked();
                if (_gattSession is { } gs)
                {
                    gs.MaxPduSizeChanged -= OnMaxPduSizeChanged;
                    gs.MaintainConnection = false;
                    gs.Dispose();
                    _gattSession = null;
                }
                if (_device is { } dev)
                {
                    dev.ConnectionStatusChanged -= OnDeviceConnectionStatusChanged;
                    dev.NameChanged -= OnDeviceNameChanged;
                    dev.Dispose();
                    _device = null;
                }
            }
            finally
            {
                _gate.Release();
                _gate.Dispose();
            }
        }

        private static BleGattProperties MapProperties(GattCharacteristicProperties props)
        {
            var mapped = BleGattProperties.None;
            if (props.HasFlag(GattCharacteristicProperties.Broadcast)) mapped |= BleGattProperties.Broadcast;
            if (props.HasFlag(GattCharacteristicProperties.Read)) mapped |= BleGattProperties.Read;
            if (props.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)) mapped |= BleGattProperties.WriteWithoutResponse;
            if (props.HasFlag(GattCharacteristicProperties.Write)) mapped |= BleGattProperties.Write;
            if (props.HasFlag(GattCharacteristicProperties.Notify)) mapped |= BleGattProperties.Notify;
            if (props.HasFlag(GattCharacteristicProperties.Indicate)) mapped |= BleGattProperties.Indicate;
            return mapped;
        }
    }

    private sealed class WindowsBlePeripheralServer(BlePeripheralConfig config) : IBlePeripheralServer
    {
        private readonly object _gate = new();
        private readonly Dictionary<Guid, GattLocalCharacteristic> _chars = [];
        private readonly Dictionary<Guid, byte[]> _values = [];
        private GattServiceProvider? _provider;
        private BluetoothLEAdvertisementPublisher? _customAdvPublisher;
        private bool _disposed;

        public bool IsRunning { get; private set; }
        public int SubscribedClientCount { get; private set; }
        public string StatusMessage { get; private set; } = "未启动";

        public event EventHandler<BlePeripheralWriteRequest>? WriteReceived;
        public event EventHandler<BlePeripheralSubscription>? SubscriptionChanged;
        public event EventHandler<string>? LogMessage;

        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsRunning) return;

            var createResult = await GattServiceProvider.CreateAsync(config.ServiceUuid).AsTask(cancellationToken).ConfigureAwait(false);
            if (createResult.Error != BluetoothError.Success)
                throw new InvalidOperationException($"创建本地 GATT 服务失败: {createResult.Error}");

            _provider = createResult.ServiceProvider;
            _provider.AdvertisementStatusChanged += OnAdvertisementStatusChanged;

            var specs = config.Characteristics.Count > 0
                ? config.Characteristics
                :
                [
                    new BlePeripheralCharacteristicSpec
                    {
                        Uuid = BluetoothUuidCatalog.NordicUartRxCharUuid,
                        Name = "RX Write",
                        Properties = BleGattProperties.Write | BleGattProperties.WriteWithoutResponse
                    },
                    new BlePeripheralCharacteristicSpec
                    {
                        Uuid = BluetoothUuidCatalog.NordicUartTxCharUuid,
                        Name = "TX Notify / Read",
                        Properties = BleGattProperties.Read | BleGattProperties.Notify,
                        InitialValue = "EmbedDesk BLE"u8.ToArray()
                    }
                ];

            foreach (var spec in specs)
            {
                var winProps = GattCharacteristicProperties.None;
                if (spec.Properties.HasFlag(BleGattProperties.Read)) winProps |= GattCharacteristicProperties.Read;
                if (spec.Properties.HasFlag(BleGattProperties.Write)) winProps |= GattCharacteristicProperties.Write;
                if (spec.Properties.HasFlag(BleGattProperties.WriteWithoutResponse)) winProps |= GattCharacteristicProperties.WriteWithoutResponse;
                if (spec.Properties.HasFlag(BleGattProperties.Notify)) winProps |= GattCharacteristicProperties.Notify;
                if (spec.Properties.HasFlag(BleGattProperties.Indicate)) winProps |= GattCharacteristicProperties.Indicate;

                var chParams = new GattLocalCharacteristicParameters
                {
                    CharacteristicProperties = winProps,
                    ReadProtectionLevel = GattProtectionLevel.Plain,
                    WriteProtectionLevel = GattProtectionLevel.Plain,
                    UserDescription = string.IsNullOrWhiteSpace(spec.Name) ? spec.Uuid.ToString() : spec.Name
                };

                var chRes = await _provider.Service.CreateCharacteristicAsync(spec.Uuid, chParams).AsTask(cancellationToken).ConfigureAwait(false);
                if (chRes.Error != BluetoothError.Success)
                    throw new InvalidOperationException($"创建 GATT 特征值 {spec.Uuid} 失败: {chRes.Error}");

                var localChar = chRes.Characteristic;
                lock (_gate)
                {
                    _chars[spec.Uuid] = localChar;
                    _values[spec.Uuid] = spec.InitialValue.ToArray();
                }

                localChar.ReadRequested += OnReadRequested;
                localChar.WriteRequested += OnWriteRequested;
                localChar.SubscribedClientsChanged += OnSubscribedClientsChanged;
            }

            _provider.StartAdvertising(new GattServiceProviderAdvertisingParameters
            {
                IsConnectable = config.IsConnectable,
                IsDiscoverable = config.IsDiscoverable
            });

            // Try optional Manufacturer advertisement if specified (non-fatal if adapter limits concurrent publishers)
            if (config.ManufacturerCompanyId is { } cid)
            {
                try
                {
                    var mPayload = BleAdStructureParser.ParseOptionalHex(config.ManufacturerHex);
                    var adv = new BluetoothLEAdvertisement();
                    if (!string.IsNullOrWhiteSpace(config.LocalName))
                        adv.LocalName = config.LocalName.Trim();
                    adv.ManufacturerData.Add(new BluetoothLEManufacturerData(cid, mPayload.AsBuffer()));
                    _customAdvPublisher = new BluetoothLEAdvertisementPublisher(adv);
                    _customAdvPublisher.Start();
                }
                catch (Exception ex)
                {
                    LogMessage?.Invoke(this, $"自定义厂商广播未单独启用（GATT 主广播正常运行）：{ex.Message}");
                    _customAdvPublisher = null;
                }
            }

            IsRunning = true;
            StatusMessage = $"已开启 BLE 从机广播 · 服务 {BluetoothUuidCatalog.FormatShortOrFull(config.ServiceUuid)}";
            LogMessage?.Invoke(this, StatusMessage);
        }

        public async Task UpdateCharacteristicValueAsync(Guid characteristicUuid, byte[] value, bool notifyClients = true, CancellationToken cancellationToken = default)
        {
            GattLocalCharacteristic? ch;
            lock (_gate)
            {
                _values[characteristicUuid] = value.ToArray();
                _chars.TryGetValue(characteristicUuid, out ch);
            }
            if (notifyClients && ch is not null && ch.SubscribedClients.Count > 0)
            {
                await ch.NotifyValueAsync(value.AsBuffer()).AsTask(cancellationToken).ConfigureAwait(false);
            }
        }

        private void OnReadRequested(GattLocalCharacteristic sender, GattReadRequestedEventArgs args)
        {
            var deferral = args.GetDeferral();
            _ = HandleReadAsync(sender, args, deferral);
        }

        private async Task HandleReadAsync(GattLocalCharacteristic sender, GattReadRequestedEventArgs args, Windows.Foundation.Deferral deferral)
        {
            try
            {
                var req = await args.GetRequestAsync().AsTask().ConfigureAwait(false);
                byte[] val;
                lock (_gate) _values.TryGetValue(sender.Uuid, out val!);
                val ??= [];
                if (req.Offset > 0 && req.Offset < val.Length) val = val[(int)req.Offset..];
                else if (req.Offset >= val.Length && val.Length > 0) val = [];
                req.RespondWithValue(val.AsBuffer());
                LogMessage?.Invoke(this, $"远端主机读取 {BluetoothUuidCatalog.FormatShortOrFull(sender.Uuid)} ({val.Length} B)");
            }
            catch (Exception)
            {
            }
            finally
            {
                deferral.Complete();
            }
        }

        private void OnWriteRequested(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
        {
            var deferral = args.GetDeferral();
            _ = HandleWriteAsync(sender, args, deferral);
        }

        private async Task HandleWriteAsync(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args, Windows.Foundation.Deferral deferral)
        {
            try
            {
                var req = await args.GetRequestAsync().AsTask().ConfigureAwait(false);
                var data = req.Value?.ToArray() ?? [];
                lock (_gate) _values[sender.Uuid] = data;
                var respNeeded = req.Option == GattWriteOption.WriteWithResponse;
                if (respNeeded) req.Respond();
                WriteReceived?.Invoke(this, new BlePeripheralWriteRequest(sender.Uuid, data, respNeeded, args.Session.DeviceId.Id));
            }
            catch (Exception)
            {
            }
            finally
            {
                deferral.Complete();
            }
        }

        private void OnSubscribedClientsChanged(GattLocalCharacteristic sender, object args)
        {
            int count;
            lock (_gate) count = _chars.Values.Sum(c => c.SubscribedClients.Count);
            SubscribedClientCount = count;
            SubscriptionChanged?.Invoke(this, new BlePeripheralSubscription(sender.Uuid, sender.SubscribedClients.Count));
            LogMessage?.Invoke(this, $"特征 {BluetoothUuidCatalog.FormatShortOrFull(sender.Uuid)} 当前订阅客户端数：{sender.SubscribedClients.Count}");
        }

        private void OnAdvertisementStatusChanged(GattServiceProvider sender, GattServiceProviderAdvertisementStatusChangedEventArgs args)
        {
            StatusMessage = $"GATT 广播状态：{args.Status}" + (args.Error != BluetoothError.Success ? $" ({args.Error})" : string.Empty);
            LogMessage?.Invoke(this, StatusMessage);
        }

        public Task StopAsync()
        {
            IsRunning = false;
            try { _customAdvPublisher?.Stop(); }
            catch (Exception) { }
            _customAdvPublisher = null;

            if (_provider is { } provider)
            {
                try { provider.StopAdvertising(); }
                catch (Exception) { }
                provider.AdvertisementStatusChanged -= OnAdvertisementStatusChanged;
                _provider = null;
            }
            lock (_gate)
            {
                foreach (var ch in _chars.Values)
                {
                    ch.ReadRequested -= OnReadRequested;
                    ch.WriteRequested -= OnWriteRequested;
                    ch.SubscribedClientsChanged -= OnSubscribedClientsChanged;
                }
                _chars.Clear();
            }
            SubscribedClientCount = 0;
            return Task.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            await StopAsync().ConfigureAwait(false);
        }
    }

    private sealed class WindowsRfcommStreamSession : IRfcommStreamSession
    {
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly CancellationTokenSource _cts = new();
        private BluetoothDevice? _device;
        private RfcommDeviceService? _service;
        private StreamSocket? _socket;
        private Task? _readTask;
        private bool _disposed;

        public bool IsConnected => !_disposed && _socket is not null;
        public string PeerName { get; private set; } = string.Empty;
        public string PeerAddress { get; private set; } = string.Empty;
        public string ServiceName { get; private set; } = "SPP";

        public event EventHandler<ReadOnlyMemory<byte>>? DataReceived;
        public event EventHandler<string?>? Disconnected;

        public async Task ConnectAsync(ulong address, Guid serviceUuid, string? deviceId, CancellationToken cancellationToken)
        {
            _device = !string.IsNullOrWhiteSpace(deviceId)
                ? await BluetoothDevice.FromIdAsync(deviceId).AsTask(cancellationToken).ConfigureAwait(false)
                : await BluetoothDevice.FromBluetoothAddressAsync(address).AsTask(cancellationToken).ConfigureAwait(false);

            if (_device is null)
                throw new InvalidOperationException($"未找到经典蓝牙设备 ({BluetoothAddressFormatter.Format(address)})。");

            PeerAddress = BluetoothAddressFormatter.Format(_device.BluetoothAddress);
            PeerName = string.IsNullOrWhiteSpace(_device.Name) ? PeerAddress : _device.Name;

            var servicesResult = await _device.GetRfcommServicesForIdAsync(RfcommServiceId.FromUuid(serviceUuid), BluetoothCacheMode.Uncached)
                .AsTask(cancellationToken).ConfigureAwait(false);
            if (servicesResult.Error != BluetoothError.Success || servicesResult.Services.Count == 0)
            {
                throw new InvalidOperationException(
                    $"设备 {PeerName} 未返回 RFCOMM 服务 {BluetoothUuidCatalog.FormatShortOrFull(serviceUuid)} (状态: {servicesResult.Error})，请先确认设备已开机且完成系统配对。");
            }

            _service = servicesResult.Services[0];
            ServiceName = _service.ServiceId.Uuid == BluetoothUuidCatalog.SerialPortProfileUuid
                ? "SPP (0x1101)"
                : BluetoothUuidCatalog.FormatShortOrFull(_service.ServiceId.Uuid);

            _socket = new StreamSocket();
            await _socket.ConnectAsync(
                _service.ConnectionHostName,
                _service.ConnectionServiceName,
                SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication).AsTask(cancellationToken).ConfigureAwait(false);

            _readTask = Task.Run(ReadLoopAsync, CancellationToken.None);
        }

        private async Task ReadLoopAsync()
        {
            var stream = _socket?.InputStream.AsStreamForRead();
            if (stream is null) return;
            var buffer = new byte[4096];
            string? reason = null;
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var read = await stream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        reason = "对端已关闭 RFCOMM 连接";
                        break;
                    }
                    DataReceived?.Invoke(this, buffer.AsMemory(0, read).ToArray());
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                reason = ex.Message;
            }
            Disconnected?.Invoke(this, reason);
        }

        public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            if (data.IsEmpty) return;
            ObjectDisposedException.ThrowIf(_disposed || _socket is null, this);
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var stream = _socket!.OutputStream.AsStreamForWrite();
                await stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            _cts.Cancel();
            try { _socket?.Dispose(); } catch (Exception) { }
            if (_readTask is not null)
            {
                try { await _readTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
                catch (Exception) { }
            }
            _service?.Dispose();
            _device?.Dispose();
            _writeGate.Dispose();
            _cts.Dispose();
        }
    }

    private sealed class WindowsRfcommServerSession(Guid serviceUuid, string serviceName) : IRfcommServerSession
    {
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly CancellationTokenSource _cts = new();
        private RfcommServiceProvider? _provider;
        private StreamSocketListener? _listener;
        private StreamSocket? _client;
        private Task? _readTask;
        private bool _disposed;

        public bool IsListening { get; private set; }
        public bool HasClient => _client is not null;
        public Guid ServiceUuid { get; } = serviceUuid;
        public string ServiceName { get; } = string.IsNullOrWhiteSpace(serviceName) ? "EmbedDesk SPP" : serviceName.Trim();
        public string ConnectedPeerLabel { get; private set; } = string.Empty;

        public event EventHandler<string>? ClientConnected;
        public event EventHandler<string?>? ClientDisconnected;
        public event EventHandler<ReadOnlyMemory<byte>>? DataReceived;
        public event EventHandler<string>? StatusMessage;

        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            _provider = await RfcommServiceProvider.CreateAsync(RfcommServiceId.FromUuid(ServiceUuid)).AsTask(cancellationToken).ConfigureAwait(false);
            _listener = new StreamSocketListener();
            _listener.ConnectionReceived += OnConnectionReceived;
            await _listener.BindServiceNameAsync(
                _provider.ServiceId.AsString(),
                SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication).AsTask(cancellationToken).ConfigureAwait(false);

            try
            {
                var writer = new DataWriter();
                writer.WriteByte(0x25); // SDP string type (4 << 3 | 5)
                writer.WriteByte((byte)Math.Min(120, System.Text.Encoding.UTF8.GetByteCount(ServiceName)));
                writer.WriteString(ServiceName);
                _provider.SdpRawAttributes[0x0100] = writer.DetachBuffer();
            }
            catch (Exception)
            {
            }

            _provider.StartAdvertising(_listener, true);
            IsListening = true;
            StatusMessage?.Invoke(this, $"RFCOMM 监听已启动 ({ServiceName})，等待蓝牙设备连接…");
        }

        private void OnConnectionReceived(StreamSocketListener sender, StreamSocketListenerConnectionReceivedEventArgs args)
        {
            _ = HandleClientAsync(args.Socket);
        }

        private async Task HandleClientAsync(StreamSocket socket)
        {
            if (_disposed) { socket.Dispose(); return; }

            var old = Interlocked.Exchange(ref _client, socket);
            try { old?.Dispose(); } catch (Exception) { }

            ConnectedPeerLabel = socket.Information.RemoteHostName?.DisplayName ?? "已连接蓝牙对端";
            ClientConnected?.Invoke(this, ConnectedPeerLabel);

            _readTask = Task.Run(async () =>
            {
                string? reason = null;
                try
                {
                    var stream = socket.InputStream.AsStreamForRead();
                    var buffer = new byte[4096];
                    while (!_cts.IsCancellationRequested && ReferenceEquals(_client, socket))
                    {
                        var n = await stream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                        if (n <= 0) { reason = "蓝牙对端断开连接"; break; }
                        DataReceived?.Invoke(this, buffer.AsMemory(0, n).ToArray());
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { reason = ex.Message; }

                if (ReferenceEquals(Interlocked.CompareExchange(ref _client, null, socket), socket))
                {
                    ConnectedPeerLabel = string.Empty;
                    try { socket.Dispose(); } catch (Exception) { }
                    ClientDisconnected?.Invoke(this, reason);
                }
            });
            if (_readTask is not null) await Task.CompletedTask;
        }

        public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            if (data.IsEmpty) return;
            var client = _client ?? throw new InvalidOperationException("当前尚无已连接的蓝牙客户端。");
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var stream = client.OutputStream.AsStreamForWrite();
                await stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            IsListening = false;
            _cts.Cancel();
            try { _provider?.StopAdvertising(); } catch (Exception) { }
            if (_listener is { } listener)
            {
                listener.ConnectionReceived -= OnConnectionReceived;
                try { listener.Dispose(); } catch (Exception) { }
                _listener = null;
            }
            var client = Interlocked.Exchange(ref _client, null);
            try { client?.Dispose(); } catch (Exception) { }
            if (_readTask is not null)
            {
                try { await _readTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
                catch (Exception) { }
            }
            _writeGate.Dispose();
            _cts.Dispose();
        }
    }
}
