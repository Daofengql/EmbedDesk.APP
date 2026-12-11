using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Diagnostics;
using EmbedDesk.Infrastructure.SerialRouting;

namespace EmbedDesk.App.ViewModels;

/// <summary>A tab owns its connection, traffic and send jobs for its entire lifetime.</summary>
public sealed class SerialSessionViewModel : ObservableObject, IAsyncDisposable, IProtocolHelperHost
{
    private const int MaxCoalescedFrameBytes = 64 * 1024;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly MemoryStream _frameBuffer = new();
    private ISerialPortChannel? _channel;
    private BoundedDispatcherQueue<(DateTimeOffset Timestamp, byte[] Data, bool IsForward, string? DirectionTag)>? _receiveQueue;
    private SerialRouteTapDescriptor? _tapDescriptor;
    private int _bridgeDirectionFilter;
    private BridgeMonitorInjectionTarget _bridgeInjectionTarget = BridgeMonitorInjectionTarget.ReadOnly;
    private long _bridgeForwardBytes;
    private long _bridgeReverseBytes;
    private DispatcherTimer? _frameTimer;
    private DateTimeOffset _frameTimestamp;
    private CancellationTokenSource? _connecting, _jobCancellation;
    private TaskCompletionSource? _connectionCompletion;
    private Task _jobTask = Task.CompletedTask;
    private Task? _closeTask;
    private SerialPortRowViewModel? _selectedSerialPort;
    private SerialPortRowViewModel? _accessDeniedPort;
    private SerialPinState _pinState;
    private SerialLineEnding _lineEnding;
    private PayloadChecksumMode _checksumMode = PayloadChecksumMode.None;
    private bool _busy, _disposed, _shellMode, _serialLoopEnabled, _serialSending;
    private bool _sendHex, _queueRepeat, _supportsPinStatus, _supportsBreak;
    private int _frameTimeoutMs;
    private string _customTitle = "", _textEncoding = SerialEncodingCatalog.Default, _controlError = "";
    private string _sendText = "", _interval = "1000", _jobStatus = "未运行", _status = "未连接";

    public SerialSessionViewModel(MainWindowViewModel owner, int number)
    {
        Owner = owner;
        Number = number;
        OpenSelectedSerialCommand = new AsyncRelayCommand(OpenAsync, () => CanConfigure && SelectedSerialPort is { IsAvailable: true });
        ForceOpenSerialCommand = new AsyncRelayCommand(token => ConnectAsync(true, token), () => CanForceOpenSerial);
        CloseSelectedSerialCommand = new AsyncRelayCommand(() => CloseAsync(), () => IsOpen && !IsBusy);
        SendSelectedSerialCommand = new AsyncRelayCommand(SendCurrentAsync, () => CanDirectSend && !string.IsNullOrWhiteSpace(SerialSendText));
        SendBreakCommand = new AsyncRelayCommand(SendBreakSignalAsync, () => IsOpen && !IsBusy && SupportsBreak);
        AddQueueItemCommand = new RelayCommand(() => SerialSendQueue.Add(new SerialSendQueueItem { Payload = SerialSendText }));
        RemoveQueueItemCommand = new RelayCommand(() => { if (SelectedQueueItem is not null) SerialSendQueue.Remove(SelectedQueueItem); });
        RunQueueCommand = new AsyncRelayCommand(RunQueueAsync, () => CanDirectSend);
        StopSerialJobCommand = new RelayCommand(StopJob);
        ToggleBridgeRouteCommand = new AsyncRelayCommand(ToggleBridgeRouteAsync, () => IsBridgeMonitor && BridgeMonitorRouteId is not null);
        Owner.SerialRouter.StateChanged += OnRouterStateChanged;
        Terminal.PropertyChanged += OnTerminalCountersChanged;
    }

