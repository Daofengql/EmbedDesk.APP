using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Diagnostics;
using EmbedDesk.Core.Models;

namespace EmbedDesk.App.Controls;

public partial class BleDebugView : UserControl, IAsyncDisposable
{
    private static readonly Brush AccentFg = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4CC9B0"));
    private static readonly Brush DangerFg = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E36D78"));
    private static readonly Brush MutedFg = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9AA5AF"));

    private readonly IBluetoothService _bluetooth;
    private readonly ObservableCollection<BleScanRow> _visibleDevices = [];
    private readonly Dictionary<ulong, BleScanRow> _allDevices = [];
    private readonly DispatcherTimer _scanFlushTimer;
    private readonly ObservableCollection<PeripheralCharRow> _peripheralChars = [];
    private readonly Dictionary<Guid, byte[]> _peripheralMem = [];

    private BluetoothSessionConfig _config;
    private IBleAdvertisementScanner? _scanner;
    private IBleClientSession? _client;
    private IBlePeripheralServer? _peripheral;
    private BluetoothAdapterCapabilities _caps = new();
    private BleGattServiceInfo? _selectedService;
    private BleGattCharacteristicInfo? _selectedChar;
    private readonly HashSet<(Guid Svc, Guid Chr)> _subscribedChars = [];
    private Guid _uartSvcUuid;
    private Guid _uartTxUuid;
    private Guid _uartRxUuid;
    private bool _uartBound;
    private bool _dirtyScanGrid;
    private bool _loading = true;
    private bool _disposed;
    private Task? _shutdown;

    public BleDebugView(IBluetoothService bluetooth, BluetoothSessionConfig? config = null)
    {
        _bluetooth = bluetooth;
        _config = config ?? new BluetoothSessionConfig { Role = BluetoothTransportRole.BleCentral };

        InitializeComponent();

        _loading = true;
        ScannedDevicesGrid.ItemsSource = _visibleDevices;
        UartPresetBox.ItemsSource = BleUartPresetCatalog.All;
        UartPresetBox.SelectedItem = BleUartPresetCatalog.FindById(_config.BleUartPresetId) ?? BleUartPresetCatalog.All[0];
        if (!string.IsNullOrWhiteSpace(_config.DeviceAddress))
            ManualMacBox.Text = _config.DeviceAddress;
        if (!string.IsNullOrWhiteSpace(_config.BleServiceUuid))
            UartServiceUuidBox.Text = _config.BleServiceUuid;
        if (!string.IsNullOrWhiteSpace(_config.BleTxUuid))
            UartTxUuidBox.Text = _config.BleTxUuid;
        if (!string.IsNullOrWhiteSpace(_config.BleRxUuid))
            UartRxUuidBox.Text = _config.BleRxUuid;

        SeedDefaultPeripheralChars();
        PeripheralCharsGrid.ItemsSource = _peripheralChars;
        if (_peripheralChars.Count > 0) PeripheralCharsGrid.SelectedIndex = 0;

        if (_config.Role == BluetoothTransportRole.BlePeripheral)
            PeripheralModeRadio.IsChecked = true;
        else if (string.Equals(_config.PreferredViewMode, "Uart", StringComparison.OrdinalIgnoreCase))
            UartStreamModeRadio.IsChecked = true;
        else
            ScanGattModeRadio.IsChecked = true;

        _loading = false;

        UartConsole.IsConnectedPredicate = () => _client?.IsConnected == true && _uartBound;
        UartConsole.SendRawDelegate = SendBleUartAsync;
        UartConsole.StatusReporter = msg =>
        {
            if (Dispatcher.CheckAccess()) DeviceBadgeText.ToolTip = msg;
            else Dispatcher.BeginInvoke(() => DeviceBadgeText.ToolTip = msg);
        };

        _scanFlushTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        _scanFlushTimer.Tick += (_, _) =>
        {
            if (!_dirtyScanGrid) return;
            _dirtyScanGrid = false;
            ApplyScanFilter();
        };
        _scanFlushTimer.Start();

        UpdatePeripheralAdPreview();
        ApplyViewModeVisibility();
        Loaded += async (_, _) => await RefreshCapabilitiesAsync();
    }

    public bool HasActiveWork =>
        _scanner?.IsScanning == true
        || _client?.IsConnected == true
        || _peripheral?.IsRunning == true
        || UartConsole.HasActiveTasks;

    public string ConnectionStatus =>
        _peripheral?.IsRunning == true ? "BLE 广播中"
        : _client?.IsConnected == true ? "已连接"
        : _scanner?.IsScanning == true ? "扫描中"
        : "未连接";

    public string EndpointSummary =>
        !string.IsNullOrWhiteSpace(_config.DeviceName) ? _config.DeviceName
        : !string.IsNullOrWhiteSpace(_config.DeviceAddress) ? _config.DeviceAddress
        : _config.Role == BluetoothTransportRole.BlePeripheral ? "BLE 从机" : "BLE 扫描";

    public StreamSessionConsole UartStreamConsole => UartConsole;
    public event EventHandler? ActivityChanged;
    public event EventHandler? ConfigurationChanged;

    public BluetoothSessionConfig ExportConfig() => _config with
    {
        Role = PeripheralModeRadio.IsChecked == true ? BluetoothTransportRole.BlePeripheral : BluetoothTransportRole.BleCentral,
        DeviceAddress = ManualMacBox.Text.Trim(),
        DeviceName = _client?.DeviceName ?? _config.DeviceName,
        BleUartPresetId = (UartPresetBox.SelectedItem as BleUartPreset)?.Id ?? _config.BleUartPresetId,
        BleServiceUuid = UartServiceUuidBox.Text.Trim(),
        BleTxUuid = UartTxUuidBox.Text.Trim(),
        BleRxUuid = UartRxUuidBox.Text.Trim(),
        PreferredViewMode = UartStreamModeRadio.IsChecked == true ? "Uart" : "Gatt"
    };

