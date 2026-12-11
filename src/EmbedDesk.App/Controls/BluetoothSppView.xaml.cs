using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Diagnostics;
using EmbedDesk.Core.Models;

namespace EmbedDesk.App.Controls;

public partial class BluetoothSppView : UserControl, IAsyncDisposable
{
    private static readonly Brush AccentFg = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4CC9B0"));
    private static readonly Brush DangerFg = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E36D78"));
    private static readonly Brush MutedFg = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9AA5AF"));

    private readonly IBluetoothService _bluetooth;
    private readonly ObservableCollection<ClassicDeviceRow> _devices = [];
    private BluetoothSessionConfig _config;
    private BluetoothAdapterCapabilities _caps = new();
    private IRfcommStreamSession? _client;
    private IRfcommServerSession? _server;
    private bool _loading = true;
    private bool _disposed;
    private Task? _shutdown;

    public BluetoothSppView(IBluetoothService bluetooth, BluetoothSessionConfig? config = null)
    {
        _bluetooth = bluetooth;
        _config = config ?? new BluetoothSessionConfig { Role = BluetoothTransportRole.ClassicSppClient };

        InitializeComponent();

        _loading = true;
        ClassicDeviceBox.ItemsSource = _devices;
        if (!string.IsNullOrWhiteSpace(_config.DeviceAddress))
            ManualClassicMacBox.Text = _config.DeviceAddress;
        if (!string.IsNullOrWhiteSpace(_config.RfcommServiceUuid))
        {
            SppServiceUuidBox.Text = _config.RfcommServiceUuid;
            SppServerUuidBox.Text = _config.RfcommServiceUuid;
        }
        if (!string.IsNullOrWhiteSpace(_config.RfcommServiceName))
            SppServerNameBox.Text = _config.RfcommServiceName;

        if (_config.Role == BluetoothTransportRole.ClassicSppServer)
            SppServerRadio.IsChecked = true;
        else
            SppClientRadio.IsChecked = true;
        _loading = false;

        SppConsole.IsConnectedPredicate = () => _client?.IsConnected == true || _server?.HasClient == true;
        SppConsole.SendRawDelegate = SendRfcommAsync;
        SppConsole.StatusReporter = msg =>
        {
            if (Dispatcher.CheckAccess()) ServerPeerText.Text = msg;
            else Dispatcher.BeginInvoke(() => ServerPeerText.Text = msg);
        };

        ApplyRoleVisibility();
        Loaded += async (_, _) => await InitializeAsync();
    }

    public bool HasActiveWork => _client?.IsConnected == true || _server?.IsListening == true || SppConsole.HasActiveTasks;

    public string ConnectionStatus =>
        _client?.IsConnected == true ? "已连接"
        : _server?.HasClient == true ? "客户端已连"
        : _server?.IsListening == true ? "监听中"
        : "未连接";

    public string EndpointSummary =>
        SppServerRadio.IsChecked == true
            ? $"SPP 监听 · {SppServerNameBox.Text.Trim()}"
            : (!string.IsNullOrWhiteSpace(_config.DeviceName) ? _config.DeviceName
                : !string.IsNullOrWhiteSpace(_config.DeviceAddress) ? _config.DeviceAddress : "经典蓝牙 SPP");

    public StreamSessionConsole StreamConsole => SppConsole;
    public event EventHandler? ActivityChanged;
    public event EventHandler? ConfigurationChanged;

    public BluetoothSessionConfig ExportConfig() => _config with
    {
        Role = SppServerRadio.IsChecked == true ? BluetoothTransportRole.ClassicSppServer : BluetoothTransportRole.ClassicSppClient,
        DeviceAddress = ManualClassicMacBox.Text.Trim(),
        DeviceName = (ClassicDeviceBox.SelectedItem as ClassicDeviceRow)?.Device.Name ?? _config.DeviceName,
        RfcommServiceUuid = (SppServerRadio.IsChecked == true ? SppServerUuidBox.Text : SppServiceUuidBox.Text).Trim(),
        RfcommServiceName = SppServerNameBox.Text.Trim()
    };

