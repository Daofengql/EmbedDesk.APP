using System.Globalization;
using System.IO.Ports;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Core.Diagnostics;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Diagnostics;
using EmbedDesk.Infrastructure.Networking;
using Microsoft.Win32;

namespace EmbedDesk.App.Controls;

internal enum DebugSessionKind { Serial, NetworkClient, NetworkServer, Pid, Camera, HttpClient, HttpServer, Mqtt, Ble, BluetoothSpp }
internal sealed record DebugSessionRequest(
    DebugSessionKind Kind,
    DebugToolEndpoint Endpoint,
    TransportOptions? NetworkOptions,
    HttpServerToolPreferences? HttpServerOptions = null,
    string HttpPfxPassword = "",
    BluetoothSessionConfig? BluetoothOptions = null);

public partial class DebugSessionDialog : UserControl
{
    private readonly MainWindowViewModel _workspace;
    private readonly bool _editing;
    private bool _loading;
    private bool _busy;
    private DebugSessionKind _kind;
    private HttpServerToolPreferences? _httpServerPrefs;
    private BluetoothSessionConfig? _bluetoothConfig;
    internal event EventHandler? Cancelled;
    internal event EventHandler? Submitted;
    internal DebugSessionRequest? Request { get; private set; }
    internal static readonly IReadOnlyDictionary<DebugToolTransport, string> TransportNames = new Dictionary<DebugToolTransport, string>
    {
        [DebugToolTransport.Serial] = "串口", [DebugToolTransport.TcpClient] = "TCP 客户端", [DebugToolTransport.TcpServer] = "TCP 服务端",
        [DebugToolTransport.UdpTarget] = "UDP 客户端", [DebugToolTransport.UdpListen] = "UDP 服务端", [DebugToolTransport.Udp] = "UDP 服务端"
    };
    private static readonly IReadOnlyDictionary<DebugSessionKind, string> KindNames = new Dictionary<DebugSessionKind, string>
    {
        [DebugSessionKind.Serial] = "串口调试", [DebugSessionKind.NetworkClient] = "TCP/UDP 客户端", [DebugSessionKind.NetworkServer] = "TCP/UDP 服务端",
        [DebugSessionKind.Pid] = "PID 调试", [DebugSessionKind.Camera] = "摄像头调试",
        [DebugSessionKind.HttpClient] = "HTTP 客户端", [DebugSessionKind.HttpServer] = "HTTP 服务端", [DebugSessionKind.Mqtt] = "MQTT 客户端",
        [DebugSessionKind.Ble] = "BLE 蓝牙调试", [DebugSessionKind.BluetoothSpp] = "经典蓝牙 SPP"
    };

    internal DebugSessionDialog(MainWindowViewModel workspace, DebugSessionKind? kind = null, DebugToolEndpoint? endpoint = null, TransportOptions? options = null, HttpServerToolPreferences? httpPrefs = null, BluetoothSessionConfig? bluetoothConfig = null)
    {
        _workspace = workspace;
        _editing = kind is not null;
        InitializeComponent();
        PortBox.ItemsSource = workspace.SerialPorts.ToArray();
        DataBitsBox.ItemsSource = new[] { 5, 6, 7, 8 };
        ParityBox.ItemsSource = Enum.GetValues<Parity>();
        StopBitsBox.ItemsSource = new[] { StopBits.One, StopBits.OnePointFive, StopBits.Two };
        FlowBox.ItemsSource = Enum.GetValues<Handshake>();
        ProtocolBox.ItemsSource = DebugToolConnectionChoices.Protocols;
        BtUartPresetBox.ItemsSource = BleUartPresetCatalog.All;
        BtUartPresetBox.SelectedIndex = 0;
        if (kind is { } selected) ShowSettings(selected, endpoint, options, httpPrefs, bluetoothConfig);
        Loaded += (_, _) =>
        {
            workspace.SerialPorts.CollectionChanged += PortsChanged;
            RefreshPortChoices();
            if (_editing) FocusFirstField(); else SerialTypeButton.Focus();
        };
        Unloaded += (_, _) => workspace.SerialPorts.CollectionChanged -= PortsChanged;
    }