    public string AutomationId { get; } = Guid.NewGuid().ToString("N");
    public MainWindowViewModel Owner { get; }
    public int Number { get; }
    public bool IsDisposed => _disposed;
    public string CustomTitle
    {
        get => _customTitle;
        set
        {
            if (!SetProperty(ref _customTitle, value?.Trim() ?? "")) return;
            OnPropertyChanged(nameof(Title)); OnPropertyChanged(nameof(Detail));
        }
    }
    public string Title => string.IsNullOrEmpty(CustomTitle)
        ? (IsBridgeMonitor && !string.IsNullOrWhiteSpace(BridgeRouteName) ? $"监控·{BridgeRouteName}" : SelectedSerialPort?.PortName ?? $"串口 {Number}")
        : CustomTitle;
    public string Detail => IsBridgeMonitor
        ? $"{Title} · {Status}\n{BridgeRouteSummary} · {BridgeRouteStateLabel}\n双击标签名称可重命名"
        : $"{Title} · {Status}\n{SelectedSerialPort?.SelectionLabel ?? "未选择串口"}\n双击标签名称可重命名";
    public bool IsBridgeMonitor => SelectedSerialPort?.PortName is { } p && SerialRouterEngine.IsTapPort(p);
    public string? BridgeMonitorRouteId => IsBridgeMonitor ? SelectedSerialPort!.PortName[SerialRouterEngine.TapPortPrefix.Length..] : null;
    public string BridgeRouteName => _tapDescriptor?.RouteName ?? string.Empty;
    public string BridgeSideALabel => _tapDescriptor?.SideALabel ?? "A 端";
    public string BridgeSideBLabel => _tapDescriptor?.SideBLabel ?? "B 端";
    public string BridgeRouteSummary => _tapDescriptor is null ? "未关联路由" : $"{_tapDescriptor.SideALabel} ↔ {_tapDescriptor.SideBLabel}";
    public bool BridgeRouteIsRunning => _tapDescriptor?.IsRunning == true;
    public string BridgeRouteStateLabel => BridgeRouteIsRunning ? "运行中" : "已停止";
    public string BridgeRouteActionText => BridgeRouteIsRunning ? "■ 停止桥接" : "▶ 启动桥接";
    public bool BridgeCanInjectSideA => _tapDescriptor?.SideAWritable == true;
    public bool BridgeCanInjectSideB => _tapDescriptor?.SideBWritable == true;
    public string InjectSideAText => $"注入 {BridgeSideALabel}";
    public string InjectSideBText => $"注入 {BridgeSideBLabel}";
    public string FilterForwardTooltip => $"仅显示 {BridgeSideALabel} → {BridgeSideBLabel}";
    public string FilterReverseTooltip => $"仅显示 {BridgeSideBLabel} → {BridgeSideALabel}";
    public long BridgeForwardBytes { get => _bridgeForwardBytes; private set => SetProperty(ref _bridgeForwardBytes, value); }
    public long BridgeReverseBytes { get => _bridgeReverseBytes; private set => SetProperty(ref _bridgeReverseBytes, value); }
    public int BridgeMonitorDirectionFilter
    {
        get => _bridgeDirectionFilter;
        set
        {
            var clamped = Math.Clamp(value, 0, 2);
            if (!SetProperty(ref _bridgeDirectionFilter, clamped)) return;
            OnPropertyChanged(nameof(IsFilterAll));
            OnPropertyChanged(nameof(IsFilterForwardOnly));
            OnPropertyChanged(nameof(IsFilterReverseOnly));
        }
    }
    public bool IsFilterAll { get => BridgeMonitorDirectionFilter == 0; set { if (value) BridgeMonitorDirectionFilter = 0; } }
    public bool IsFilterForwardOnly { get => BridgeMonitorDirectionFilter == 1; set { if (value) BridgeMonitorDirectionFilter = 1; } }
    public bool IsFilterReverseOnly { get => BridgeMonitorDirectionFilter == 2; set { if (value) BridgeMonitorDirectionFilter = 2; } }
    public BridgeMonitorInjectionTarget BridgeInjectionTarget
    {
        get => _bridgeInjectionTarget;
        set
        {
            if (!SetProperty(ref _bridgeInjectionTarget, value)) return;
            if (_channel is SerialRouteMonitorChannel mon) mon.InjectionTarget = value;
            OnPropertyChanged(nameof(IsInjectReadOnly));
            OnPropertyChanged(nameof(IsInjectToSideA));
            OnPropertyChanged(nameof(IsInjectToSideB));
            OnPropertyChanged(nameof(CanDirectSend));
            NotifyState();
        }
    }
    public bool IsInjectReadOnly { get => BridgeInjectionTarget == BridgeMonitorInjectionTarget.ReadOnly; set { if (value) BridgeInjectionTarget = BridgeMonitorInjectionTarget.ReadOnly; } }
    public bool IsInjectToSideA { get => BridgeInjectionTarget == BridgeMonitorInjectionTarget.ToSideA; set { if (value) BridgeInjectionTarget = BridgeMonitorInjectionTarget.ToSideA; } }
    public bool IsInjectToSideB { get => BridgeInjectionTarget == BridgeMonitorInjectionTarget.ToSideB; set { if (value) BridgeInjectionTarget = BridgeMonitorInjectionTarget.ToSideB; } }
    public bool CanDirectSend => IsOpen && !IsBusy && !_serialSending && (!IsBridgeMonitor || BridgeInjectionTarget != BridgeMonitorInjectionTarget.ReadOnly);
    public IAsyncRelayCommand ToggleBridgeRouteCommand { get; }
    public ObservableCollection<SerialPortRowViewModel> SerialPorts { get; } = [];
    public TerminalBufferViewModel Terminal { get; } = new();
    public ObservableCollection<SerialSendQueueItem> SerialSendQueue { get; } = [];
    public SerialSendQueueItem? SelectedQueueItem { get; set; }
    public bool IsOpen => SelectedSerialPort?.IsOpen == true;
    public bool IsBusy { get => _busy; private set { if (SetProperty(ref _busy, value)) NotifyState(); } }
    public bool CanConfigure => !_disposed && !IsOpen && !IsBusy;
    public bool CanForceOpenSerial => CanConfigure && SelectedSerialPort is { IsAvailable: true } port
        && ReferenceEquals(port, _accessDeniedPort) && Owner.CanRecoverSerialPort(port);
    public string Status { get => _status; private set { if (SetProperty(ref _status, value)) { OnPropertyChanged(nameof(Detail)); OnPropertyChanged(nameof(StatusLabel)); OnPropertyChanged(nameof(ConnectionError)); } } }
    public string StatusLabel => Status.StartsWith("连接失败", StringComparison.Ordinal) ? "连接失败" : Status.StartsWith("连接中断", StringComparison.Ordinal) ? "连接中断" : Status;
    public string ConnectionError => StatusLabel is "连接失败" or "连接中断" ? Status : _controlError;
    public string SerialJobStatus { get => _jobStatus; private set => SetProperty(ref _jobStatus, value); }
    public string SerialSendText { get => _sendText; set { if (SetProperty(ref _sendText, value)) { SendSelectedSerialCommand.NotifyCanExecuteChanged(); OnPropertyChanged(nameof(ChecksumPreview)); } } }
    public bool SerialSendAsHex { get => _sendHex; set { if (SetProperty(ref _sendHex, value)) OnPropertyChanged(nameof(ChecksumPreview)); } }
    public PayloadChecksumMode ChecksumMode { get => _checksumMode; set { if (SetProperty(ref _checksumMode, value)) OnPropertyChanged(nameof(ChecksumPreview)); } }
    public IReadOnlyList<PayloadChecksumMode> ChecksumOptions => PayloadChecksumCodec.AllModes;
    public string ChecksumPreview => SendPayload.TryPreviewChecksum(SerialSendText, SerialSendAsHex, SerialLineEnding, SerialTextEncoding, ChecksumMode);
    public string SerialTextEncoding
    {
        get => _textEncoding;
        set { if (SetProperty(ref _textEncoding, SerialEncodingCatalog.Normalize(value))) OnPropertyChanged(nameof(ChecksumPreview)); }
    }
    public SerialLineEnding SerialLineEnding
    {
        get => _lineEnding;
        set
        {
            if (!SetProperty(ref _lineEnding, value)) return;
            OnPropertyChanged(nameof(SerialAppendCrLf));
            OnPropertyChanged(nameof(ChecksumPreview));
        }
    }
    public bool SerialAppendCrLf
    {
        get => _lineEnding == SerialLineEnding.CrLf;
        set => SerialLineEnding = value ? SerialLineEnding.CrLf : SerialLineEnding.None;
    }
    public int FrameTimeoutMs
    {
        get => _frameTimeoutMs;
        set
        {
            var clamped = Math.Clamp(value, 0, 1000);
            if (!SetProperty(ref _frameTimeoutMs, clamped)) return;
            if (clamped == 0) FlushFrameBuffer();
        }
    }
    public bool LiveDtrEnable
    {
        get => SelectedSerialPort?.DtrEnable ?? false;
        set
        {
            if (SelectedSerialPort is not { } port || port.DtrEnable == value) return;
            var previous = port.DtrEnable;
            port.DtrEnable = value;
            OnPropertyChanged();
            if (IsOpen) _ = ApplyControlLinesAsync(port, value, port.RtsEnable, previous, port.RtsEnable);
        }
    }
    public bool LiveRtsEnable
    {
        get => SelectedSerialPort?.RtsEnable ?? false;
        set
        {
            if (SelectedSerialPort is not { } port || port.RtsEnable == value) return;
            var previous = port.RtsEnable;
            port.RtsEnable = value;
            OnPropertyChanged();
            if (IsOpen) _ = ApplyControlLinesAsync(port, port.DtrEnable, value, port.DtrEnable, previous);
        }
    }
    public bool CanToggleDtr => SelectedSerialPort is not null && !IsBusy && (!IsOpen || _channel is ISerialPortControl);
    public bool CanToggleRts => SelectedSerialPort is { } port && !IsBusy
        && port.Handshake is not (System.IO.Ports.Handshake.RequestToSend or System.IO.Ports.Handshake.RequestToSendXOnXOff)
        && (!IsOpen || _channel is ISerialPortControl);
    public bool CtsHolding => _pinState.CtsHolding;
    public bool DsrHolding => _pinState.DsrHolding;
    public bool CarrierDetect => _pinState.CarrierDetect;
    public bool SupportsPinStatus { get => _supportsPinStatus; private set => SetProperty(ref _supportsPinStatus, value); }
    public bool SupportsBreak { get => _supportsBreak; private set => SetProperty(ref _supportsBreak, value); }
    public string SerialIntervalMs { get => _interval; set => SetProperty(ref _interval, value); }
    public bool QueueRepeat { get => _queueRepeat; set => SetProperty(ref _queueRepeat, value); }
    public bool ShellMode
    {
        get => _shellMode;
        set
        {
            if (!SetProperty(ref _shellMode, value)) return;
            if (value) FlushFrameBuffer();
            OnPropertyChanged(nameof(NormalMode));
            StopJob();
        }
    }
    public bool NormalMode { get => !ShellMode; set { if (value) ShellMode = false; } }
    public bool SerialLoopEnabled
    {
        get => _serialLoopEnabled;
        set
        {
            if (!SetProperty(ref _serialLoopEnabled, value)) return;
            if (!value) { _jobCancellation?.Cancel(); return; }
            if (!IsOpen || IsBusy || _serialSending || string.IsNullOrWhiteSpace(SerialSendText))
            {
                SetProperty(ref _serialLoopEnabled, false);
                SerialJobStatus = "请先连接串口、填写内容并停止其他发送任务";
                return;
            }
            _jobTask = RunJobAsync(loop: true, CancellationToken.None);
        }
    }