    public void ApplyConfig(BluetoothSessionConfig config)
    {
        _config = config;
        if (!string.IsNullOrWhiteSpace(config.DeviceAddress))
            ManualMacBox.Text = config.DeviceAddress;
        if (!string.IsNullOrWhiteSpace(config.BleServiceUuid))
            UartServiceUuidBox.Text = config.BleServiceUuid;
        if (!string.IsNullOrWhiteSpace(config.BleTxUuid))
            UartTxUuidBox.Text = config.BleTxUuid;
        if (!string.IsNullOrWhiteSpace(config.BleRxUuid))
            UartRxUuidBox.Text = config.BleRxUuid;
        if (config.Role == BluetoothTransportRole.BlePeripheral)
            PeripheralModeRadio.IsChecked = true;
        else if (string.Equals(config.PreferredViewMode, "Uart", StringComparison.OrdinalIgnoreCase))
            UartStreamModeRadio.IsChecked = true;
        else
            ScanGattModeRadio.IsChecked = true;

        ApplyViewModeVisibility();
        ActivityChanged?.Invoke(this, EventArgs.Empty);
    }

    private void NotifyActivity()
    {
        ActivityChanged?.Invoke(this, EventArgs.Empty);
        UartConsole.NotifyConnectionStateChanged();
    }

    private async Task RefreshCapabilitiesAsync()
    {
        if (_disposed) return;
        try
        {
            _caps = await _bluetooth.GetCapabilitiesAsync();
            AdapterStatusText.Text = _caps.StatusMessage;
            AdapterStatusDot.Fill = _caps.HasAdapter && _caps.IsRadioOn ? AccentFg : _caps.HasAdapter ? DangerFg : MutedFg;
            EnableRadioButton.Visibility = _caps.HasAdapter && !_caps.IsRadioOn ? Visibility.Visible : Visibility.Collapsed;

            if (!_caps.HasAdapter)
            {
                PeripheralSupportText.Text = "未检测到蓝牙硬件：BLE 从机模式不可用。";
                PeripheralSupportText.Foreground = DangerFg;
                StartPeripheralButton.IsEnabled = false;
            }
            else if (!_caps.IsPeripheralRoleSupported)
            {
                PeripheralSupportText.Text = $"当前适配器 ({_caps.AdapterName}) 不支持硬件 BLE Peripheral (从机广播/GATT Server) 角色。";
                PeripheralSupportText.Foreground = DangerFg;
                StartPeripheralButton.IsEnabled = false;
            }
            else
            {
                PeripheralSupportText.Text = $"适配器 {_caps.AdapterName} 支持 BLE Peripheral 角色，可模拟自定义广播与 GATT 服务。";
                PeripheralSupportText.Foreground = AccentFg;
                StartPeripheralButton.IsEnabled = _caps.IsRadioOn;
            }
        }
        catch (Exception ex)
        {
            AdapterStatusText.Text = "蓝牙适配器状态读取失败：" + ex.Message;
            AdapterStatusDot.Fill = DangerFg;
        }
    }

    private async void RefreshAdapter_Click(object sender, RoutedEventArgs e) => await RefreshCapabilitiesAsync();

