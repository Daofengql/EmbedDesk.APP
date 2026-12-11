using System.Collections.ObjectModel;
using System.Text;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Diagnostics;

namespace EmbedDesk.App.ViewModels;

public sealed class NetworkSessionViewModel : ObservableObject, IAsyncDisposable, IProtocolHelperHost
{
    private ITransportSession _session;
    private BoundedDispatcherQueue<TransportMessage> _receiveQueue;
    private Task? _stopTask;
    private string? _receiveError;
    private bool _separateMessages = true;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly Action<string, string, TransportEventKind> _log;
    private readonly Action<NetworkDisplayPreferences>? _saveDisplayPreferences;
    private readonly HashSet<string> _tcpPeers = new(StringComparer.Ordinal);
    private IPEndPoint? _probePeer;
    private string _state = "未启动", _lastMessage = "就绪", _httpStartLine = string.Empty, _httpHeadersText = string.Empty;
    private string _sendText = string.Empty, _interval = "1000", _jobStatus = "未运行";
    private NetworkPeerTarget _selectedPeerTarget = NetworkPeerTarget.Broadcast;
    private PayloadChecksumMode _checksumMode = PayloadChecksumMode.None;
    private bool _sendAsHex, _appendCrLf, _hexDisplay, _showTime = true, _showSent = true, _autoScroll = true, _queueRepeat, _isSending, _disposed;
    public NetworkSessionViewModel(ITransportSession session, Action<string, string, TransportEventKind> log,
        NetworkDisplayPreferences? displayPreferences = null,
        Action<NetworkDisplayPreferences>? saveDisplayPreferences = null)
    {
        _session = session; _log = log; _saveDisplayPreferences = saveDisplayPreferences;
        _receiveQueue = CreateReceiveQueue(session);
        _hexDisplay = displayPreferences?.HexDisplay ?? false;
        _showTime = displayPreferences?.ShowTime ?? true;
        _showSent = displayPreferences?.ShowSent ?? true;
        _autoScroll = displayPreferences?.AutoScroll ?? true;
        _session.MessageReceived += OnMessageReceived;
        StartStopCommand = new AsyncRelayCommand(ToggleAsync);
        SendCommand = new AsyncRelayCommand(SendCurrentAsync, () => CanSend && SendText.Length > 0);
        RepeatSendCommand = new AsyncRelayCommand(ct => RunJobAsync(false, ct), () => CanSend && !IsSending && SendText.Length > 0);
        RunQueueCommand = new AsyncRelayCommand(ct => RunJobAsync(true, ct), () => CanSend && !IsSending);
        StopSendingCommand = new RelayCommand(StopSending);
        AddQueueItemCommand = new RelayCommand(() => SendQueue.Add(new SerialSendQueueItem { Payload = SendText }));
        RemoveQueueItemCommand = new RelayCommand(() => { if (SelectedQueueItem is not null) SendQueue.Remove(SelectedQueueItem); });
    }
    public string AutomationId { get; } = Guid.NewGuid().ToString("N");
    internal ITransportSession Session => _session;
    public string Id => _session.Id;
    internal TransportOptions Options => _session.Options;
    internal async Task ReconfigureAsync(ITransportSession replacement)
    {
        if (!CanStart || IsSending || _stopTask is { IsCompleted: false }) { await replacement.DisposeAsync(); throw new InvalidOperationException("请先停止连接和发送任务，再应用连接设置。"); }
        await _session.StopAsync();
        _session.MessageReceived -= OnMessageReceived;
        await _session.DisposeAsync();
        _receiveQueue.Dispose();
        _session = replacement;
        _receiveQueue = CreateReceiveQueue(replacement); _receiveError = null;
        _session.MessageReceived += OnMessageReceived;
        PeerTargets.Clear(); PeerTargets.Add(NetworkPeerTarget.Broadcast); SelectedPeerTarget = NetworkPeerTarget.Broadcast;
        NetworkStatus.Stop("未启动"); _tcpPeers.Clear(); _probePeer = null; State = "未启动";
        OnPropertyChanged(nameof(Protocol)); OnPropertyChanged(nameof(Mode)); OnPropertyChanged(nameof(IsServer));
        OnPropertyChanged(nameof(SupportsPeerTargeting)); NotifyCommands();
        OnPropertyChanged(nameof(IsDatagram));
    }
    public string Protocol => _session.Options.Protocol.ToString().ToUpperInvariant();
    public string Mode => _session.Options.Mode == TransportMode.Client ? "客户端" : "服务端";
    public string Endpoint => _session.Options.Mode == TransportMode.Client ? $"{_session.Options.RemoteHost}:{_session.Options.RemotePort}" : LocalEndpoint;
    public string Detail => _session.Options.Protocol == TransportProtocol.Mqtt
        ? $"{Protocol} · {Endpoint} · {_session.Options.MqttTopic}"
        : $"{Protocol} · {Mode} · {Endpoint}";
    public string LocalEndpoint => _session.BoundLocalEndpoint ?? $"{_session.Options.LocalHost}:{_session.Options.LocalPort}";
    public bool IsServer => _session.Options.Mode == TransportMode.Server;
    public string ServerConnectionAddresses => GetServerConnectionAddresses();
    public string SendTargetHint => _session.Options.LockFirstUdpPeer
        ? _probePeer is null ? "等待首个 UDP 数据报，随后锁定该对端" : $"仅回复已锁定的 UDP 对端 {_probePeer}"
        : _session.Options.Mode == TransportMode.Client
        ? _session.Options.Protocol == TransportProtocol.Mqtt ? $"发布到 MQTT 主题 {_session.Options.MqttTopic}" : $"发送到 {Endpoint}"
        : SelectedPeerTarget.IsBroadcast
            ? _session.Options.Protocol == TransportProtocol.Tcp ? "发送到全部已连接的 TCP 客户端" : $"发送到最近的 UDP 对端（尚未收到数据时使用 {_session.Options.RemoteHost}:{_session.Options.RemotePort}）"
            : $"发送到客户端 {SelectedPeerTarget.DisplayName}";
    public bool SupportsPeerTargeting => IsServer && !_session.Options.LockFirstUdpPeer;
    public ObservableCollection<NetworkPeerTarget> PeerTargets { get; } = [NetworkPeerTarget.Broadcast];
    public NetworkPeerTarget SelectedPeerTarget
    {
        get => _selectedPeerTarget;
        set
        {
            if (value is null || !SetProperty(ref _selectedPeerTarget, value)) return;
            OnPropertyChanged(nameof(SendTargetHint));
        }
    }
    public string State { get => _state; private set => SetProperty(ref _state, value); }
    public string LastMessage { get => _lastMessage; private set => SetProperty(ref _lastMessage, value); }
    public string HttpStartLine { get => _httpStartLine; private set => SetProperty(ref _httpStartLine, value); }
    public string HttpHeadersText { get => _httpHeadersText; private set => SetProperty(ref _httpHeadersText, value); }
    public bool TreatAsHttp => _session.Options.TreatAsHttp;
    public bool IsDatagram => _session.Options.Protocol == TransportProtocol.Udp;
    public bool SeparateMessages { get => _separateMessages; set => SetProperty(ref _separateMessages, value); }
    public bool AutoReconnect => _session.Options.AutoReconnect;
    public TerminalBufferViewModel Terminal { get; } = new();
    public NetworkStatusViewModel NetworkStatus { get; } = new();
    public bool CanSend => !_disposed && (_session.State == TransportSessionState.Connected || _session.Options.Protocol == TransportProtocol.Udp && _session.State == TransportSessionState.Listening);
    public bool CanStart => _session.State is TransportSessionState.Created or TransportSessionState.Stopped or TransportSessionState.Faulted;
    public string StartStopLabel => CanStart ? "启动" : "停止";
    public string StartStopGlyph => CanStart ? "\uE768" : "\uE71A";
    public string SendText { get => _sendText; set { if (SetProperty(ref _sendText, value)) { NotifyCommands(); OnPropertyChanged(nameof(ChecksumPreview)); } } }
    public bool SendAsHex { get => _sendAsHex; set { if (SetProperty(ref _sendAsHex, value)) OnPropertyChanged(nameof(ChecksumPreview)); } }
    public bool AppendCrLf { get => _appendCrLf; set { if (SetProperty(ref _appendCrLf, value)) OnPropertyChanged(nameof(ChecksumPreview)); } }
    public PayloadChecksumMode ChecksumMode { get => _checksumMode; set { if (SetProperty(ref _checksumMode, value)) OnPropertyChanged(nameof(ChecksumPreview)); } }
    public IReadOnlyList<PayloadChecksumMode> ChecksumOptions => PayloadChecksumCodec.AllModes;
    public string ChecksumPreview => SendPayload.TryPreviewChecksum(SendText, SendAsHex, AppendCrLf ? SerialLineEnding.CrLf : SerialLineEnding.None, "UTF-8", ChecksumMode);
    public bool HexDisplay { get => _hexDisplay; set { if (SetProperty(ref _hexDisplay, value)) SaveDisplayPreferences(); } }
    public bool ShowTime { get => _showTime; set { if (SetProperty(ref _showTime, value)) SaveDisplayPreferences(); } }
    public bool ShowSent { get => _showSent; set { if (SetProperty(ref _showSent, value)) SaveDisplayPreferences(); } }
    public bool AutoScroll { get => _autoScroll; set { if (SetProperty(ref _autoScroll, value)) SaveDisplayPreferences(); } }
    public string IntervalMs { get => _interval; set => SetProperty(ref _interval, value); }
    public bool QueueRepeat { get => _queueRepeat; set => SetProperty(ref _queueRepeat, value); }
    public bool IsSending { get => _isSending; private set { if (SetProperty(ref _isSending, value)) NotifyCommands(); } }
    public string JobStatus { get => _jobStatus; private set => SetProperty(ref _jobStatus, value); }
    public ObservableCollection<SerialSendQueueItem> SendQueue { get; } = [];
    public SerialSendQueueItem? SelectedQueueItem { get; set; }
    public IAsyncRelayCommand StartStopCommand { get; }
    public IAsyncRelayCommand SendCommand { get; }
    public IAsyncRelayCommand RepeatSendCommand { get; }
    public IAsyncRelayCommand RunQueueCommand { get; }
    public IRelayCommand StopSendingCommand { get; }
    public IRelayCommand AddQueueItemCommand { get; }
    public IRelayCommand RemoveQueueItemCommand { get; }
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!CanStart) return Task.CompletedTask;
        if (_stopTask is { IsCompleted: false }) throw new InvalidOperationException("连接仍在停止中。");
        _receiveQueue.Dispose(); _receiveQueue = CreateReceiveQueue(_session); _receiveError = null;
        return _session.StartAsync(cancellationToken);
    }
    public Task StopAsync(CancellationToken cancellationToken = default) => _stopTask is { IsCompleted: false } ? _stopTask : _stopTask = StopCoreAsync(cancellationToken);
    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        StopSending(); SendCommand.Cancel(); NetworkStatus.Stop("探测已停止");
        await _session.StopAsync(cancellationToken);
        foreach (var command in new[] { SendCommand, RepeatSendCommand, RunQueueCommand })
            if (command.ExecutionTask is { } task) await task;
    }
    public async Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        await _sendGate.WaitAsync(cancellationToken);
        try { await _session.SendAsync(payload, cancellationToken); }
        finally { _sendGate.Release(); }
    }
    internal async Task WriteAutomationAsync(ReadOnlyMemory<byte> payload, string? remoteEndpoint, CancellationToken cancellationToken)
    {
        if (!CanSend) throw new InvalidOperationException("网络会话尚未连接或监听。");
        await _sendGate.WaitAsync(cancellationToken);
        try
        {
            if (!string.IsNullOrWhiteSpace(remoteEndpoint)) await _session.SendToAsync(payload, remoteEndpoint, cancellationToken);
            else await _session.SendAsync(payload, cancellationToken);
        }
        finally { _sendGate.Release(); }
    }
    private async Task ToggleAsync()
    {
        try { if (CanStart) { await _session.StopAsync(); await StartAsync(); } else await StopAsync(); }
        catch (Exception ex) { ReportError(ex); }
    }
    public event EventHandler<byte[]>? FrameReceived;
    bool IProtocolHelperHost.IsNetworkDefault => true;
    bool IProtocolHelperHost.CanDirectSend => CanSend && !IsSending;

    void IProtocolHelperHost.FillSendBuffer(string text, bool asHex, bool appendCrLf, bool clearChecksum)
    {
        SendAsHex = asHex;
        AppendCrLf = appendCrLf;
        if (clearChecksum) ChecksumMode = PayloadChecksumMode.None;
        SendText = text;
    }

    void IProtocolHelperHost.EnqueuePayload(string text)
    {
        if (!string.IsNullOrWhiteSpace(text))
            SendQueue.Add(new SerialSendQueueItem { Payload = text });
    }

    async Task IProtocolHelperHost.DirectSendRawAsync(byte[] bytes, string summary)
    {
        if (!CanSend || IsSending)
            throw new InvalidOperationException("请先启动网络会话，并停止正在运行的发送任务。");
        await SendPayloadAsync(bytes, CancellationToken.None);
        JobStatus = summary;
    }

    private async Task SendCurrentAsync(CancellationToken ct)
    {
        try { await SendPayloadAsync(SendPayload.Encode(SendText, SendAsHex, AppendCrLf, ChecksumMode), ct); }
        catch (Exception ex) { ReportError(ex); }
    }
    private async Task RunJobAsync(bool queue, CancellationToken ct)
    {
        if (IsSending || _disposed) return;
        IsSending = true;
        try
        {
            if (!int.TryParse(IntervalMs, out var interval) || interval is < 50 or > 86400000) throw new ArgumentException("发送间隔应为 50–86400000 毫秒。");
            var items = (queue ? SendQueue.Where(item => item.Enabled).Select(item => item.Payload) : new[] { SendText }).ToArray();
            if (items.Length == 0 || items.Any(string.IsNullOrEmpty)) throw new ArgumentException("请填写非空发送内容，或启用至少一个队列项目。");
            var payloads = items.Select(text => SendPayload.Encode(text, SendAsHex, AppendCrLf, ChecksumMode)).ToArray();
            var count = 0;
            do
            {
                foreach (var payload in payloads)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!CanSend) throw new InvalidOperationException("连接已断开，发送任务已停止。");
                    await SendPayloadAsync(payload, ct);
                    JobStatus = $"已发送 {++count} 次";
                    await Task.Delay(interval, ct);
                }
            } while (!queue || QueueRepeat);
            JobStatus = $"队列完成，共 {count} 次";
        }
        catch (OperationCanceledException) { JobStatus = "已停止"; }
        catch (Exception ex) { JobStatus = ex.Message; ReportError(ex); }
        finally { IsSending = false; }
    }
    private void StopSending() { RepeatSendCommand.Cancel(); RunQueueCommand.Cancel(); }
    private void NotifyCommands()
    {
        SendCommand.NotifyCanExecuteChanged(); RepeatSendCommand.NotifyCanExecuteChanged(); RunQueueCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanSend)); OnPropertyChanged(nameof(CanStart)); OnPropertyChanged(nameof(StartStopLabel)); OnPropertyChanged(nameof(StartStopGlyph));
        OnPropertyChanged(nameof(LocalEndpoint)); OnPropertyChanged(nameof(Endpoint)); OnPropertyChanged(nameof(Detail));
        OnPropertyChanged(nameof(SendTargetHint));
        OnPropertyChanged(nameof(ServerConnectionAddresses));
    }
    public void RefreshServerAddressHints() => OnPropertyChanged(nameof(ServerConnectionAddresses));

    private void SaveDisplayPreferences() => _saveDisplayPreferences?.Invoke(new NetworkDisplayPreferences
    {
        HexDisplay = _hexDisplay,
        ShowTime = _showTime,
        ShowSent = _showSent,
        AutoScroll = _autoScroll
    });

    private string GetServerConnectionAddresses()
    {
        if (!IsServer) return string.Empty;
        var host = _session.Options.LocalHost;
        var port = _session.Options.LocalPort;
        if (!string.IsNullOrWhiteSpace(_session.BoundLocalEndpoint)
            && IPEndPoint.TryParse(_session.BoundLocalEndpoint, out var bound)) port = bound.Port;
        if (!IPAddress.TryParse(host, out var boundAddress)) return string.Empty;
        if (IPAddress.IsLoopback(boundAddress)) return $"仅本机可访问：{FormatEndpoint(boundAddress, port)}";

        IEnumerable<IPAddress> addresses;
        if (boundAddress.Equals(IPAddress.Any))
        {
            addresses = GetLocalAddresses(AddressFamily.InterNetwork);
        }
        else if (boundAddress.Equals(IPAddress.IPv6Any))
        {
            addresses = GetLocalAddresses(AddressFamily.InterNetworkV6);
        }
        else
        {
            addresses = [boundAddress];
        }

        var endpoints = addresses.Distinct().Select(address => FormatEndpoint(address, port)).ToArray();
        return endpoints.Length == 0 ? "未发现可显示的网卡地址；可复制监听端点并检查网卡状态。" : string.Join("   ·   ", endpoints);
    }

    private static IEnumerable<IPAddress> GetLocalAddresses(AddressFamily family)
    {
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces().Where(item => item.OperationalStatus == OperationalStatus.Up))
        {
            IPAddress[] addresses;
            try { addresses = adapter.GetIPProperties().UnicastAddresses.Select(item => item.Address).ToArray(); }
            catch (NetworkInformationException) { continue; }
            foreach (var address in addresses)
                if (address.AddressFamily == family && !IPAddress.IsLoopback(address)) yield return address;
        }
    }

    private static string FormatEndpoint(IPAddress address, int port) => address.AddressFamily == AddressFamily.InterNetworkV6
        ? $"[{address}]:{port}" : $"{address}:{port}";
    private void ReportError(Exception ex) { LastMessage = ex.Message; _log("网络", ex.Message, TransportEventKind.Error); }
    private void OnMessageReceived(object? sender, TransportMessage message)
    {
        if (_disposed || !ReferenceEquals(sender, _session)) return;
        _receiveQueue.Post(() => message with { Data = message.Data.ToArray() }, message.Data.Length);
    }
    private BoundedDispatcherQueue<TransportMessage> CreateReceiveQueue(ITransportSession session) => new(Application.Current?.Dispatcher,
        message => { if (ReferenceEquals(session, _session)) HandleMessage(message); },
        () => { if (ReferenceEquals(session, _session)) _ = StopForReceiveOverflowAsync(); });
    private async Task StopForReceiveOverflowAsync()
    {
        _receiveError = "接收处理速度不足，当前连接已停止；请降低发送速率。";
        try { await StopAsync(); }
        catch (Exception ex) { _receiveError += " " + ex.Message; }
        State = "连接失败"; LastMessage = _receiveError; NotifyCommands();
        _log(Protocol, LastMessage, TransportEventKind.Error);
    }
    private void HandleMessage(TransportMessage message)
    {
        if (_disposed || message.SessionId != _session.Id) return;
        var nextState = message.State switch
        {
            TransportSessionState.Created => "未启动", TransportSessionState.Starting => "启动中", TransportSessionState.Listening => "监听中",
            TransportSessionState.Connecting => "连接中", TransportSessionState.Connected => "已连接", TransportSessionState.Stopping => "停止中",
            TransportSessionState.Stopped => "已停止", _ => "连接失败"
        };
        if (State != nextState)
        {
            State = nextState;
            NotifyCommands();
        }
        if (message.Kind is TransportEventKind.StateChanged or TransportEventKind.Connected or TransportEventKind.Disconnected || _session.Options.Protocol == TransportProtocol.Udp)
            UpdateNetworkTarget(message);
        UpdatePeerTargets(message);
        if (!CanSend) StopSending();
        if (message.Kind is TransportEventKind.Received or TransportEventKind.Sent)
        {
            var received = message.Kind == TransportEventKind.Received;
            Terminal.Add(message.Timestamp, received, message.Data);
            if (received && message.Data.Length > 0) FrameReceived?.Invoke(this, message.Data.ToArray());
            LastMessage = $"{(received ? "RX" : "TX")} {message.Data.Length} B · {message.RemoteEndPoint}";
            if (received && TreatAsHttp)
            {
                var raw = Encoding.UTF8.GetString(message.Data.Span);
                var split = raw.IndexOf('\n');
                HttpStartLine = split >= 0 ? raw[..split].TrimEnd('\r') : raw;
                HttpHeadersText = split >= 0 ? raw[(split + 1)..] : string.Empty;
            }
            _log(Protocol, LastMessage, message.Kind);
        }
        else if (message.Kind == TransportEventKind.Error)
        {
            LastMessage = message.Text ?? message.Error ?? "未知错误";
            _log(Protocol, LastMessage, message.Kind);
        }
        else if (message.Kind is TransportEventKind.Connected or TransportEventKind.Disconnected)
        {
            LastMessage = $"{(message.Kind == TransportEventKind.Connected ? "对端已连接" : "对端已断开")} · {message.RemoteEndPoint}";
            _log(Protocol, LastMessage, message.Kind);
        }
    }
    private void UpdateNetworkTarget(TransportMessage message)
    {
        var options = _session.Options;
        if (message.State is TransportSessionState.Starting or TransportSessionState.Connecting || _session.State is not (TransportSessionState.Connected or TransportSessionState.Listening))
        {
            _tcpPeers.Clear();
            _probePeer = null;
            NetworkStatus.Stop(_session.State is TransportSessionState.Starting or TransportSessionState.Connecting ? "等待连接" : "探测已停止");
            return;
        }
        if (options.Protocol == TransportProtocol.Tcp)
        {
            if (message.Kind == TransportEventKind.Connected && message.RemoteEndPoint is not null && IPEndPoint.TryParse(message.RemoteEndPoint, out var connected))
            {
                _probePeer = connected;
                _tcpPeers.Add(connected.ToString());
            }
            if (options.Mode == TransportMode.Client)
            {
                if (_probePeer is not null) NetworkStatus.Track(new(_probePeer.Address.ToString(), _probePeer.Port), $"TCP 服务 · {Endpoint}（{_probePeer}）");
                return;
            }
            if (message.Kind == TransportEventKind.Disconnected && message.RemoteEndPoint is not null) _tcpPeers.Remove(message.RemoteEndPoint);
            if (_tcpPeers.Count == 1 && IPEndPoint.TryParse(_tcpPeers.Single(), out var peer))
                NetworkStatus.Track(new(peer.Address.ToString()), $"TCP 客户端 · {peer}（客户端源端口不能用于 TCPing）");
            else NetworkStatus.Stop(_tcpPeers.Count > 1 ? $"{_tcpPeers.Count} 个对端" : "等待对端");
        }
        else if (options.Protocol == TransportProtocol.Mqtt)
            NetworkStatus.Track(new(options.RemoteHost), $"MQTT 代理 · {Endpoint}");
        else if (options.Mode == TransportMode.Client)
            NetworkStatus.Track(new(options.RemoteHost), $"UDP 目标 · {Endpoint}");
        else
        {
            if (message.Kind is TransportEventKind.Received or TransportEventKind.Sent && message.RemoteEndPoint is not null && IPEndPoint.TryParse(message.RemoteEndPoint, out var peer)) _probePeer = peer;
            if (_probePeer is not null) NetworkStatus.Track(new(_probePeer.Address.ToString()), $"UDP 最近对端 · {_probePeer}");
            else NetworkStatus.Stop("等待对端");
            OnPropertyChanged(nameof(SendTargetHint));
        }
    }

    private void UpdatePeerTargets(TransportMessage message)
    {
        if (!SupportsPeerTargeting || string.IsNullOrWhiteSpace(message.RemoteEndPoint)) return;
        var endpoint = message.RemoteEndPoint!;
        var changed = false;
        if (message.Kind is TransportEventKind.Connected or TransportEventKind.Received)
        {
            if (PeerTargets.Count < 512 && PeerTargets.All(peer => peer.Endpoint != endpoint))
            {
                PeerTargets.Add(new NetworkPeerTarget(endpoint, endpoint));
                changed = true;
            }
        }
        else if (message.Kind == TransportEventKind.Disconnected)
        {
            var removed = PeerTargets.FirstOrDefault(peer => peer.Endpoint == endpoint);
            if (removed is not null)
            {
                PeerTargets.Remove(removed);
                changed = true;
            }
            if (SelectedPeerTarget.Endpoint == endpoint) SelectedPeerTarget = NetworkPeerTarget.Broadcast;
        }
        if (changed) OnPropertyChanged(nameof(PeerTargets));
    }

    private Task SendPayloadAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        return SupportsPeerTargeting && !SelectedPeerTarget.IsBroadcast
            ? _session.SendToAsync(payload, SelectedPeerTarget.Endpoint, cancellationToken)
            : SendAsync(payload, cancellationToken);
    }
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAsync(); _receiveQueue.Dispose();
        NetworkStatus.Dispose();
        _session.MessageReceived -= OnMessageReceived;
        await _session.DisposeAsync();
        foreach (var task in new[] { RepeatSendCommand.ExecutionTask, RunQueueCommand.ExecutionTask }.OfType<Task>()) await task;
    }
}

public sealed record NetworkPeerTarget(string Endpoint, string DisplayName, bool IsBroadcast = false)
{
    public static NetworkPeerTarget Broadcast { get; } = new("*", "全部客户端", true);
}