    public SerialPortRowViewModel? SelectedSerialPort
    {
        get => _selectedSerialPort;
        set
        {
            if (!CanConfigure || ReferenceEquals(value, _selectedSerialPort)) return;
            if (_selectedSerialPort is not null) _selectedSerialPort.PropertyChanged -= PortChanged;
            SetProperty(ref _selectedSerialPort, value);
            _accessDeniedPort = null;
            if (value is not null) value.PropertyChanged += PortChanged;
            _controlError = "";
            OnPropertyChanged(nameof(ConnectionError));
            Status = "未连接";
            RefreshBridgeMonitorMetadata();
            OnPropertyChanged(nameof(Title)); OnPropertyChanged(nameof(Detail)); NotifyState();
        }
    }

    public IAsyncRelayCommand OpenSelectedSerialCommand { get; }
    public IAsyncRelayCommand ForceOpenSerialCommand { get; }
    public IAsyncRelayCommand CloseSelectedSerialCommand { get; }
    public IAsyncRelayCommand SendSelectedSerialCommand { get; }
    public IAsyncRelayCommand SendBreakCommand { get; }
    public IRelayCommand AddQueueItemCommand { get; }
    public IRelayCommand RemoveQueueItemCommand { get; }
    public IAsyncRelayCommand RunQueueCommand { get; }
    public IRelayCommand StopSerialJobCommand { get; }