    private async void EnableRadio_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            EnableRadioButton.IsEnabled = false;
            var ok = await _bluetooth.SetRadioPowerAsync(true);
            await RefreshCapabilitiesAsync();
            if (!ok) AppendGattLog("未能自动开启系统蓝牙，请在 Windows 设置中手动打开蓝牙。");
        }
        finally
        {
            EnableRadioButton.IsEnabled = true;
        }
    }

    private void ViewMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsInitialized) return;
        ApplyViewModeVisibility();
        ConfigurationChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ApplyViewModeVisibility()
    {
        if (!IsInitialized) return;
        ScanGattPanel.Visibility = ScanGattModeRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        UartStreamPanel.Visibility = UartStreamModeRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PeripheralPanel.Visibility = PeripheralModeRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    // ==================== 1. BLE SCANNER ====================

    private async void ScanToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_scanner?.IsScanning == true)
        {
            await StopScanningAsync();
            return;
        }

        await RefreshCapabilitiesAsync();
        if (!_caps.HasAdapter || !_caps.IsRadioOn)
        {
            AppendGattLog("扫描未启动：蓝牙适配器不可用或开关处于关闭状态。");
            return;
        }

        try
        {
            _scanner ??= CreateAttachedScanner();
            await _scanner.StartAsync();
            ScanToggleButton.Content = "停止扫描";
            NotifyActivity();
        }
        catch (Exception ex)
        {
            AppendGattLog("启动 BLE 扫描失败：" + ex.Message);
        }
    }

    private IBleAdvertisementScanner CreateAttachedScanner()
    {
        var scanner = _bluetooth.CreateBleScanner();
        scanner.AdvertisementReceived += OnScannerAdvertisementReceived;
        scanner.Stopped += OnScannerStopped;
        return scanner;
    }

    private void OnScannerAdvertisementReceived(object? sender, BleAdvertisementFrame frame)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            if (_allDevices.TryGetValue(frame.BluetoothAddress, out var row))
                row.Update(frame);
            else
                _allDevices[frame.BluetoothAddress] = new BleScanRow(frame);

            _dirtyScanGrid = true;
            if (ScannedDevicesGrid.SelectedItem is BleScanRow selected && selected.Address == frame.BluetoothAddress)
                ShowAdDetails(selected.LatestFrame);
        });
    }

    private void OnScannerStopped(object? sender, string? reason)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ScanToggleButton.Content = "开始扫描广播";
            if (!string.IsNullOrWhiteSpace(reason)) AppendGattLog(reason);
            NotifyActivity();
        });
    }

    private async Task StopScanningAsync()
    {
        if (_scanner is { } scanner)
        {
            await scanner.StopAsync();
            ScanToggleButton.Content = "开始扫描广播";
            NotifyActivity();
        }
    }

    private void ClearScan_Click(object sender, RoutedEventArgs e)
    {
        _allDevices.Clear();
        _visibleDevices.Clear();
        ScanCountText.Text = "附近 BLE 设备 (0)";
        AdDetailBox.Text = "列表已清空。";
        ConnectSelectedButton.IsEnabled = false;
    }

    private void ScanFilter_Changed(object sender, EventArgs e)
    {
        if (IsInitialized) ApplyScanFilter();
    }

    private void ApplyScanFilter()
    {
        var query = ScanFilterBox.Text.Trim();
        var minRssi = -999;
        if (RssiFilterBox.SelectedItem is ComboBoxItem { Tag: string rssiTag }
            && int.TryParse(rssiTag, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRssi))
        {
            minRssi = parsedRssi;
        }

        var selectedMac = (ScannedDevicesGrid.SelectedItem as BleScanRow)?.Address;
        var filtered = _allDevices.Values
            .Where(r => r.Rssi >= minRssi && r.Matches(query))
            .OrderByDescending(r => r.HasName)
            .ThenByDescending(r => r.Rssi)
            .ToArray();

        _visibleDevices.Clear();
        foreach (var row in filtered) _visibleDevices.Add(row);

        ScanCountText.Text = $"附近 BLE 设备 ({_visibleDevices.Count}/{_allDevices.Count})";
        if (selectedMac is { } mac)
        {
            var restore = _visibleDevices.FirstOrDefault(r => r.Address == mac);
            if (restore is not null) ScannedDevicesGrid.SelectedItem = restore;
        }
        ConnectSelectedButton.IsEnabled = ScannedDevicesGrid.SelectedItem is BleScanRow;
    }

    private void ScannedDevicesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ScannedDevicesGrid.SelectedItem is BleScanRow row)
        {
            ConnectSelectedButton.IsEnabled = true;
            ManualMacBox.Text = row.AddressFormatted;
            ShowAdDetails(row.LatestFrame);
        }
        else
        {
            ConnectSelectedButton.IsEnabled = false;
        }
    }

    private async void ScannedDevicesGrid_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ScannedDevicesGrid.SelectedItem is BleScanRow row)
            await ConnectTargetBleAsync(row.Address, row.DisplayName);
    }

    private async void ConnectSelected_Click(object sender, RoutedEventArgs e)
    {
        if (ScannedDevicesGrid.SelectedItem is BleScanRow row)
            await ConnectTargetBleAsync(row.Address, row.DisplayName);
    }

    private async void ManualConnect_Click(object sender, RoutedEventArgs e)
    {
        if (!BluetoothAddressFormatter.TryParse(ManualMacBox.Text, out var mac))
        {
            AppendGattLog("MAC 地址格式无效，请输入 12 位十六进制 MAC（例如 D8:85:AC:DE:9F:80）。");
            return;
        }
        await ConnectTargetBleAsync(mac, BluetoothAddressFormatter.Format(mac));
    }

    private async void PairSelected_Click(object sender, RoutedEventArgs e)
    {
        if (!BluetoothAddressFormatter.TryParse(ManualMacBox.Text, out var mac))
        {
            AppendGattLog("请先选择扫描设备或填写有效 MAC 地址再发起配对。");
            return;
        }
        try
        {
            PairSelectedButton.IsEnabled = false;
            var ok = await _bluetooth.TryPairDeviceAsync(string.Empty, mac);
            AppendGattLog(ok ? $"设备 {BluetoothAddressFormatter.Format(mac)} 配对成功或已处于配对状态。" : $"配对未完成或被取消 ({BluetoothAddressFormatter.Format(mac)})。");
        }
        catch (Exception ex)
        {
            AppendGattLog("配对失败：" + ex.Message);
        }
        finally
        {
            PairSelectedButton.IsEnabled = true;
        }
    }

    private void ShowAdDetails(BleAdvertisementFrame frame)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"设备: {(string.IsNullOrWhiteSpace(frame.DeviceName) ? "(未广播名称)" : frame.DeviceName)} | MAC: {frame.AddressFormatted} ({frame.AddressType}) | RSSI: {frame.Rssi} dBm");
        sb.AppendLine(CultureInfo.InvariantCulture, $"类型: {(frame.IsScanResponse ? "Scan Response" : "Advertisement")} | {(frame.IsConnectable ? "可连接" : "不可连接")} | TxPower: {(frame.TxPowerLevelDbm.HasValue ? frame.TxPowerLevelDbm + " dBm" : "-")}");
        if (frame.ManufacturerCompanyId is { } cid)
            sb.AppendLine(CultureInfo.InvariantCulture, $"厂商: {frame.ManufacturerCompanyName} | Payload: {FormatHex(frame.ManufacturerPayload)}");
        foreach (var sec in frame.Structures)
            sb.AppendLine(CultureInfo.InvariantCulture, $"  • [0x{sec.Type:X2} {sec.TypeName}] {sec.Summary}");
        if (frame.RawPayload.Length > 0)
            sb.Append(CultureInfo.InvariantCulture, $"RAW ({frame.RawPayload.Length} B): {FormatHex(frame.RawPayload)}");
        AdDetailBox.Text = sb.ToString();
    }

    // ==================== 2. BLE GATT CLIENT ====================

    internal async Task ConnectTargetBleAsync(ulong bluetoothAddress, string label)
    {
        await DisconnectClientAsync();
        DeviceBadgeText.Text = $"正在连接 {label}…";
        _uartBound = false;
        UartConsole.NotifyConnectionStateChanged();
        try
        {
            var client = await _bluetooth.ConnectBleAsync(bluetoothAddress);
            client.MtuChanged += OnClientMtuChanged;
            client.ConnectionChanged += OnClientConnectionChanged;
            client.CharacteristicValueChanged += OnClientCharacteristicValueChanged;
            _client = client;

            _config = _config with
            {
                DeviceAddress = BluetoothAddressFormatter.Format(bluetoothAddress),
                DeviceName = string.IsNullOrWhiteSpace(client.DeviceName) ? label : client.DeviceName
            };

            DeviceBadgeText.Text = $"{_config.DeviceName} ({_config.DeviceAddress})";
            UpdateMtuDisplay(client.Mtu);
            DisconnectButton.IsEnabled = true;
            RefreshServicesButton.IsEnabled = true;

            await LoadGattServicesAsync(uncached: true);
            TryAutoBindUartFromDiscoveredServices();

            AppendGattLog($"已连接 BLE 设备 {_config.DeviceName} ({_config.DeviceAddress})，ATT MTU = {client.Mtu}。");
            NotifyActivity();
            ConfigurationChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            await DisconnectClientAsync();
            DeviceBadgeText.Text = "连接失败";
            AppendGattLog("BLE 连接失败：" + ex.Message);
            NotifyActivity();
        }
    }

    private void UpdateMtuDisplay(int mtu)
    {
        MtuText.Text = $"MTU {mtu}";
        UartChunkText.Text = $"MTU分片: {BleMtuStreamFramer.ComputeMaxWritePayload(mtu)} B";
    }

    private void OnClientMtuChanged(object? sender, int newMtu)
        => Dispatcher.BeginInvoke(() => UpdateMtuDisplay(newMtu));

    private void OnClientConnectionChanged(object? sender, bool connected)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!connected && ReferenceEquals(_client, sender))
            {
                DeviceBadgeText.Text = $"{_config.DeviceName}（已断开）";
                DisconnectButton.IsEnabled = false;
                RefreshServicesButton.IsEnabled = false;
                _uartBound = false;
                AppendGattLog("BLE 设备链路已断开。");
            }
            NotifyActivity();
        });
    }

    private void OnClientCharacteristicValueChanged(object? sender, BleCharacteristicNotification e)
    {
        if (_uartBound && e.CharacteristicUuid == _uartRxUuid && (_uartSvcUuid == Guid.Empty || e.ServiceUuid == _uartSvcUuid || e.ServiceUuid == Guid.Empty))
        {
            UartConsole.AppendRxBytes(e.Value);
        }
        Dispatcher.BeginInvoke(() =>
        {
            AppendGattLog($"[Notify] {BluetoothUuidCatalog.FormatShortOrFull(e.CharacteristicUuid)} ({e.Value.Length} B): {FormatHex(e.Value)} | \"{SafeAscii(e.Value)}\"");
        });
    }

    private async Task LoadGattServicesAsync(bool uncached)
    {
        if (_client is null) return;
        GattServicesTree.Items.Clear();
        _selectedService = null;
        _selectedChar = null;
        UpdateCharacteristicButtons();

        var services = await _client.DiscoverServicesAsync(uncached);
        foreach (var svc in services)
        {
            var svcNode = new TreeViewItem
            {
                Header = $"{svc.Name}  [{BluetoothUuidCatalog.FormatShortOrFull(svc.Uuid)}]",
                Tag = svc,
                FontWeight = FontWeights.SemiBold,
                IsExpanded = true
            };
            foreach (var ch in svc.Characteristics)
            {
                svcNode.Items.Add(new TreeViewItem
                {
                    Header = $"{ch.Name}  [{BluetoothUuidCatalog.FormatShortOrFull(ch.Uuid)}]  ({BluetoothUuidCatalog.FormatProperties(ch.Properties)})",
                    Tag = new GattCharSelection(svc, ch),
                    FontWeight = FontWeights.Normal
                });
            }
            GattServicesTree.Items.Add(svcNode);
        }
        AppendGattLog($"共发现 {services.Count} 个 GATT 服务。");
    }

    private async void RefreshServices_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await LoadGattServicesAsync(uncached: true);
        }
        catch (Exception ex)
        {
            AppendGattLog("刷新服务失败：" + ex.Message);
        }
    }

    private void GattTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (GattServicesTree.SelectedItem is TreeViewItem { Tag: GattCharSelection sel })
        {
            _selectedService = sel.Service;
            _selectedChar = sel.Characteristic;
            SelectedCharTitleText.Text = $"{sel.Characteristic.Name} ({BluetoothUuidCatalog.FormatShortOrFull(sel.Characteristic.Uuid)})";
        }
        else
        {
            _selectedService = null;
            _selectedChar = null;
            SelectedCharTitleText.Text = "未选中 GATT 特征值";
        }
        UpdateCharacteristicButtons();
    }

    private void UpdateCharacteristicButtons()
    {
        var ch = _selectedChar;
        var connected = _client?.IsConnected == true;
        ReadCharButton.IsEnabled = connected && ch is not null && ch.Properties.HasFlag(BleGattProperties.Read);
        WriteReqCharButton.IsEnabled = connected && ch is not null && ch.Properties.HasFlag(BleGattProperties.Write);
        WriteNoRspCharButton.IsEnabled = connected && ch is not null && ch.Properties.HasFlag(BleGattProperties.WriteWithoutResponse);
        var canNotify = ch is not null && (ch.Properties.HasFlag(BleGattProperties.Notify) || ch.Properties.HasFlag(BleGattProperties.Indicate));
        NotifyCharButton.IsEnabled = connected && canNotify;
        UseAsUartButton.IsEnabled = _selectedService is not null && ch is not null;

        if (_selectedService is not null && ch is not null && _subscribedChars.Contains((_selectedService.Uuid, ch.Uuid)))
            NotifyCharButton.Content = "取消订阅";
        else
            NotifyCharButton.Content = "订阅 Notify";
    }

    private async void ReadChar_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || _selectedService is null || _selectedChar is null) return;
        try
        {
            var data = await _client.ReadCharacteristicAsync(_selectedService.Uuid, _selectedChar.Uuid, uncached: true);
            CharValueBox.Text = CharAsciiCheckBox.IsChecked == true ? SafeAscii(data) : FormatHex(data);
            AppendGattLog($"[Read] {BluetoothUuidCatalog.FormatShortOrFull(_selectedChar.Uuid)} ({data.Length} B): {FormatHex(data)} | \"{SafeAscii(data)}\"");
        }
        catch (Exception ex)
        {
            AppendGattLog("读取失败：" + ex.Message);
        }
    }

    private async void WriteReqChar_Click(object sender, RoutedEventArgs e)
        => await WriteSelectedCharAsync(withoutResponse: false);

    private async void WriteNoRspChar_Click(object sender, RoutedEventArgs e)
        => await WriteSelectedCharAsync(withoutResponse: true);

    private async Task WriteSelectedCharAsync(bool withoutResponse)
    {
        if (_client is null || _selectedService is null || _selectedChar is null) return;
        try
        {
            var bytes = CharAsciiCheckBox.IsChecked == true
                ? Encoding.UTF8.GetBytes(CharValueBox.Text)
                : BleAdStructureParser.ParseOptionalHex(CharValueBox.Text);
            await _client.WriteCharacteristicAsync(_selectedService.Uuid, _selectedChar.Uuid, bytes, withoutResponse);
            AppendGattLog($"[{(withoutResponse ? "WriteNoRsp" : "WriteReq")}] {BluetoothUuidCatalog.FormatShortOrFull(_selectedChar.Uuid)} ({bytes.Length} B): {FormatHex(bytes)}");
        }
        catch (Exception ex)
        {
            AppendGattLog("写入失败：" + ex.Message);
        }
    }

    private async void NotifyChar_Click(object sender, RoutedEventArgs e)
    {
        if (_client is null || _selectedService is null || _selectedChar is null) return;
        var key = (_selectedService.Uuid, _selectedChar.Uuid);
        var enable = !_subscribedChars.Contains(key);
        try
        {
            await _client.SetNotifyAsync(key.Item1, key.Item2, enable);
            if (enable) _subscribedChars.Add(key);
            else _subscribedChars.Remove(key);
            UpdateCharacteristicButtons();
            AppendGattLog($"{(enable ? "已订阅 Notify/Indicate" : "已取消订阅")}：{BluetoothUuidCatalog.FormatShortOrFull(key.Item2)}");
        }
        catch (Exception ex)
        {
            AppendGattLog("订阅切换失败：" + ex.Message);
        }
    }

    private async void UseAsUart_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedService is null || _selectedChar is null) return;
        UartServiceUuidBox.Text = _selectedService.Uuid.ToString().ToUpperInvariant();
        if (_selectedChar.Properties.HasFlag(BleGattProperties.Write) || _selectedChar.Properties.HasFlag(BleGattProperties.WriteWithoutResponse))
            UartTxUuidBox.Text = _selectedChar.Uuid.ToString().ToUpperInvariant();
        if (_selectedChar.Properties.HasFlag(BleGattProperties.Notify) || _selectedChar.Properties.HasFlag(BleGattProperties.Indicate))
            UartRxUuidBox.Text = _selectedChar.Uuid.ToString().ToUpperInvariant();
        UartStreamModeRadio.IsChecked = true;
        await BindUartChannelsAsync();
    }

    // ==================== 3. BLE UART STREAM ====================

    private void UartPreset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || !IsInitialized || UartPresetBox.SelectedItem is not BleUartPreset preset) return;
        UartServiceUuidBox.Text = preset.ServiceUuid.ToString().ToUpperInvariant();
        UartTxUuidBox.Text = preset.TxCharacteristicUuid.ToString().ToUpperInvariant();
        UartRxUuidBox.Text = preset.RxCharacteristicUuid.ToString().ToUpperInvariant();
        UartWriteNoRspCheck.IsChecked = preset.PreferWriteWithoutResponse;
    }

    private async void BindUart_Click(object sender, RoutedEventArgs e) => await BindUartChannelsAsync();

    private void TryAutoBindUartFromDiscoveredServices()
    {
        foreach (var preset in BleUartPresetCatalog.All)
        {
            foreach (TreeViewItem item in GattServicesTree.Items)
            {
                if (item.Tag is BleGattServiceInfo svc && svc.Uuid == preset.ServiceUuid)
                {
                    var hasTx = svc.Characteristics.Any(c => c.Uuid == preset.TxCharacteristicUuid);
                    var hasRx = svc.Characteristics.Any(c => c.Uuid == preset.RxCharacteristicUuid);
                    if (hasTx && hasRx)
                    {
                        UartPresetBox.SelectedItem = preset;
                        UartServiceUuidBox.Text = preset.ServiceUuid.ToString().ToUpperInvariant();
                        UartTxUuidBox.Text = preset.TxCharacteristicUuid.ToString().ToUpperInvariant();
                        UartRxUuidBox.Text = preset.RxCharacteristicUuid.ToString().ToUpperInvariant();
                        _ = BindUartChannelsAsync();
                        return;
                    }
                }
            }
        }
    }

    private async Task BindUartChannelsAsync()
    {
        if (_client is null || !_client.IsConnected)
        {
            UartConsole.AppendSystemNote("请先在「广播扫描 & GATT」连接 BLE 设备，再开启 RX 订阅。");
            return;
        }
        if (!BluetoothUuidCatalog.TryParseUuid(UartServiceUuidBox.Text, out var svcUuid)
            || !BluetoothUuidCatalog.TryParseUuid(UartTxUuidBox.Text, out var txUuid)
            || !BluetoothUuidCatalog.TryParseUuid(UartRxUuidBox.Text, out var rxUuid))
        {
            UartConsole.AppendSystemNote("透传 Service / TX / RX UUID 格式无效（支持 4 位短 UUID 如 FFE1 或 128 位 GUID）。");
            return;
        }

        try
        {
            await _client.SetNotifyAsync(svcUuid, rxUuid, enable: true);
            _uartSvcUuid = svcUuid;
            _uartTxUuid = txUuid;
            _uartRxUuid = rxUuid;
            _uartBound = true;
            _subscribedChars.Add((svcUuid, rxUuid));
            UpdateMtuDisplay(_client.Mtu);
            UartConsole.NotifyConnectionStateChanged();
            UartConsole.AppendSystemNote($"已绑定 BLE 透传并开启 RX ({BluetoothUuidCatalog.FormatShortOrFull(rxUuid)}) Notify。");
        }
        catch (Exception ex)
        {
            _uartBound = false;
            UartConsole.NotifyConnectionStateChanged();
            UartConsole.AppendSystemNote("开启 BLE 透传订阅失败：" + ex.Message);
        }
    }

    private async Task SendBleUartAsync(ReadOnlyMemory<byte> data)
    {
        if (_client is null || !_client.IsConnected || !_uartBound)
            throw new InvalidOperationException("BLE 透传通道未连接或未绑定 RX Notify。");

        var maxChunk = BleMtuStreamFramer.ComputeMaxWritePayload(_client.Mtu);
        var withoutResponse = UartWriteNoRspCheck.IsChecked == true;
        foreach (var chunk in BleMtuStreamFramer.ChunkForMtu(data, maxChunk))
        {
            await _client.WriteCharacteristicAsync(_uartSvcUuid, _uartTxUuid, chunk, withoutResponse);
        }
    }

    private async void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        await DisconnectClientAsync();
        DeviceBadgeText.Text = "未连接 BLE 设备";
        NotifyActivity();
    }

    private async Task DisconnectClientAsync()
    {
        await UartConsole.StopSendingTasksAsync();
        _uartBound = false;
        _subscribedChars.Clear();
        DisconnectButton.IsEnabled = false;
        RefreshServicesButton.IsEnabled = false;
        if (_client is { } client)
        {
            _client = null;
            client.MtuChanged -= OnClientMtuChanged;
            client.ConnectionChanged -= OnClientConnectionChanged;
            client.CharacteristicValueChanged -= OnClientCharacteristicValueChanged;
            await client.DisposeAsync();
        }
        GattServicesTree.Items.Clear();
        _selectedService = null;
        _selectedChar = null;
        UpdateCharacteristicButtons();
        UpdateMtuDisplay(BleMtuStreamFramer.DefaultAttMtu);
    }

    // ==================== 4. BLE PERIPHERAL SIMULATOR ====================

    private void SeedDefaultPeripheralChars()
    {
        _peripheralChars.Clear();
        _peripheralMem.Clear();
        AddPeripheralChar("NUS RX (主机写)", BluetoothUuidCatalog.NordicUartRxCharUuid,
            BleGattProperties.Write | BleGattProperties.WriteWithoutResponse, []);
        AddPeripheralChar("NUS TX (通知/读)", BluetoothUuidCatalog.NordicUartTxCharUuid,
            BleGattProperties.Read | BleGattProperties.Notify, "EmbedDesk BLE"u8.ToArray());
        AddPeripheralChar("固件版本 (2A26)", BluetoothUuidCatalog.FromShortUuid(0x2A26),
            BleGattProperties.Read, "EmbedDesk-v0.0.2"u8.ToArray());
    }

    private void AddPeripheralChar(string name, Guid uuid, BleGattProperties props, byte[] initial)
    {
        _peripheralMem[uuid] = initial;
        _peripheralChars.Add(new PeripheralCharRow(name, uuid, props, FormatHex(initial)));
    }

    private void PeripheralConfig_Changed(object sender, TextChangedEventArgs e)
    {
        if (IsInitialized) UpdatePeripheralAdPreview();
    }

    private BlePeripheralConfig BuildPeripheralConfig()
    {
        if (!BluetoothUuidCatalog.TryParseUuid(PeripheralServiceUuidBox.Text, out var svcUuid) || svcUuid == Guid.Empty)
            svcUuid = BluetoothUuidCatalog.NordicUartServiceUuid;

        ushort? cid = null;
        var cidText = PeripheralCompanyIdBox.Text.Trim();
        if (cidText.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) cidText = cidText[2..];
        if (!string.IsNullOrEmpty(cidText) && ushort.TryParse(cidText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsedCid))
            cid = parsedCid;

        var specs = _peripheralChars.Select(r => new BlePeripheralCharacteristicSpec
        {
            Uuid = r.Uuid,
            Name = r.Name,
            Properties = r.Properties,
            InitialValue = _peripheralMem.TryGetValue(r.Uuid, out var val) ? val : []
        }).ToArray();

        return new BlePeripheralConfig
        {
            LocalName = PeripheralNameBox.Text.Trim(),
            ServiceUuid = svcUuid,
            ManufacturerCompanyId = cid,
            ManufacturerHex = PeripheralMfgHexBox.Text.Trim(),
            IsConnectable = true,
            IsDiscoverable = true,
            Characteristics = specs
        };
    }

    private void UpdatePeripheralAdPreview()
    {
        try
        {
            var cfg = BuildPeripheralConfig();
            var bytes = BleAdStructureParser.BuildAdvertisementPreviewBytes(cfg);
            PeripheralAdPreviewText.Text = $"{bytes.Length}/31 B · {FormatHex(bytes)}";
        }
        catch (Exception ex)
        {
            PeripheralAdPreviewText.Text = "广播配置提示：" + ex.Message;
        }
    }

    private async void PeripheralToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_peripheral?.IsRunning == true)
        {
            await StopPeripheralAsync();
            NotifyActivity();
            return;
        }

        try
        {
            var cfg = BuildPeripheralConfig();
            var server = await _bluetooth.CreateBlePeripheralAsync(cfg);
            server.WriteReceived += OnPeripheralWriteReceived;
            server.SubscriptionChanged += OnPeripheralSubscriptionChanged;
            server.LogMessage += OnPeripheralLogMessage;
            _peripheral = server;
            await server.StartAsync();

            StartPeripheralButton.Content = "停止从机广播";
            NotifyActivity();
        }
        catch (Exception ex)
        {
            await StopPeripheralAsync();
            AppendPeripheralLog("启动 BLE 从机失败：" + ex.Message);
            NotifyActivity();
        }
    }

    private void OnPeripheralWriteReceived(object? sender, BlePeripheralWriteRequest req)
    {
        Dispatcher.BeginInvoke(async () =>
        {
            _peripheralMem[req.CharacteristicUuid] = req.Value;
            RefreshPeripheralCharGridRow(req.CharacteristicUuid, req.Value);
            AppendPeripheralLog($"[主机写入] {BluetoothUuidCatalog.FormatShortOrFull(req.CharacteristicUuid)} ({req.Value.Length} B): {FormatHex(req.Value)} | \"{SafeAscii(req.Value)}\"");

            if (PeripheralEchoBox.IsChecked == true && _peripheral is { IsRunning: true } server)
            {
                var notifyTarget = _peripheralChars.FirstOrDefault(r => r.Properties.HasFlag(BleGattProperties.Notify))?.Uuid
                    ?? BluetoothUuidCatalog.NordicUartTxCharUuid;
                _peripheralMem[notifyTarget] = req.Value;
                RefreshPeripheralCharGridRow(notifyTarget, req.Value);
                try { await server.UpdateCharacteristicValueAsync(notifyTarget, req.Value, notifyClients: true); }
                catch (Exception) { }
            }
        });
    }

    private void OnPeripheralSubscriptionChanged(object? sender, BlePeripheralSubscription sub)
    {
        Dispatcher.BeginInvoke(() =>
        {
            SubscribedClientsText.Text = $"已订阅客户端: {_peripheral?.SubscribedClientCount ?? sub.SubscribedClientCount}";
        });
    }

    private void OnPeripheralLogMessage(object? sender, string message)
        => Dispatcher.BeginInvoke(() => AppendPeripheralLog(message));

    private void RefreshPeripheralCharGridRow(Guid uuid, byte[] val)
    {
        var row = _peripheralChars.FirstOrDefault(r => r.Uuid == uuid);
        if (row is null) return;
        var idx = _peripheralChars.IndexOf(row);
        _peripheralChars[idx] = row with { ValueHex = FormatHex(val) };
    }

    private void PeripheralCharsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PeripheralCharsGrid.SelectedItem is PeripheralCharRow row && _peripheralMem.TryGetValue(row.Uuid, out var val))
        {
            PeripheralPushBox.Text = PeripheralPushAsciiBox.IsChecked == true ? SafeAscii(val) : FormatHex(val);
        }
    }

    private async void PeripheralPush_Click(object sender, RoutedEventArgs e)
    {
        var target = (PeripheralCharsGrid.SelectedItem as PeripheralCharRow)
            ?? _peripheralChars.FirstOrDefault(r => r.Properties.HasFlag(BleGattProperties.Notify))
            ?? _peripheralChars.FirstOrDefault();
        if (target is null) return;

        try
        {
            var bytes = PeripheralPushAsciiBox.IsChecked == true
                ? Encoding.UTF8.GetBytes(PeripheralPushBox.Text)
                : BleAdStructureParser.ParseOptionalHex(PeripheralPushBox.Text);
            _peripheralMem[target.Uuid] = bytes;
            RefreshPeripheralCharGridRow(target.Uuid, bytes);

            if (_peripheral is { IsRunning: true } server)
            {
                await server.UpdateCharacteristicValueAsync(target.Uuid, bytes, notifyClients: target.Properties.HasFlag(BleGattProperties.Notify));
                AppendPeripheralLog($"[更新/推送] {BluetoothUuidCatalog.FormatShortOrFull(target.Uuid)} ({bytes.Length} B): {FormatHex(bytes)}");
            }
            else
            {
                AppendPeripheralLog($"[离线更新初始值] {BluetoothUuidCatalog.FormatShortOrFull(target.Uuid)}: {FormatHex(bytes)}");
            }
        }
        catch (Exception ex)
        {
            AppendPeripheralLog("更新或推送失败：" + ex.Message);
        }
    }

    private async Task StopPeripheralAsync()
    {
        if (_peripheral is { } server)
        {
            _peripheral = null;
            server.WriteReceived -= OnPeripheralWriteReceived;
            server.SubscriptionChanged -= OnPeripheralSubscriptionChanged;
            server.LogMessage -= OnPeripheralLogMessage;
            await server.DisposeAsync();
        }
        StartPeripheralButton.Content = "启动 BLE 从机广播";
        SubscribedClientsText.Text = "已订阅客户端: 0";
    }

    private void ClearGattLog_Click(object sender, RoutedEventArgs e) => GattEventLogBox.Clear();
    private void ClearPeripheralLog_Click(object sender, RoutedEventArgs e) => PeripheralLogBox.Clear();

    private void AppendGattLog(string line) => AppendBoundedLog(GattEventLogBox, line);
    private void AppendPeripheralLog(string line) => AppendBoundedLog(PeripheralLogBox, line);

    private static void AppendBoundedLog(TextBox box, string line)
    {
        var entry = $"[{DateTime.Now:HH:mm:ss.fff}] {line}";
        var combined = string.IsNullOrEmpty(box.Text) ? entry : box.Text + Environment.NewLine + entry;
        if (combined.Length > 32_768) combined = combined[^24_576..];
        box.Text = combined;
        box.ScrollToEnd();
    }

    private static string FormatHex(ReadOnlySpan<byte> bytes)
        => bytes.IsEmpty ? string.Empty : BitConverter.ToString(bytes.ToArray()).Replace('-', ' ');

    private static string SafeAscii(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return string.Empty;
        var sb = new StringBuilder(bytes.Length);
        foreach (var b in bytes)
            sb.Append(b is >= 32 and <= 126 ? (char)b : '.');
        return sb.ToString();
    }

    public Task ShutdownAsync() => _shutdown ??= ShutdownCoreAsync();

    private async Task ShutdownCoreAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _scanFlushTimer.Stop();
        if (_scanner is { } scanner)
        {
            _scanner = null;
            scanner.AdvertisementReceived -= OnScannerAdvertisementReceived;
            scanner.Stopped -= OnScannerStopped;
            await scanner.DisposeAsync();
        }
        await DisconnectClientAsync();
        await StopPeripheralAsync();
    }

    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return new(ShutdownAsync());
    }

    private sealed record GattCharSelection(BleGattServiceInfo Service, BleGattCharacteristicInfo Characteristic);

    public sealed class BleScanRow
    {
        public BleScanRow(BleAdvertisementFrame frame)
        {
            LatestFrame = frame;
            Address = frame.BluetoothAddress;
            AddressFormatted = frame.AddressFormatted;
            Update(frame);
        }

        public BleAdvertisementFrame LatestFrame { get; private set; }
        public ulong Address { get; }
        public string AddressFormatted { get; }
        public string DisplayName { get; private set; } = string.Empty;
        public bool HasName { get; private set; }
        public short Rssi { get; private set; }
        public string RssiText { get; private set; } = string.Empty;
        public string ConnectableText { get; private set; } = string.Empty;
        public string Summary { get; private set; } = string.Empty;
        private string _searchableUuids = string.Empty;

        public void Update(BleAdvertisementFrame frame)
        {
            // Keep existing advertised local name when subsequent scan frames omit local name
            var name = !string.IsNullOrWhiteSpace(frame.DeviceName)
                ? frame.DeviceName
                : (HasName ? DisplayName : "(未命名设备)");
            HasName = !string.IsNullOrWhiteSpace(frame.DeviceName) || HasName;
            DisplayName = name;
            Rssi = frame.Rssi;
            RssiText = $"{frame.Rssi} dBm";
            ConnectableText = frame.IsConnectable ? "是" : "否";

            var mergedUuids = frame.ServiceUuids.Count > 0 ? frame.ServiceUuids : LatestFrame.ServiceUuids;
            var mergedCompany = frame.ManufacturerCompanyName.Length > 0 ? frame.ManufacturerCompanyName : LatestFrame.ManufacturerCompanyName;
            _searchableUuids = string.Join(" ", mergedUuids.Select(u => u.ToString()));

            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(mergedCompany)) parts.Add(mergedCompany);
            if (mergedUuids.Count > 0) parts.Add(string.Join(", ", mergedUuids.Take(2).Select(BluetoothUuidCatalog.FormatShortOrFull)));
            Summary = parts.Count > 0 ? string.Join(" · ", parts) : $"{frame.RawPayload.Length} B AD";

            LatestFrame = frame with
            {
                DeviceName = HasName ? DisplayName : string.Empty,
                ServiceUuids = mergedUuids
            };
        }

        public bool Matches(string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return true;
            return DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || AddressFormatted.Contains(query, StringComparison.OrdinalIgnoreCase)
                || Summary.Contains(query, StringComparison.OrdinalIgnoreCase)
                || _searchableUuids.Contains(query, StringComparison.OrdinalIgnoreCase);
        }
    }

    public sealed record PeripheralCharRow(string Name, Guid Uuid, BleGattProperties Properties, string ValueHex)
    {
        public string ShortUuid => BluetoothUuidCatalog.FormatShortOrFull(Uuid);
        public string PropertiesText => BluetoothUuidCatalog.FormatProperties(Properties);
    }
}