    private void PortsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => RefreshPortChoices();
    private void RefreshPortChoices()
    {
        var selected = PortBox.SelectedItem as SerialPortRowViewModel;
        var text = PortBox.Text;
        var portName = selected is not null && (text == selected.SelectionLabel || text == selected.PortName) ? selected.PortName : text;
        var choices = _workspace.SerialPorts.ToList();
        if (selected is not null && choices.All(port => port.PortName != selected.PortName))
        {
            selected.IsAvailable = false;
            choices.Add(selected);
        }
        PortBox.ItemsSource = choices;
        var choice = choices.FirstOrDefault(port => string.Equals(port.PortName, portName, StringComparison.OrdinalIgnoreCase));
        PortBox.SelectedItem = choice;
        PortBox.Text = choice?.SelectionLabel ?? text;
    }

    private void Type_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<DebugSessionKind>(tag, out var kind)) ShowSettings(kind);
    }

    internal void ShowSettings(DebugSessionKind kind, DebugToolEndpoint? endpoint = null, TransportOptions? options = null, HttpServerToolPreferences? httpPrefs = null, BluetoothSessionConfig? bluetoothConfig = null)
    {
        _kind = kind;
        _httpServerPrefs = httpPrefs;
        _bluetoothConfig = bluetoothConfig;
        _loading = true;
        try
        {
            TypePicker.Visibility = Visibility.Collapsed;
            ConnectionFields.Visibility = ApplyButton.Visibility = Visibility.Visible;
            BackButton.Visibility = _editing ? Visibility.Collapsed : Visibility.Visible;
            Heading.Text = (_editing ? "编辑连接 · " : "新建 · ") + KindNames[kind];
            Description.Text = kind is DebugSessionKind.Pid or DebugSessionKind.Camera ? "设置通信参数，创建后在会话内连接设备。"
                : kind == DebugSessionKind.Serial ? "设置串口参数，也可以创建后再选择设备。"
                : kind == DebugSessionKind.HttpServer ? "设置监听端点与 HTTPS 参数，创建后在会话内管理路由与抓包。"
                : kind is DebugSessionKind.Ble or DebugSessionKind.BluetoothSpp ? "选择角色与预设，可在会话内直接扫描并连接设备。"
                : "设置连接端点，收发内容在会话内管理。";
            ApplyButton.Content = _editing ? "应用设置" : (IsNetwork || IsHttpServer) ? "创建并启动" : "创建会话";
            var transport = kind switch
            {
                DebugSessionKind.NetworkClient or DebugSessionKind.HttpClient or DebugSessionKind.Mqtt => DebugToolTransport.TcpClient,
                DebugSessionKind.NetworkServer or DebugSessionKind.HttpServer => DebugToolTransport.TcpServer,
                _ => DebugToolTransport.Serial
            };
            endpoint ??= new(transport, transport is DebugToolTransport.TcpServer or DebugToolTransport.UdpListen ? "0.0.0.0" : "127.0.0.1",
                kind == DebugSessionKind.HttpServer ? 8080 : kind == DebugSessionKind.Mqtt ? 1883 : 9000,
                new() { PortName = _workspace.SerialPorts.FirstOrDefault()?.PortName ?? "" });
            var transportChoices = TransportNames.Where(p => kind switch
            {
                DebugSessionKind.NetworkClient => p.Key is DebugToolTransport.TcpClient or DebugToolTransport.UdpTarget,
                DebugSessionKind.NetworkServer => p.Key is DebugToolTransport.TcpServer or DebugToolTransport.UdpListen,
                _ => p.Key == transport
            });
            TransportBox.ItemsSource = IsDeviceTool ? DebugToolConnectionChoices.Types : transportChoices.Select(p => IsRawNetwork
                ? new KeyValuePair<DebugToolTransport, string>(p.Key, p.Key is DebugToolTransport.TcpClient or DebugToolTransport.TcpServer ? "TCP" : "UDP") : p).ToArray();
            ProtocolBox.SelectedValue = DebugToolConnectionChoices.ProtocolFor(endpoint.Transport);
            TransportBox.SelectedValue = IsDeviceTool ? DebugToolConnectionChoices.TypeFor(endpoint.Transport)
                : kind == DebugSessionKind.NetworkServer && endpoint.Transport == DebugToolTransport.Udp ? DebugToolTransport.UdpListen : endpoint.Transport;
            LockUdpPeerBox.IsChecked = endpoint.Transport == DebugToolTransport.Udp;
            TransportLabel.Text = IsRawNetwork ? "协议" : "连接方式";
            TransportFields.Visibility = !IsBluetooth && (IsRawNetwork || kind is DebugSessionKind.Pid or DebugSessionKind.Camera) ? Visibility.Visible : Visibility.Collapsed;
            var serial = endpoint.Serial ?? new();
            PortBox.SelectedValue = serial.PortName; PortBox.Text = serial.PortName;
            BaudBox.Text = serial.BaudRate.ToString(CultureInfo.InvariantCulture); DataBitsBox.SelectedItem = serial.DataBits;
            ParityBox.SelectedItem = serial.Parity; StopBitsBox.SelectedItem = serial.StopBits; FlowBox.SelectedItem = serial.Handshake;
            HostBox.Text = endpoint.Host; PortNumberBox.Text = endpoint.Port.ToString(CultureInfo.InvariantCulture);
            LocalHostBox.Text = endpoint.LocalHost; LocalPortBox.Text = endpoint.LocalPort.ToString(CultureInfo.InvariantCulture);
            TimeoutBox.Text = endpoint.TimeoutMilliseconds.ToString(CultureInfo.InvariantCulture);
            ReconnectBox.IsChecked = options?.AutoReconnect ?? kind is DebugSessionKind.HttpClient or DebugSessionKind.Mqtt;
            MqttTopicBox.Text = options?.MqttTopic ?? "embeddesk"; MqttUsernameBox.Text = options?.MqttUsername ?? "";
            MqttPasswordBox.Password = options?.MqttPassword ?? ""; MqttTlsBox.IsChecked = options?.MqttUseTls == true;
            HttpCorsBox.IsChecked = httpPrefs?.EnableCors ?? true;
            HttpHttpsBox.IsChecked = httpPrefs?.UseHttps == true;
            HttpCertModeBox.SelectedIndex = httpPrefs?.CertificateMode == HttpMockCertificateMode.PfxFile ? 1 : 0;
            HttpPfxPathBox.Text = httpPrefs?.PfxPath ?? string.Empty;
            HttpPfxPasswordBox.Clear();
            ConfigureBluetoothInputs(kind, bluetoothConfig);
            ErrorText.Visibility = Visibility.Collapsed;
        }
        finally { _loading = false; UpdateFields(); }
        DialogScroll.ScrollToTop();
        FocusFirstField();
    }

    private bool IsBluetooth => _kind is DebugSessionKind.Ble or DebugSessionKind.BluetoothSpp;
    private bool IsNetwork => _kind is not (DebugSessionKind.Serial or DebugSessionKind.Pid or DebugSessionKind.Camera or DebugSessionKind.HttpServer or DebugSessionKind.Ble or DebugSessionKind.BluetoothSpp);
    private bool IsHttpServer => _kind == DebugSessionKind.HttpServer;
    private bool IsDeviceTool => _kind is DebugSessionKind.Pid or DebugSessionKind.Camera;
    private bool IsRawNetwork => _kind is DebugSessionKind.NetworkClient or DebugSessionKind.NetworkServer;
    private DebugToolTransport? SelectedTransport => TransportBox.SelectedValue is DebugToolTransport transport
        ? IsDeviceTool ? DebugToolConnectionChoices.Resolve(transport, ProtocolBox.SelectedValue is TransportProtocol protocol ? protocol : TransportProtocol.Tcp)
            : _kind == DebugSessionKind.NetworkServer && transport == DebugToolTransport.UdpListen && LockUdpPeerBox.IsChecked == true ? DebugToolTransport.Udp : transport
        : null;
    private void FocusFirstField()
    {
        if (IsBluetooth) BtRoleBox.Focus();
        else if (TransportFields.IsVisible) TransportBox.Focus();
        else if (SerialFields.IsVisible) PortBox.Focus();
        else HostBox.Focus();
    }
    private void ConfigureBluetoothInputs(DebugSessionKind kind, BluetoothSessionConfig? cfg)
    {
        if (kind == DebugSessionKind.Ble)
        {
            BtRoleBox.ItemsSource = new KeyValuePair<BluetoothTransportRole, string>[]
            {
                new(BluetoothTransportRole.BleCentral, "BLE 主机（广播扫描 / GATT 读写 / 透传）"),
                new(BluetoothTransportRole.BlePeripheral, "BLE 从机模拟（自定义广播 / GATT Server）")
            };
            var role = cfg?.Role == BluetoothTransportRole.BlePeripheral ? BluetoothTransportRole.BlePeripheral : BluetoothTransportRole.BleCentral;
            BtRoleBox.SelectedValue = role;
            BtAddressBox.Text = cfg?.DeviceAddress ?? string.Empty;
            BtUartPresetBox.SelectedItem = BleUartPresetCatalog.FindById(cfg?.BleUartPresetId) ?? BleUartPresetCatalog.All[0];
            BtBleViewBox.SelectedIndex = string.Equals(cfg?.PreferredViewMode, "Uart", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        }
        else if (kind == DebugSessionKind.BluetoothSpp)
        {
            BtRoleBox.ItemsSource = new KeyValuePair<BluetoothTransportRole, string>[]
            {
                new(BluetoothTransportRole.ClassicSppClient, "RFCOMM 客户端（主动连接蓝牙设备）"),
                new(BluetoothTransportRole.ClassicSppServer, "RFCOMM 服务端（监听等待蓝牙接入）")
            };
            var role = cfg?.Role == BluetoothTransportRole.ClassicSppServer ? BluetoothTransportRole.ClassicSppServer : BluetoothTransportRole.ClassicSppClient;
            BtRoleBox.SelectedValue = role;
            BtAddressBox.Text = cfg?.DeviceAddress ?? string.Empty;
            BtRfcommUuidBox.Text = string.IsNullOrWhiteSpace(cfg?.RfcommServiceUuid) ? BluetoothUuidCatalog.SerialPortProfileUuid.ToString().ToUpperInvariant() : cfg.RfcommServiceUuid;
            BtRfcommNameBox.Text = string.IsNullOrWhiteSpace(cfg?.RfcommServiceName) ? "EmbedDesk SPP" : cfg.RfcommServiceName;
        }
    }
    private void BtRole_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && IsInitialized) UpdateFields();
    }
    private void Transport_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || !IsInitialized) return;
        if (SelectedTransport is { } transport)
        {
            if (HostBox.Text is "0.0.0.0" or "127.0.0.1") HostBox.Text = transport is DebugToolTransport.TcpClient or DebugToolTransport.UdpTarget ? "127.0.0.1" : "0.0.0.0";
        }
        UpdateFields();
    }
    private void Protocol_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && IsInitialized) UpdateFields();
    }
    private void UdpMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loading && IsInitialized) UpdateFields();
    }
    private void HttpHttps_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loading && IsInitialized) UpdateHttpTlsVisibility();
    }
    private void HttpCertMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && IsInitialized) UpdateHttpTlsVisibility();
    }
    private void BrowseHttpPfx_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 PFX / PKCS#12 证书文件",
            Filter = "PKCS#12 证书|*.pfx;*.p12|所有文件|*.*"
        };
        var owner = Window.GetWindow(this);
        var ok = owner is not null ? dialog.ShowDialog(owner) == true : dialog.ShowDialog() == true;
        if (ok) HttpPfxPathBox.Text = dialog.FileName;
    }
    private void UpdateHttpTlsVisibility()
    {
        var show = IsHttpServer && HttpHttpsBox.IsChecked == true;
        HttpCertModeGrid.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        HttpPfxPanel.Visibility = show && HttpCertModeBox.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
    }
    private void UpdateFields()
    {
        if (IsBluetooth)
        {
            ProtocolFields.Visibility = SerialFields.Visibility = NetworkFields.Visibility = MqttFields.Visibility = HttpServerFields.Visibility = LockUdpPeerBox.Visibility = ReconnectBox.Visibility = Visibility.Collapsed;
            BluetoothFields.Visibility = Visibility.Visible;
            var isBle = _kind == DebugSessionKind.Ble;
            BtBleOptionsPanel.Visibility = isBle ? Visibility.Visible : Visibility.Collapsed;
            BtSppOptionsPanel.Visibility = isBle ? Visibility.Collapsed : Visibility.Visible;
            var btRole = BtRoleBox.SelectedValue is BluetoothTransportRole r ? r : BluetoothTransportRole.BleCentral;
            BtAddressRow.Visibility = btRole is BluetoothTransportRole.BleCentral or BluetoothTransportRole.ClassicSppClient ? Visibility.Visible : Visibility.Collapsed;
            BtSppServerNameRow.Visibility = btRole == BluetoothTransportRole.ClassicSppServer ? Visibility.Visible : Visibility.Collapsed;
            ModeHint.Text = isBle
                ? "使用 Windows 内置蓝牙适配器：主机支持广播扫描、GATT 读写/Notify 及 MTU 透传；从机模拟支持由网卡角色决定。"
                : "通过 Windows 蓝牙协议栈直接收发 RFCOMM 数据，同时自动识别已配对蓝牙设备的虚拟传出 COM 端口。";
            return;
        }
        BluetoothFields.Visibility = Visibility.Collapsed;
        if (SelectedTransport is not { } t) return;
        ProtocolFields.Visibility = IsDeviceTool && t != DebugToolTransport.Serial ? Visibility.Visible : Visibility.Collapsed;
        SerialFields.Visibility = t == DebugToolTransport.Serial ? Visibility.Visible : Visibility.Collapsed;
        NetworkFields.Visibility = t == DebugToolTransport.Serial ? Visibility.Collapsed : Visibility.Visible;
        var client = t is DebugToolTransport.TcpClient or DebugToolTransport.UdpTarget;
        HostLabel.Text = client ? "远程地址" : "本机监听地址";
        LocalFields.Visibility = client && _kind != DebugSessionKind.Mqtt ? Visibility.Visible : Visibility.Collapsed;
        TimeoutFields.Visibility = t == DebugToolTransport.TcpClient && _kind != DebugSessionKind.Mqtt ? Visibility.Visible : Visibility.Collapsed;
        MqttFields.Visibility = _kind == DebugSessionKind.Mqtt ? Visibility.Visible : Visibility.Collapsed;
        HttpServerFields.Visibility = IsHttpServer ? Visibility.Visible : Visibility.Collapsed;
        UpdateHttpTlsVisibility();
        LockUdpPeerBox.Visibility = _kind == DebugSessionKind.NetworkServer && t is DebugToolTransport.UdpListen or DebugToolTransport.Udp ? Visibility.Visible : Visibility.Collapsed;
        ReconnectBox.Visibility = IsNetwork && t == DebugToolTransport.TcpClient ? Visibility.Visible : Visibility.Collapsed;
        ModeHint.Text = _kind == DebugSessionKind.Mqtt ? "连接后订阅并发布到所填主题。TLS 会验证服务器证书。"
            : IsHttpServer ? "监听 HTTP/HTTPS 请求，支持路由 Mock、动态模板、OTA 固件断点下载、故障注入与 cURL 导出；端口 0 由系统分配。"
            : t switch
        {
            DebugToolTransport.Serial => "创建会话不会打开串口；流控默认关闭。",
            DebugToolTransport.Udp => "首个数据报锁定发送端；回复只发给该对端，重新连接后解除锁定。",
            DebugToolTransport.UdpTarget => "只与指定目标收发；本地端口为 0 时由系统分配。",
            DebugToolTransport.UdpListen => "接收多个对端的数据报，保留报文边界，可选择回复对端。",
            DebugToolTransport.TcpServer => _kind is DebugSessionKind.Pid or DebugSessionKind.Camera ? "等待一个开发板连接；本会话只解析该开发板的数据。" : "监听本机端口；可向全部或指定客户端发送。",
            _ => "本地地址 0.0.0.0 使用系统路由；本地端口 0 由系统分配。"
        };
    }

    internal DebugToolEndpoint ReadEndpoint()
    {
        if (IsBluetooth) return new DebugToolEndpoint(DebugToolTransport.Serial, "127.0.0.1", 9000, new());
        if (SelectedTransport is not { } transport) throw new ArgumentException("请选择连接方式。");
        static int Number(TextBox box) => int.Parse(box.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture);
        var portName = PortBox.Text.Trim();
        if (PortBox.SelectedItem is SerialPortRowViewModel selected && (portName == selected.SelectionLabel || portName == selected.PortName)) portName = selected.PortName;
        var serial = transport == DebugToolTransport.Serial ? new SerialPortSettings
        {
            PortName = portName,
            BaudRate = Number(BaudBox), DataBits = (int)DataBitsBox.SelectedItem, Parity = (Parity)ParityBox.SelectedItem,
            StopBits = (StopBits)StopBitsBox.SelectedItem, Handshake = (Handshake)FlowBox.SelectedItem
        } : null;
        var endpoint = new DebugToolEndpoint(transport, HostBox.Text.Trim(), transport == DebugToolTransport.Serial ? 9000 : Number(PortNumberBox), serial)
        {
            LocalHost = transport is DebugToolTransport.TcpClient or DebugToolTransport.UdpTarget ? LocalHostBox.Text.Trim() : "0.0.0.0",
            LocalPort = transport is DebugToolTransport.TcpClient or DebugToolTransport.UdpTarget ? Number(LocalPortBox) : 0,
            TimeoutMilliseconds = transport == DebugToolTransport.TcpClient ? Number(TimeoutBox) : 10000
        };
        // An unconfigured serial session can be created before its device is plugged in.
        DebugConnectionPreset.Validate(endpoint, allowUnconfiguredSerial: !_editing);
        return endpoint;
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        try
        {
            var endpoint = ReadEndpoint();
            TransportOptions? options = null;
            if (IsNetwork)
            {
                var raw = DebugConnectionPreset.ToOptions(endpoint);
                options = new()
                {
                    Protocol = _kind == DebugSessionKind.Mqtt ? TransportProtocol.Mqtt : endpoint.Transport is DebugToolTransport.Udp or DebugToolTransport.UdpListen or DebugToolTransport.UdpTarget ? TransportProtocol.Udp : TransportProtocol.Tcp,
                    TreatAsHttp = _kind is DebugSessionKind.HttpClient or DebugSessionKind.HttpServer,
                    Mode = raw.Mode, LocalHost = raw.LocalHost, LocalPort = raw.LocalPort, ClientLocalAddress = raw.ClientLocalAddress,
                    RemoteHost = raw.RemoteHost, RemotePort = raw.RemotePort, ConnectTimeoutMilliseconds = raw.ConnectTimeoutMilliseconds,
                    LockFirstUdpPeer = raw.LockFirstUdpPeer,
                    AutoReconnect = endpoint.Transport == DebugToolTransport.TcpClient && ReconnectBox.IsChecked == true,
                    MqttTopic = MqttTopicBox.Text.Trim(), MqttUsername = MqttUsernameBox.Text.Trim(),
                    MqttPassword = MqttPasswordBox.Password, MqttUseTls = MqttTlsBox.IsChecked == true
                };
                if (_kind == DebugSessionKind.Mqtt && string.IsNullOrWhiteSpace(options.MqttTopic)) throw new ArgumentException("请填写 MQTT 主题。");
            }
            HttpServerToolPreferences? httpOptions = null;
            var httpPfxPassword = string.Empty;
            if (IsHttpServer)
            {
                var useHttps = HttpHttpsBox.IsChecked == true;
                var certMode = HttpCertModeBox.SelectedIndex == 1
                    ? HttpMockCertificateMode.PfxFile
                    : HttpMockCertificateMode.AutoSelfSigned;
                var pfxPath = HttpPfxPathBox.Text.Trim();
                if (useHttps && certMode == HttpMockCertificateMode.PfxFile && string.IsNullOrWhiteSpace(pfxPath))
                    throw new ArgumentException("请选择 PFX 证书文件路径。");
                httpOptions = (_httpServerPrefs ?? HttpServerView.BuildDefaultPreferences()) with
                {
                    ListenAddress = endpoint.Host,
                    Port = endpoint.Port,
                    EnableCors = HttpCorsBox.IsChecked == true,
                    UseHttps = useHttps,
                    CertificateMode = certMode,
                    PfxPath = pfxPath,
                    InitializedRules = true
                };
                httpPfxPassword = HttpPfxPasswordBox.Password;
            }
            var btOptions = ReadBluetoothConfig();
            Request = new(_kind, endpoint, options, httpOptions, httpPfxPassword, btOptions);
            Submitted?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException) { ShowError(ex.Message); }
    }

    private BluetoothSessionConfig? ReadBluetoothConfig()
    {
        if (!IsBluetooth) return null;
        var macText = BtAddressBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(macText))
        {
            if (!BluetoothAddressFormatter.TryParse(macText, out var parsedMac))
                throw new ArgumentException("蓝牙 MAC 地址格式无效，请输入 12 位十六进制 MAC（或留空在会话内扫描）。");
            macText = BluetoothAddressFormatter.Format(parsedMac);
        }
        var role = BtRoleBox.SelectedValue is BluetoothTransportRole r
            ? r
            : (_kind == DebugSessionKind.Ble ? BluetoothTransportRole.BleCentral : BluetoothTransportRole.ClassicSppClient);
        var preset = BtUartPresetBox.SelectedItem as BleUartPreset ?? BleUartPresetCatalog.All[0];
        var viewMode = (BtBleViewBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "Gatt";
        var sppUuid = string.IsNullOrWhiteSpace(BtRfcommUuidBox.Text)
            ? BluetoothUuidCatalog.SerialPortProfileUuid.ToString().ToUpperInvariant()
            : BtRfcommUuidBox.Text.Trim();
        if (_kind == DebugSessionKind.BluetoothSpp && !BluetoothUuidCatalog.TryParseUuid(sppUuid, out _))
            throw new ArgumentException("RFCOMM 服务 UUID 格式无效（例如 1101 或 128 位 UUID）。");

        return (_bluetoothConfig ?? new BluetoothSessionConfig()) with
        {
            Role = role,
            DeviceAddress = macText,
            BleUartPresetId = preset.Id,
            BleServiceUuid = preset.ServiceUuid.ToString().ToUpperInvariant(),
            BleTxUuid = preset.TxCharacteristicUuid.ToString().ToUpperInvariant(),
            BleRxUuid = preset.RxCharacteristicUuid.ToString().ToUpperInvariant(),
            PreferredViewMode = viewMode,
            RfcommServiceUuid = sppUuid,
            RfcommServiceName = string.IsNullOrWhiteSpace(BtRfcommNameBox.Text) ? "EmbedDesk SPP" : BtRfcommNameBox.Text.Trim()
        };
    }

    internal void SetBusy(bool busy)
    {
        _busy = busy;
        ConnectionFields.IsEnabled = TypePicker.IsEnabled = ApplyButton.IsEnabled = BackButton.IsEnabled = CancelButton.IsEnabled = CloseButton.IsEnabled = !busy;
    }
    internal void ShowError(string message) { ErrorText.Text = message; ErrorText.Visibility = Visibility.Visible; }
    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        RefreshButton.IsEnabled = false;
        var selected = PortBox.Text;
        try { await _workspace.ScanSerialPortsCommand.ExecuteAsync(null); if (PortBox.SelectedItem is null) PortBox.Text = selected; }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { RefreshButton.IsEnabled = true; }
    }
    private void Back_Click(object sender, RoutedEventArgs e)
    {
        TypePicker.Visibility = Visibility.Visible;
        ConnectionFields.Visibility = ApplyButton.Visibility = BackButton.Visibility = ErrorText.Visibility = Visibility.Collapsed;
        Heading.Text = "新建调试会话"; Description.Text = "选择会话类型，每个会话独立连接与收发。";
        MqttPasswordBox.Clear(); HttpPfxPasswordBox.Clear(); _httpServerPrefs = null; Request = null;
        DialogScroll.ScrollToTop(); SerialTypeButton.Focus();
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) { if (!_busy) Cancelled?.Invoke(this, EventArgs.Empty); }
    private void Dialog_KeyDown(object sender, KeyEventArgs e)
    {
        if (_busy) return;
        if (e.Key == Key.Escape) { e.Handled = true; Cancelled?.Invoke(this, EventArgs.Empty); }
        else if (e.Key == Key.Enter && ApplyButton.IsVisible && e.OriginalSource is not Button) { e.Handled = true; Apply_Click(sender, e); }
    }
}