    internal void RefreshPorts(IReadOnlyCollection<SerialPortRowViewModel> available)
    {
        foreach (var row in SerialPorts.ToArray())
        {
            row.IsAvailable = available.Any(p => string.Equals(p.PortName, row.PortName, StringComparison.OrdinalIgnoreCase));
            row.IsShared = available.FirstOrDefault(p => string.Equals(p.PortName, row.PortName, StringComparison.OrdinalIgnoreCase))?.IsShared == true;
            if (!row.IsAvailable && row != SelectedSerialPort) SerialPorts.Remove(row);
        }
        foreach (var port in available)
            if (!SerialPorts.Any(p => string.Equals(p.PortName, port.PortName, StringComparison.OrdinalIgnoreCase)))
                SerialPorts.Add(Owner.CreateSerialPortRow(new SerialPortDescriptor(port.PortName, port.DisplayName, port.Description, port.Manufacturer), port.IsRemote));
            else if (SerialPorts.FirstOrDefault(p => string.Equals(p.PortName, port.PortName, StringComparison.OrdinalIgnoreCase)) is { } existing)
                existing.UpdateDescriptorMetadata(port.DisplayName, port.Description);
        if (SelectedSerialPort is null) SelectedSerialPort = SerialPorts.FirstOrDefault();
        if (SelectedSerialPort is { IsAvailable: false } && (IsOpen || IsBusy)) _ = CloseAsync("设备已离线");
        RefreshBridgeMonitorMetadata();
        NotifyState();
    }

    private Task OpenAsync(CancellationToken token) => ConnectAsync(false, token);