    public void ApplyConfig(BluetoothSessionConfig config)
    {
        _config = config;
        if (!string.IsNullOrWhiteSpace(config.DeviceAddress))
            ManualClassicMacBox.Text = config.DeviceAddress;
        if (!string.IsNullOrWhiteSpace(config.RfcommServiceUuid))
        {
            SppServiceUuidBox.Text = config.RfcommServiceUuid;
            SppServerUuidBox.Text = config.RfcommServiceUuid;
        }
        if (!string.IsNullOrWhiteSpace(config.RfcommServiceName))
            SppServerNameBox.Text = config.RfcommServiceName;
        if (config.Role == BluetoothTransportRole.ClassicSppServer)
            SppServerRadio.IsChecked = true;
        else
            SppClientRadio.IsChecked = true;

        ApplyRoleVisibility();
        ActivityChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task InitializeAsync()
    {
        if (_disposed) return;
        await RefreshCapabilitiesAsync();
        if (_caps.HasAdapter && _caps.IsRadioOn && _devices.Count == 0)
            await ScanClassicDevicesAsync(includeUnpaired: false);
    }

    private async Task RefreshCapabilitiesAsync()
    {
        try
        {
            _caps = await _bluetooth.GetCapabilitiesAsync();
            AdapterStatusText.Text = _caps.StatusMessage;
            AdapterDot.Fill = _caps.HasAdapter && _caps.IsRadioOn ? AccentFg : _caps.HasAdapter ? DangerFg : MutedFg;
            EnableRadioButton.Visibility = _caps.HasAdapter && !_caps.IsRadioOn ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            AdapterStatusText.Text = "蓝牙适配器状态读取失败：" + ex.Message;
            AdapterDot.Fill = DangerFg;
        }
    }

    private async void EnableRadio_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            EnableRadioButton.IsEnabled = false;
            await _bluetooth.SetRadioPowerAsync(true);
            await RefreshCapabilitiesAsync();
        }
        finally
        {
            EnableRadioButton.IsEnabled = true;
        }
    }

    private void Role_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || !IsInitialized) return;
        ApplyRoleVisibility();
        NotifyActivity();
        ConfigurationChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ApplyRoleVisibility()
    {
        if (!IsInitialized) return;
        var server = SppServerRadio.IsChecked == true;
        ClientConfigGrid.Visibility = server ? Visibility.Collapsed : Visibility.Visible;
        ServerConfigGrid.Visibility = server ? Visibility.Visible : Visibility.Collapsed;
    }

    internal async Task ScanClassicDevicesAsync(bool includeUnpaired = true)
    {
        try
        {
            ScanClassicButton.IsEnabled = false;
            var found = await _bluetooth.DiscoverClassicDevicesAsync(includeUnpaired);
            var selectedAddr = ManualClassicMacBox.Text.Trim();

            _devices.Clear();
            foreach (var d in found) _devices.Add(new ClassicDeviceRow(d));

            if (!string.IsNullOrEmpty(selectedAddr))
            {
                var match = _devices.FirstOrDefault(r => string.Equals(r.Device.AddressFormatted, selectedAddr, StringComparison.OrdinalIgnoreCase));
                if (match is not null) ClassicDeviceBox.SelectedItem = match;
            }
            if (ClassicDeviceBox.SelectedItem is null && _devices.Count > 0)
                ClassicDeviceBox.SelectedIndex = 0;

            SppConsole.AppendSystemNote($"已发现 {found.Count} 台经典蓝牙设备。");
        }
        catch (Exception ex)
        {
            SppConsole.AppendSystemNote("扫描经典蓝牙失败：" + ex.Message);
        }
        finally
        {
            ScanClassicButton.IsEnabled = true;
        }
    }

    private async void ScanClassic_Click(object sender, RoutedEventArgs e)
    {
        await RefreshCapabilitiesAsync();
        await ScanClassicDevicesAsync(includeUnpaired: true);
    }

    private void ClassicDevice_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ClassicDeviceBox.SelectedItem is not ClassicDeviceRow row) return;
        ManualClassicMacBox.Text = row.Device.AddressFormatted;
        if (row.Device.MappedComPorts.Count > 0)
        {
            var comSummary = string.Join("、", row.Device.MappedComPorts.Select(c => $"{c.PortName} ({c.Direction})"));
            MappedComHintText.Text = $"系统蓝牙串口映射：{comSummary} —— 也可直接在串口调试标签中打开对应 COM 口。";
            MappedComHintText.Foreground = AccentFg;
        }
        else
        {
            MappedComHintText.Text = $"设备 {(row.Device.IsPaired ? "已配对" : "未配对")} · 服务：{string.Join(", ", row.Device.ServiceSummaries.DefaultIfEmpty("SPP 0x1101"))}";
            MappedComHintText.Foreground = MutedFg;
        }
    }

    private async void PairClassic_Click(object sender, RoutedEventArgs e)
    {
        var selected = ClassicDeviceBox.SelectedItem as ClassicDeviceRow;
        var hasMac = BluetoothAddressFormatter.TryParse(ManualClassicMacBox.Text, out var mac);
        if (selected is null && (!hasMac || mac == 0))
        {
            SppConsole.AppendSystemNote("请先选择蓝牙设备或填写 MAC 地址再配对。");
            return;
        }

        try
        {
            PairClassicButton.IsEnabled = false;
            var ok = await _bluetooth.TryPairDeviceAsync(selected?.Device.DeviceId ?? string.Empty, mac == 0 ? selected?.Device.RawAddress : mac);
            SppConsole.AppendSystemNote(ok ? "设备配对完成，正在刷新列表…" : "配对未完成或被取消。");
            if (ok) await ScanClassicDevicesAsync(includeUnpaired: false);
        }
        catch (Exception ex)
        {
            SppConsole.AppendSystemNote("配对失败：" + ex.Message);
        }
        finally
        {
            PairClassicButton.IsEnabled = true;
        }
    }

    internal async void ClientConnect_Click(object sender, RoutedEventArgs e)
    {
        if (_client is not null)
        {
            await DisconnectClientAsync();
            NotifyActivity();
            return;
        }

        if (!BluetoothAddressFormatter.TryParse(ManualClassicMacBox.Text, out var mac))
        {
            SppConsole.AppendSystemNote("请输入有效的 12 位蓝牙 MAC 地址或先从列表选择设备。");
            return;
        }
        if (!BluetoothUuidCatalog.TryParseUuid(SppServiceUuidBox.Text, out var svcUuid))
            svcUuid = BluetoothUuidCatalog.SerialPortProfileUuid;

        var selectedId = (ClassicDeviceBox.SelectedItem as ClassicDeviceRow)?.Device.AddressFormatted == BluetoothAddressFormatter.Format(mac)
            ? (ClassicDeviceBox.SelectedItem as ClassicDeviceRow)?.Device.DeviceId
            : null;

        try
        {
            ClientConnectButton.IsEnabled = false;
            SppConsole.AppendSystemNote($"正在连接 RFCOMM {BluetoothAddressFormatter.Format(mac)}…");
            var session = await _bluetooth.ConnectRfcommAsync(mac, svcUuid, selectedId);
            session.DataReceived += OnStreamDataReceived;
            session.Disconnected += OnClientDisconnected;
            _client = session;
            _config = _config with
            {
                DeviceAddress = session.PeerAddress,
                DeviceName = session.PeerName,
                RfcommServiceUuid = svcUuid.ToString().ToUpperInvariant()
            };
            ClientConnectButton.Content = "断开 RFCOMM";
            SppConsole.AppendSystemNote($"已通过 {session.ServiceName} 连接至 {session.PeerName} ({session.PeerAddress})。");
            NotifyActivity();
            ConfigurationChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            await DisconnectClientAsync();
            SppConsole.AppendSystemNote("RFCOMM 连接失败：" + ex.Message);
            NotifyActivity();
        }
        finally
        {
            ClientConnectButton.IsEnabled = true;
        }
    }

    internal async void ServerListen_Click(object sender, RoutedEventArgs e)
    {
        if (_server is not null)
        {
            await StopServerAsync();
            NotifyActivity();
            return;
        }

        if (!BluetoothUuidCatalog.TryParseUuid(SppServerUuidBox.Text, out var svcUuid))
            svcUuid = BluetoothUuidCatalog.SerialPortProfileUuid;

        var svcName = SppServerNameBox.Text.Trim();
        try
        {
            ServerListenButton.IsEnabled = false;
            var server = await _bluetooth.StartRfcommServerAsync(svcUuid, svcName);
            server.ClientConnected += OnServerClientConnected;
            server.ClientDisconnected += OnServerClientDisconnected;
            server.DataReceived += OnStreamDataReceived;
            server.StatusMessage += OnServerStatusMessage;
            _server = server;
            _config = _config with
            {
                Role = BluetoothTransportRole.ClassicSppServer,
                RfcommServiceUuid = svcUuid.ToString().ToUpperInvariant(),
                RfcommServiceName = server.ServiceName
            };
            ServerListenButton.Content = "停止监听";
            ServerPeerText.Text = $"正在广播监听 {server.ServiceName} ({BluetoothUuidCatalog.FormatShortOrFull(svcUuid)})，等待对端连接…";
            NotifyActivity();
            ConfigurationChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            await StopServerAsync();
            ServerPeerText.Text = "RFCOMM 监听启动失败：" + ex.Message;
            NotifyActivity();
        }
        finally
        {
            ServerListenButton.IsEnabled = true;
        }
    }

    private void OnStreamDataReceived(object? sender, ReadOnlyMemory<byte> data) => SppConsole.AppendRxBytes(data);

    private void OnClientDisconnected(object? sender, string? reason)
    {
        Dispatcher.BeginInvoke(async () =>
        {
            await DisconnectClientAsync();
            SppConsole.AppendSystemNote(string.IsNullOrWhiteSpace(reason) ? "RFCOMM 连接已断开。" : "RFCOMM 连接已断开：" + reason);
            NotifyActivity();
        });
    }

    private void OnServerClientConnected(object? sender, string peerLabel)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ServerPeerText.Text = $"已连接远程主机：{peerLabel}";
            SppConsole.AppendSystemNote($"RFCOMM 客户端已接入：{peerLabel}");
            NotifyActivity();
        });
    }

    private void OnServerClientDisconnected(object? sender, string? reason)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ServerPeerText.Text = string.IsNullOrWhiteSpace(reason) ? "对端已断开，继续等待连接…" : $"对端断开 ({reason})，继续等待连接…";
            NotifyActivity();
        });
    }

    private void OnServerStatusMessage(object? sender, string message)
        => Dispatcher.BeginInvoke(() => ServerPeerText.Text = message);

    private async Task SendRfcommAsync(ReadOnlyMemory<byte> data)
    {
        if (_client is { IsConnected: true } client)
        {
            await client.SendAsync(data);
            return;
        }
        if (_server is { HasClient: true } server)
        {
            await server.SendAsync(data);
            return;
        }
        throw new InvalidOperationException("当前无已连接的蓝牙 RFCOMM 通道。");
    }

    private async Task DisconnectClientAsync()
    {
        await SppConsole.StopSendingTasksAsync();
        if (_client is { } client)
        {
            _client = null;
            client.DataReceived -= OnStreamDataReceived;
            client.Disconnected -= OnClientDisconnected;
            await client.DisposeAsync();
        }
        ClientConnectButton.Content = "连接 RFCOMM";
    }

    private async Task StopServerAsync()
    {
        await SppConsole.StopSendingTasksAsync();
        if (_server is { } server)
        {
            _server = null;
            server.ClientConnected -= OnServerClientConnected;
            server.ClientDisconnected -= OnServerClientDisconnected;
            server.DataReceived -= OnStreamDataReceived;
            server.StatusMessage -= OnServerStatusMessage;
            await server.DisposeAsync();
        }
        ServerListenButton.Content = "开启 RFCOMM 监听";
        ServerPeerText.Text = "监听已停止。";
    }

    private void NotifyActivity()
    {
        ActivityChanged?.Invoke(this, EventArgs.Empty);
        SppConsole.NotifyConnectionStateChanged();
    }

    public Task ShutdownAsync() => _shutdown ??= ShutdownCoreAsync();

    private async Task ShutdownCoreAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await DisconnectClientAsync();
        await StopServerAsync();
    }

    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return new(ShutdownAsync());
    }

    public sealed record ClassicDeviceRow(BluetoothPairedDeviceInfo Device)
    {
        public string DisplayLabel
        {
            get
            {
                var state = Device.IsConnected ? "已连" : Device.IsPaired ? "已配对" : "未配对";
                var com = Device.MappedComPorts.Count > 0 ? $" · {string.Join("/", Device.MappedComPorts.Select(p => p.PortName))}" : string.Empty;
                return $"{Device.Name} ({Device.AddressFormatted}) [{state}{com}]";
            }
        }
    }
}