    private async Task ConnectAsync(bool recoverAccess, CancellationToken token)
    {
        if (!CanConfigure || SelectedSerialPort is not { IsAvailable: true } port) return;
        if (recoverAccess && !CanForceOpenSerial) return;
        if (!Owner.TryAcquireSerialPort(this, port, out var error)) { Status = error; return; }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        _connecting = cancellation;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _connectionCompletion = completion;
        IsBusy = true; Status = "连接中";
        try
        {
            if (recoverAccess)
            {
                Status = "正在检查串口占用";
                using (var attempt = await Owner.SerialPortAccessRecovery.InspectAsync(port.PortName, cancellation.Token))
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (attempt.Owners.Count == 0)
                        throw new IOException("未找到可释放的外部占用。占用可能已结束，或来自受保护程序、驱动及访问限制，请先尝试普通连接。");
                    if (!Owner.CanRecoverSerialPort(port)) throw new IOException("串口已在本应用使用或共享，请先正常关闭会话或取消共享。");
                    Status = "等待确认强制释放";
                    var prompt = new SerialPortRecoveryWindow(port.PortName, attempt.Owners)
                    {
                        Owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(window => ReferenceEquals(window.DataContext, Owner))
                    };
                    using var registration = cancellation.Token.Register(() => prompt.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (prompt.IsVisible) prompt.Close();
                    })));
                    if (prompt.ShowDialog() != true)
                    {
                        Status = "连接失败：已取消强制释放，尚未重新连接。";
                        return;
                    }
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (!Owner.CanRecoverSerialPort(port)) throw new IOException("串口占用状态已变化，请重新检查。");
                    Status = "正在强制释放占用";
                    var result = await attempt.ReleaseAsync(cancellation.Token);
                    Owner.AddSerialLog($"{port.PortName} 强制释放操作已结束，释放 {result.ReleasedHandles} 个外部句柄", TransportEventKind.Info);
                    if (result.Errors.Count != 0) throw new IOException("强制释放未全部完成：" + string.Join("；", result.Errors));
                } // Close our inspection duplicates before retrying the exclusive serial open.
                Status = "正在重新连接";
            }
            _accessDeniedPort = null;
            _controlError = "";
            OnPropertyChanged(nameof(ConnectionError));
            var channel = Owner.CreateSerialChannel(port);
            _channel = channel;
            _receiveQueue = new(Application.Current?.Dispatcher,
                item => HandleReceivedChunk(channel, item.Timestamp, item.Data, item.IsForward, item.DirectionTag),
                () => { if (ReferenceEquals(channel, _channel)) _ = CloseAsync("连接中断：接收处理速度不足，请降低发送速率。"); });
            if (channel is SerialRouteMonitorChannel mon)
            {
                mon.InjectionTarget = BridgeInjectionTarget;
                mon.TapFrameReceived += OnMonitorTapReceived;
            }
            else
            {
                channel.DataReceived += OnDataReceived;
            }
            if (channel is ISerialPortFaultNotifier notifier) notifier.Faulted += OnChannelFaulted;
            if (channel is ISerialPortPinStatus pinStatus) pinStatus.PinStateChanged += OnPinStateChanged;
            await Task.Run(() => channel.OpenAsync(cancellation.Token), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            port.IsOpen = true; Status = "已连接";
            if (channel is ISerialPortPinStatus openedPinStatus)
            {
                SupportsPinStatus = true;
                SupportsBreak = true;
                _pinState = openedPinStatus.PinState;
            }
            else
            {
                SupportsPinStatus = false;
                SupportsBreak = false;
                _pinState = default;
            }
            NotifyPinState();
            NotifyState();
            Owner.AddSerialLog($"已打开 {port.PortName} @ {port.EffectiveBaudRate}", TransportEventKind.Connected);
        }
        catch (Exception ex)
        {
            await ReleaseChannelAsync();
            if (IsAccessDenied(ex) && Owner.CanRecoverSerialPort(port)) _accessDeniedPort = port;
            Status = ex is OperationCanceledException ? "已断开" : "连接失败：" + ex.Message;
            if (ex is not OperationCanceledException) Owner.AddSerialLog($"{port.PortName} 打开失败: {ex.Message}", TransportEventKind.Error);
        }
        finally
        {
            if (_channel is null) Owner.ReleaseSerialPort(this);
            _connecting = null; IsBusy = false;
            _connectionCompletion = null; completion.TrySetResult();
        }
    }

    private static bool IsAccessDenied(Exception error) => error is UnauthorizedAccessException
        || error is Win32Exception { NativeErrorCode: 5 or 32 }
        || error is IOException && (error.HResult & 0xFFFF) is 5 or 32;

    public Task CloseAsync(string status = "已断开")
    {
        if (_closeTask is { IsCompleted: false }) return _closeTask;
        return _closeTask = CloseCoreAsync(status);
    }

    private async Task CloseCoreAsync(string status)
    {
        _connecting?.Cancel();
        StopJob();
        IsBusy = true;
        if (_connectionCompletion is { } connection) await connection.Task;
        IsBusy = true;
        try { await _jobTask; }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Owner.AddSerialLog($"{Title} 发送任务已结束: {ex.Message}", TransportEventKind.Error); }
        if (RunQueueCommand.ExecutionTask is { IsCompleted: false } queue) await queue;
        await _sendGate.WaitAsync();
        try { await ReleaseChannelAsync(); Status = status; }
        finally { _sendGate.Release(); IsBusy = false; }
    }

    private async Task ReleaseChannelAsync()
    {
        var channel = _channel; _channel = null;
        _receiveQueue?.Dispose(); _receiveQueue = null;
        FlushFrameBuffer();
        try
        {
            if (channel is not null)
            {
                if (channel is SerialRouteMonitorChannel mon) mon.TapFrameReceived -= OnMonitorTapReceived;
                channel.DataReceived -= OnDataReceived;
                if (channel is ISerialPortFaultNotifier notifier) notifier.Faulted -= OnChannelFaulted;
                if (channel is ISerialPortPinStatus pinStatus) pinStatus.PinStateChanged -= OnPinStateChanged;
                await Task.Run(async () => await channel.DisposeAsync());
            }
        }
        catch (Exception ex) { Owner.AddSerialLog($"{Title} 关闭失败: {ex.Message}", TransportEventKind.Error); }
        finally
        {
            _pinState = default;
            SupportsPinStatus = false;
            SupportsBreak = false;
            NotifyPinState();
            if (SelectedSerialPort is not null) SelectedSerialPort.IsOpen = false;
            Owner.ReleaseSerialPort(this);
            NotifyState();
        }
    }

    private void HandleReceivedChunk(ISerialPortChannel channel, DateTimeOffset timestamp, byte[] data, bool isForward, string? directionTag)
    {
        if (_disposed || !ReferenceEquals(channel, _channel) || data.Length == 0) return;
        if (directionTag is not null)
        {
            FlushFrameBuffer();
            if (isForward) BridgeForwardBytes += data.Length;
            else BridgeReverseBytes += data.Length;
            Terminal.Add(timestamp, isReceived: !isForward, data, directionLabel: directionTag, monitorFlowTag: isForward ? (byte)1 : (byte)2);
            FrameReceived?.Invoke(this, data);
            return;
        }
        if (FrameTimeoutMs <= 0 || ShellMode)
        {
            FlushFrameBuffer();
            Terminal.Add(timestamp, true, data);
            FrameReceived?.Invoke(this, data);
            return;
        }
        if (_frameBuffer.Length == 0) _frameTimestamp = timestamp;
        if (_frameBuffer.Length + data.Length > MaxCoalescedFrameBytes)
        {
            FlushFrameBuffer();
            _frameTimestamp = timestamp;
        }
        _frameBuffer.Write(data, 0, data.Length);
        if (_frameBuffer.Length >= MaxCoalescedFrameBytes) FlushFrameBuffer();
        else RestartFrameTimer();
    }

    private void RestartFrameTimer()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            FlushFrameBuffer();
            return;
        }
        if (_frameTimer is null)
        {
            _frameTimer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher);
            _frameTimer.Tick += (_, _) => FlushFrameBuffer();
        }
        _frameTimer.Stop();
        _frameTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, FrameTimeoutMs));
        _frameTimer.Start();
    }

    private void FlushFrameBuffer()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(new Action(FlushFrameBuffer));
            return;
        }
        _frameTimer?.Stop();
        if (_frameBuffer.Length == 0) return;
        var payload = _frameBuffer.ToArray();
        _frameBuffer.SetLength(0);
        if (!_disposed)
        {
            Terminal.Add(_frameTimestamp, true, payload);
            FrameReceived?.Invoke(this, payload);
        }
    }

    private void OnDataReceived(object? sender, ReadOnlyMemory<byte> data)
    {
        if (_disposed || !ReferenceEquals(sender, _channel)) return;
        var queue = _receiveQueue;
        var timestamp = DateTimeOffset.Now;
        queue?.Post(() => (timestamp, data.ToArray(), false, (string?)null), data.Length);
    }

    private void OnMonitorTapReceived(object? sender, SerialRouteTapFrame frame)
    {
        if (_disposed || !ReferenceEquals(sender, _channel)) return;
        var queue = _receiveQueue;
        queue?.Post(() => (frame.Timestamp, frame.Data, frame.IsForwardDirection, frame.DirectionTag), frame.Data.Length);
    }
    private void OnPinStateChanged(object? sender, SerialPinState state)
    {
        void Handle()
        {
            if (_disposed || !ReferenceEquals(sender, _channel)) return;
            _pinState = state;
            NotifyPinState();
        }
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) Handle(); else dispatcher.BeginInvoke(new Action(Handle));
    }
    private void OnChannelFaulted(object? sender, string error)
    {
        void Handle() { if (!_disposed && ReferenceEquals(sender, _channel)) { Owner.AddSerialLog(error, TransportEventKind.Error); _ = CloseAsync("连接中断：" + error); } }
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) Handle(); else dispatcher.BeginInvoke(new Action(Handle));
    }

    private async Task SendBytesAsync(byte[] bytes, CancellationToken token)
    {
        var channel = _channel ?? throw new InvalidOperationException("串口未连接");
        await _sendGate.WaitAsync(token);
        try
        {
            if (_disposed || IsBusy || !ReferenceEquals(channel, _channel)) throw new OperationCanceledException();
            await Task.Run(() => channel.SendAsync(bytes, token), token);
            if (channel is SerialRouteMonitorChannel mon)
            {
                var toSideA = mon.InjectionTarget == BridgeMonitorInjectionTarget.ToSideA;
                var label = toSideA ? $"注入→{BridgeSideALabel}" : $"注入→{BridgeSideBLabel}";
                var flowTag = toSideA ? (byte)2 : (byte)1;
                if (toSideA) BridgeReverseBytes += bytes.Length;
                else BridgeForwardBytes += bytes.Length;
                Terminal.Add(DateTimeOffset.Now, isReceived: toSideA, bytes, directionLabel: label, monitorFlowTag: flowTag);
            }
            else
            {
                Terminal.Add(DateTimeOffset.Now, false, bytes);
            }
        }
        finally { _sendGate.Release(); }
    }

    internal async Task OpenForAutomationAsync(SerialPortSettings settings, CancellationToken token)
    {
        if (IsOpen) throw new InvalidOperationException("串口会话已经打开。");
        RefreshPorts(Owner.SerialPorts.ToArray());
        var port = SerialPorts.FirstOrDefault(item => string.Equals(item.PortName, settings.PortName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"串口 {settings.PortName} 不存在或已离线。");
        if (!port.IsAvailable) throw new InvalidOperationException($"串口 {settings.PortName} 当前离线。");
        SelectedSerialPort = port;
        port.CustomBaudRate = 0;
        port.BaudRate = settings.BaudRate;
        port.DataBits = settings.DataBits;
        port.Parity = settings.Parity;
        port.StopBits = settings.StopBits;
        port.Handshake = settings.Handshake;
        await ConnectAsync(false, token);
        if (!IsOpen) throw new InvalidOperationException(Status.Contains("其他标签", StringComparison.Ordinal) ? "PORT_BUSY: " + Status : Status);
    }

    internal async Task WriteAutomationAsync(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        if (!IsOpen) throw new InvalidOperationException("串口会话尚未连接。");
        await SendBytesAsync(data.ToArray(), token);
    }

    internal async Task SetControlLinesAutomationAsync(bool dtr, bool rts, CancellationToken token)
    {
        var channel = _channel ?? throw new InvalidOperationException("串口会话尚未连接。");
        if (channel is not ISerialPortControl control) throw new NotSupportedException("当前串口通道不支持 DTR/RTS 控制。");
        await control.SetControlLinesAsync(dtr, rts, token);
        if (SelectedSerialPort is { } port)
        {
            port.DtrEnable = dtr;
            port.RtsEnable = rts;
            OnPropertyChanged(nameof(LiveDtrEnable));
            OnPropertyChanged(nameof(LiveRtsEnable));
        }
    }

    private async Task ApplyControlLinesAsync(SerialPortRowViewModel port, bool dtr, bool rts, bool previousDtr, bool previousRts)
    {
        var channel = _channel;
        if (!IsOpen || channel is not ISerialPortControl control) return;
        _controlError = "";
        OnPropertyChanged(nameof(ConnectionError));
        try
        {
            await control.SetControlLinesAsync(dtr, rts, CancellationToken.None);
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(SelectedSerialPort, port))
            {
                port.DtrEnable = previousDtr;
                port.RtsEnable = previousRts;
                OnPropertyChanged(nameof(LiveDtrEnable));
                OnPropertyChanged(nameof(LiveRtsEnable));
            }
            _controlError = $"控制线设置失败：{ex.Message}";
            OnPropertyChanged(nameof(ConnectionError));
            Owner.AddSerialLog($"{Title} 控制线设置失败: {ex.Message}", TransportEventKind.Error);
        }
    }

    private async Task SendBreakSignalAsync(CancellationToken token)
    {
        var channel = _channel;
        if (!IsOpen || IsBusy || channel is not ISerialPortPinStatus pinStatus) return;
        _controlError = "";
        OnPropertyChanged(nameof(ConnectionError));
        try
        {
            await Task.Run(() => pinStatus.SendBreakAsync(250, token), token);
            Owner.AddSerialLog($"{Title} 已发送 Break 信号", TransportEventKind.Info);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _controlError = $"Break 发送失败：{ex.Message}";
            OnPropertyChanged(nameof(ConnectionError));
            Owner.AddSerialLog($"{Title} Break 发送失败: {ex.Message}", TransportEventKind.Error);
        }
    }

    public event EventHandler<byte[]>? FrameReceived;
    bool IProtocolHelperHost.IsNetworkDefault => false;
    bool IProtocolHelperHost.CanDirectSend => CanDirectSend;

    void IProtocolHelperHost.FillSendBuffer(string text, bool asHex, bool appendCrLf, bool clearChecksum)
    {
        SerialSendAsHex = asHex;
        SerialLineEnding = appendCrLf ? SerialLineEnding.CrLf : SerialLineEnding.None;
        if (clearChecksum) ChecksumMode = PayloadChecksumMode.None;
        SerialSendText = text;
    }

    void IProtocolHelperHost.EnqueuePayload(string text)
    {
        if (!string.IsNullOrWhiteSpace(text))
            SerialSendQueue.Add(new SerialSendQueueItem { Payload = text });
    }

    async Task IProtocolHelperHost.DirectSendRawAsync(byte[] bytes, string summary)
    {
        if (!IsOpen || IsBusy || _serialSending)
            throw new InvalidOperationException("请先连接串口，并停止正在运行的循环或队列发送。");
        await SendBytesAsync(bytes, CancellationToken.None);
        SerialJobStatus = summary;
    }

    internal SerialPortRowViewModel? FindPort(string portName) => SerialPorts.FirstOrDefault(item => string.Equals(item.PortName, portName, StringComparison.OrdinalIgnoreCase));
    private async Task SendCurrentAsync(CancellationToken token)
    {
        if (!CanDirectSend || string.IsNullOrEmpty(SerialSendText)) return;
        try { await SendBytesAsync(SendPayload.Encode(SerialSendText, SerialSendAsHex, SerialLineEnding, SerialTextEncoding, ChecksumMode), token); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ReportSendFailure(ex); }
    }

    public async Task SendShellInputAsync(string text)
    {
        if (!IsOpen || _serialSending) return;
        try { await SendBytesAsync(Encoding.UTF8.GetBytes(text), CancellationToken.None); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ReportSendFailure(ex); }
    }

    private Task RunQueueAsync(CancellationToken token)
    {
        if (!CanDirectSend) return Task.CompletedTask;
        return _jobTask = RunJobAsync(loop: false, token);
    }

    public Task ReplayRecordingAsync(IReadOnlyList<TrafficRecord> records, double speed, CancellationToken token)
    {
        if (!IsOpen || IsBusy || _serialSending || SendSelectedSerialCommand.IsRunning)
            throw new InvalidOperationException("请先连接串口，并停止循环、队列及其他发送任务。");
        return _jobTask = ReplayCoreAsync(records, speed, token);
    }

    private async Task ReplayCoreAsync(IReadOnlyList<TrafficRecord> records, double speed, CancellationToken token)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        _jobCancellation = cancellation; _serialSending = true; NotifyState();
        SerialJobStatus = "录制 TX 回放中";
        try
        {
            await TrafficRecordingFile.ReplayAsync(records, speed, async (record, ct) =>
            {
                if (record.IsReceived) return;
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is not null && !dispatcher.CheckAccess())
                    await dispatcher.InvokeAsync(() => SendBytesAsync(record.Data, ct)).Task.Unwrap();
                else await SendBytesAsync(record.Data, ct);
            }, cancellation.Token);
            SerialJobStatus = "录制 TX 回放完成";
        }
        catch (OperationCanceledException) { SerialJobStatus = "回放已停止"; throw; }
        catch (Exception ex) { ReportSendFailure(ex); throw; }
        finally { _jobCancellation = null; _serialSending = false; NotifyState(); }
    }

    private async Task RunJobAsync(bool loop, CancellationToken token)
    {
        var items = SerialSendQueue.Where(i => i.Enabled && !string.IsNullOrWhiteSpace(i.Payload)).Select(i => i.Payload).ToArray();
        if (!loop && items.Length == 0) { SerialJobStatus = "队列为空"; return; }
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        _jobCancellation = cancellation;
        _serialSending = true; NotifyState();
        try
        {
            do
            {
                var payloads = loop ? new[] { SerialSendText } : items;
                for (var index = 0; index < payloads.Length; index++)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    SerialJobStatus = loop ? "循环发送中" : $"队列发送 {index + 1}/{items.Length}";
                    await SendBytesAsync(SendPayload.Encode(payloads[index], SerialSendAsHex, SerialLineEnding, SerialTextEncoding, ChecksumMode), cancellation.Token);
                    await Task.Delay(Math.Max(50, int.TryParse(SerialIntervalMs, out var ms) ? ms : 1000), cancellation.Token);
                }
            } while (loop || QueueRepeat);
            SerialJobStatus = "队列已完成";
        }
        catch (OperationCanceledException) { SerialJobStatus = "已停止"; }
        catch (Exception ex) { ReportSendFailure(ex); }
        finally
        {
            _jobCancellation = null; _serialSending = false;
            SetProperty(ref _serialLoopEnabled, false, nameof(SerialLoopEnabled)); NotifyState();
        }
    }

    private void StopJob()
    {
        SetProperty(ref _serialLoopEnabled, false, nameof(SerialLoopEnabled));
        _jobCancellation?.Cancel(); RunQueueCommand.Cancel();
    }
    private void ReportSendFailure(Exception ex)
    {
        SerialJobStatus = $"发送失败: {ex.Message}";
        Owner.AddSerialLog($"{Title} {SerialJobStatus}", TransportEventKind.Error);
    }
    private void PortChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SerialPortRowViewModel.IsOpen) or nameof(SerialPortRowViewModel.IsAvailable) or nameof(SerialPortRowViewModel.IsShared)) NotifyState();
        if (e.PropertyName is nameof(SerialPortRowViewModel.DtrEnable)) OnPropertyChanged(nameof(LiveDtrEnable));
        if (e.PropertyName is nameof(SerialPortRowViewModel.RtsEnable)) OnPropertyChanged(nameof(LiveRtsEnable));
        if (e.PropertyName is nameof(SerialPortRowViewModel.Handshake)) OnPropertyChanged(nameof(CanToggleRts));
        if (e.PropertyName is nameof(SerialPortRowViewModel.BaudRate) or nameof(SerialPortRowViewModel.CustomBaudRate)) OnPropertyChanged(nameof(SelectedSerialPort));
    }
    private void NotifyPinState()
    {
        OnPropertyChanged(nameof(CtsHolding));
        OnPropertyChanged(nameof(DsrHolding));
        OnPropertyChanged(nameof(CarrierDetect));
    }
    private void NotifyState()
    {
        OnPropertyChanged(nameof(IsOpen)); OnPropertyChanged(nameof(CanConfigure));
        OnPropertyChanged(nameof(CanDirectSend));
        OnPropertyChanged(nameof(CanToggleDtr)); OnPropertyChanged(nameof(CanToggleRts));
        OnPropertyChanged(nameof(LiveDtrEnable)); OnPropertyChanged(nameof(LiveRtsEnable));
        OnPropertyChanged(nameof(CanForceOpenSerial)); ForceOpenSerialCommand.NotifyCanExecuteChanged();
        OpenSelectedSerialCommand.NotifyCanExecuteChanged(); CloseSelectedSerialCommand.NotifyCanExecuteChanged();
        SendSelectedSerialCommand.NotifyCanExecuteChanged(); RunQueueCommand.NotifyCanExecuteChanged();
        SendBreakCommand.NotifyCanExecuteChanged();
        ToggleBridgeRouteCommand.NotifyCanExecuteChanged();
    }

    private void OnRouterStateChanged(object? sender, EventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) RefreshBridgeMonitorMetadata();
        else dispatcher.BeginInvoke(new Action(RefreshBridgeMonitorMetadata));
    }

    private void OnTerminalCountersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Terminal.ReceivedBytes == 0 && Terminal.SentBytes == 0)
        {
            BridgeForwardBytes = 0;
            BridgeReverseBytes = 0;
        }
    }

    private void RefreshBridgeMonitorMetadata()
    {
        var routeId = BridgeMonitorRouteId;
        var next = routeId is null ? null : Owner.SerialRouter.GetTapDescriptor(routeId);
        if (Equals(_tapDescriptor, next) && (routeId is null || _tapDescriptor is not null))
        {
            OnPropertyChanged(nameof(IsBridgeMonitor));
            return;
        }
        _tapDescriptor = next;
        OnPropertyChanged(nameof(IsBridgeMonitor));
        OnPropertyChanged(nameof(BridgeMonitorRouteId));
        OnPropertyChanged(nameof(BridgeRouteName));
        OnPropertyChanged(nameof(BridgeSideALabel));
        OnPropertyChanged(nameof(BridgeSideBLabel));
        OnPropertyChanged(nameof(BridgeRouteSummary));
        OnPropertyChanged(nameof(BridgeRouteIsRunning));
        OnPropertyChanged(nameof(BridgeRouteStateLabel));
        OnPropertyChanged(nameof(BridgeRouteActionText));
        OnPropertyChanged(nameof(BridgeCanInjectSideA));
        OnPropertyChanged(nameof(BridgeCanInjectSideB));
        OnPropertyChanged(nameof(InjectSideAText));
        OnPropertyChanged(nameof(InjectSideBText));
        OnPropertyChanged(nameof(FilterForwardTooltip));
        OnPropertyChanged(nameof(FilterReverseTooltip));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Detail));
        if (!IsBridgeMonitor)
        {
            BridgeInjectionTarget = BridgeMonitorInjectionTarget.ReadOnly;
            BridgeMonitorDirectionFilter = 0;
        }
        ToggleBridgeRouteCommand.NotifyCanExecuteChanged();
    }

    private async Task ToggleBridgeRouteAsync()
    {
        var routeId = BridgeMonitorRouteId;
        if (string.IsNullOrEmpty(routeId)) return;
        try
        {
            if (BridgeRouteIsRunning)
                await Owner.SerialRouter.StopRouteAsync(routeId);
            else
                await Owner.SerialRouter.StartRouteAsync(routeId);
        }
        catch (Exception ex)
        {
            Owner.AddSerialLog($"{Title} 启停桥接路由失败: {ex.Message}", TransportEventKind.Error);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        Owner.SerialRouter.StateChanged -= OnRouterStateChanged;
        Terminal.PropertyChanged -= OnTerminalCountersChanged;
        await CloseAsync();
        _frameTimer?.Stop();
        _frameBuffer.Dispose();
        if (_selectedSerialPort is not null) _selectedSerialPort.PropertyChanged -= PortChanged;
    }
}
