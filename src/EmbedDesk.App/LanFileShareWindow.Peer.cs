using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using EmbedDesk.Infrastructure.Networking;

namespace EmbedDesk.App;

public partial class LanFileShareWindow
{
    private sealed class SendSelectionItem
    {
        public required string Id { get; init; }
        public required string SourcePath { get; init; }
        public required string RelativePath { get; init; }
        public required long Length { get; init; }
        public string DisplayPath => RelativePath;
        public string SizeText => FormatSize(Length);
    }

    private sealed class PeerDeviceItem
    {
        public required LanFileServerInfo Server { get; init; }
        public string Name => Server.Name;
        public string Endpoint => Server.Endpoint;
        public string Subtitle
        {
            get
            {
                var tags = new List<string> { $"{Server.Address}:{Server.Port}", Server.Platform };
                if (Server.SupportsPeer) tags.Add("可快传");
                if (Server.HasShareRoot) tags.Add("开放共享目录");
                if (Server.RequiresPin) tags.Add("需 PIN");
                return string.Join(" · ", tags);
            }
        }
        public Visibility ShareButtonVisibility => Server.HasShareRoot ? Visibility.Visible : Visibility.Collapsed;
    }

    private sealed class IncomingFileChoice : INotifyPropertyChanged
    {
        private bool _selected = true;
        public required LanPeerFileOffer Offer { get; init; }
        public string DisplayPath => Offer.RelativePath;
        public string SizeText => FormatSize(Offer.Length);
        public bool Selected
        {
            get => _selected;
            set { if (_selected != value) { _selected = value; PropertyChanged?.Invoke(this, new(nameof(Selected))); } }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class PeerTransferItem : INotifyPropertyChanged
    {
        private string _detail = "等待对方确认…";
        private double _progress;
        private bool _isRunning;
        private bool _completed;
        private bool _failed;
        public required string Title { get; init; }
        public string? TargetAddress { get; init; }
        public string? SessionId { get; set; }
        public string? TransferToken { get; set; }
        public CancellationTokenSource Cancellation { get; } = new();
        public Task Work { get; set; } = Task.CompletedTask;
        public bool IsRunning { get => _isRunning; set { if (_isRunning != value) { _isRunning = value; NotifyAll(); } } }
        public bool Completed { get => _completed; set { if (_completed != value) { _completed = value; NotifyAll(); } } }
        public bool Failed { get => _failed; set { if (_failed != value) { _failed = value; NotifyAll(); } } }
        public double Progress { get => _progress; set { if (Math.Abs(_progress - value) > 0.1) { _progress = value; PropertyChanged?.Invoke(this, new(nameof(Progress))); } } }
        public string Detail { get => _detail; set { if (_detail != value) { _detail = value; PropertyChanged?.Invoke(this, new(nameof(Detail))); } } }
        public string ActionLabel => IsRunning ? "取消" : "完成";
        public Visibility ActionVisibility => IsRunning ? Visibility.Visible : Visibility.Collapsed;
        public event PropertyChangedEventHandler? PropertyChanged;
        private void NotifyAll() => PropertyChanged?.Invoke(this, new(string.Empty));
    }

    private sealed class ReceiveHistoryEntry : INotifyPropertyChanged
    {
        private string _detail = string.Empty;
        private double _progress;
        private bool _showProgress;
        private string _actionLabel = string.Empty;
        public string SessionId { get; init; } = string.Empty;
        public string FileId { get; init; } = string.Empty;
        public required string Title { get; init; }
        public string? SavedPath { get; set; }
        public string? TextContent { get; init; }
        public LanPeerShareInvite? ShareInvite { get; init; }
        public string Detail { get => _detail; set { if (_detail != value) { _detail = value; PropertyChanged?.Invoke(this, new(nameof(Detail))); } } }
        public double Progress { get => _progress; set { if (Math.Abs(_progress - value) > 0.1) { _progress = value; PropertyChanged?.Invoke(this, new(nameof(Progress))); } } }
        public bool ShowProgress { get => _showProgress; set { if (_showProgress != value) { _showProgress = value; PropertyChanged?.Invoke(this, new(nameof(ProgressVisibility))); } } }
        public string ActionLabel { get => _actionLabel; set { if (_actionLabel != value) { _actionLabel = value; PropertyChanged?.Invoke(this, new(nameof(ActionLabel))); PropertyChanged?.Invoke(this, new(nameof(ActionVisibility))); } } }
        public Visibility ProgressVisibility => ShowProgress ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ActionVisibility => string.IsNullOrEmpty(ActionLabel) ? Visibility.Collapsed : Visibility.Visible;
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class PendingIncomingState
    {
        public required LanIncomingOffer Offer { get; init; }
        public required TaskCompletionSource<LanIncomingDecision> Completion { get; init; }
        public ObservableCollection<IncomingFileChoice> FileChoices { get; } = [];
    }

    private readonly ObservableCollection<SendSelectionItem> _sendItems = [];
    private readonly ObservableCollection<PeerDeviceItem> _nearbyPeers = [];
    private readonly ObservableCollection<PeerTransferItem> _peerTasks = [];
    private readonly ObservableCollection<ReceiveHistoryEntry> _receiveHistory = [];
    private readonly SemaphoreSlim _peerSendSlots = new(3, 3);
    private readonly SemaphoreSlim _incomingGate = new(1, 1);
    private PendingIncomingState? _pendingIncoming;
    private bool _sendTextMode;
    private bool _scanningPeers;

    private void InitializePeerUi()
    {
        SendFilesList.ItemsSource = _sendItems;
        PeerDevicesList.ItemsSource = _nearbyPeers;
        ShareInvitePeersList.ItemsSource = _nearbyPeers;
        PeerTransfersList.ItemsSource = _peerTasks;
        ReceiveHistoryList.ItemsSource = _receiveHistory;

        var defaultDir = string.IsNullOrWhiteSpace(_preferences.SaveDirectory)
            ? _service.DefaultSaveDirectory
            : _preferences.SaveDirectory;
        _service.DefaultSaveDirectory = defaultDir;
        _service.QuickSave = _preferences.QuickSave;

        AliasBox.Text = AliasText();
        DefaultSaveDirBox.Text = _service.DefaultSaveDirectory;
        QuickSaveToggle.IsChecked = _service.QuickSave;
        SettingsQuickSaveCheck.IsChecked = _service.QuickSave;
        if (string.IsNullOrWhiteSpace(Root.Text) && !string.IsNullOrWhiteSpace(_preferences.ShareRoot))
            Root.Text = _preferences.ShareRoot;

        SelectNav(NavSection.Receive);
        RefreshSendSelectionUi();
        UpdatePeerIdentityUi();
    }

    private string AliasText()
    {
        var text = AliasBox?.Text?.Trim();
        if (!string.IsNullOrEmpty(text)) return text;
        if (!string.IsNullOrWhiteSpace(_preferences.DeviceAlias)) return _preferences.DeviceAlias;
        return string.IsNullOrWhiteSpace(_service.Name) ? Environment.MachineName : _service.Name;
    }

    private async Task EnsurePeerStartedAsync()
    {
        try
        {
            await _service.StartPeerAsync(AliasText(), DefaultSaveDirBox.Text, QuickSaveToggle.IsChecked == true, ReceivePinBox.Password);
            UpdatePeerIdentityUi();
        }
        catch (Exception ex) when (IsTransferException(ex))
        {
            PeerStatusLabel.Text = "接收服务未就绪";
            PeerEndpointSummary.Text = ex.Message;
            ErrorText.Text = ex.Message;
        }
    }

    private void UpdatePeerIdentityUi()
    {
        var alias = _service.IsRunning ? _service.Name : AliasText();
        RailAliasText.Text = alias;
        ReceiveAliasTitle.Text = alias;
        InfoAliasBox.Text = alias;
        ReceiveSaveDirHint.Text = "保存到：" + _service.DefaultSaveDirectory;

        if (_service.IsRunning)
        {
            var addresses = _service.EndpointAddresses;
            var ips = addresses.Select(a => new Uri(a).Host).ToArray();
            PeerStatusDot.Fill = (System.Windows.Media.Brush)FindResource("AccentBrush");
            PeerStatusLabel.Text = _service.QuickSave ? "自动接收中" : "等待接收中";
            PeerEndpointSummary.Text = $":{_service.Port} · {(ips.Length > 0 ? ips[0] : "127.0.0.1")}";
            ReceiveAddressSubtitle.Text = $"IP: {string.Join(" / ", ips)}  ·  端口: {_service.Port}"
                + (_service.HasShareRoot ? "  ·  共享目录已开启" : "");
            InfoIpBox.Text = string.Join(Environment.NewLine, ips);
            InfoPortBox.Text = _service.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            InfoShareText.Text = _service.HasShareRoot ? "已开启" : "未开启";
        }
        else
        {
            PeerStatusDot.Fill = (System.Windows.Media.Brush)FindResource("MutedBrush");
            PeerStatusLabel.Text = "未启动监听";
            PeerEndpointSummary.Text = "正在启动…";
            ReceiveAddressSubtitle.Text = "离线";
            InfoIpBox.Text = "—";
            InfoPortBox.Text = "—";
            InfoShareText.Text = "未开启";
        }
    }

    private void PersistPreferences()
    {
        var next = new LanFilePreferences
        {
            DeviceAlias = AliasBox.Text.Trim(),
            SaveDirectory = DefaultSaveDirBox.Text.Trim(),
            QuickSave = QuickSaveToggle.IsChecked == true,
            ShareRoot = Root.Text.Trim()
        };
        _preferences = next;
        _savePreferences?.Invoke(next);
    }

    // Global Drag & Drop (LocalSend HomePage pattern)
    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            DragOverlay.Visibility = Visibility.Visible;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, DragEventArgs e) => DragOverlay.Visibility = Visibility.Collapsed;

    private void Window_Drop(object sender, DragEventArgs e)
    {
        DragOverlay.Visibility = Visibility.Collapsed;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetData(DataFormats.FileDrop) is not string[] dropped)
            return;
        try
        {
            AddDroppedPaths(dropped);
            SelectNav(NavSection.Send);
            if (_nearbyPeers.Count == 0) _ = ScanPeersAsync(silent: true);
        }
        catch (Exception ex) when (IsTransferException(ex))
        {
            ErrorText.Text = ex.Message;
        }
        e.Handled = true;
    }

    internal void AddDroppedPaths(IEnumerable<string> paths)
    {
        _sendTextMode = false;
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
            {
                foreach (var entry in LanFileService.CollectFolderFiles(path))
                    AddSendFileItem(entry.SourcePath, entry.RelativePath, entry.Length);
            }
            else if (File.Exists(path))
            {
                var info = new FileInfo(path);
                AddSendFileItem(info.FullName, info.Name, info.Length);
            }
        }
        RefreshSendSelectionUi();
    }

    private void AddSendFileItem(string sourcePath, string relativePath, long length)
    {
        if (_sendItems.Count >= 5000) throw new InvalidOperationException("单次最多添加 5,000 个文件。");
        if (_sendItems.Any(i => i.SourcePath.Equals(sourcePath, StringComparison.OrdinalIgnoreCase))) return;
        _sendItems.Add(new SendSelectionItem
        {
            Id = Guid.NewGuid().ToString("N"),
            SourcePath = sourcePath,
            RelativePath = relativePath,
            Length = length
        });
    }

    private void AddSendFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { CheckFileExists = true, Multiselect = true, Title = "选择要发送的文件" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            AddDroppedPaths(dialog.FileNames);
            ErrorText.Text = "";
        }
        catch (Exception ex) when (IsTransferException(ex)) { ErrorText.Text = ex.Message; }
    }

    private void AddSendFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择要发送的文件夹" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            AddDroppedPaths([dialog.FolderName]);
            ErrorText.Text = "";
        }
        catch (Exception ex) when (IsTransferException(ex)) { ErrorText.Text = ex.Message; }
    }

    private void ComposeSendText_Click(object sender, RoutedEventArgs e)
    {
        _sendTextMode = true;
        RefreshSendSelectionUi();
        SendTextInput.Focus();
    }

    private void PasteSendClipboard_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                AddDroppedPaths(Clipboard.GetFileDropList().Cast<string>());
                ErrorText.Text = "";
                return;
            }
            if (Clipboard.ContainsText())
            {
                var text = Clipboard.GetText();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    _sendTextMode = true;
                    SendTextInput.Text = text;
                    RefreshSendSelectionUi();
                    ErrorText.Text = "";
                    return;
                }
            }
            ErrorText.Text = "剪贴板中没有可用的文件或文本。";
        }
        catch (COMException) { ErrorText.Text = "剪贴板正被占用，请重试。"; }
        catch (Exception ex) when (IsTransferException(ex)) { ErrorText.Text = ex.Message; }
    }

    private void RemoveSendFile_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not SendSelectionItem item) return;
        _sendItems.Remove(item);
        RefreshSendSelectionUi();
    }

    private void ClearSendSelection_Click(object sender, RoutedEventArgs e)
    {
        _sendItems.Clear();
        SendTextInput.Clear();
        _sendTextMode = false;
        RefreshSendSelectionUi();
    }

    private void CancelSendText_Click(object sender, RoutedEventArgs e)
    {
        _sendTextMode = false;
        RefreshSendSelectionUi();
    }

    private void RefreshSendSelectionUi()
    {
        var hasFiles = _sendItems.Count > 0;
        SendEmptyPicker.Visibility = !_sendTextMode && !hasFiles ? Visibility.Visible : Visibility.Collapsed;
        SendFilesSelectionArea.Visibility = !_sendTextMode && hasFiles ? Visibility.Visible : Visibility.Collapsed;
        SendTextArea.Visibility = _sendTextMode ? Visibility.Visible : Visibility.Collapsed;
        ClearSelectionButton.Visibility = _sendTextMode || hasFiles ? Visibility.Visible : Visibility.Collapsed;
        SendSelectionSummary.Text = _sendTextMode
            ? "文本模式 · 点击右侧设备卡片直接发送"
            : hasFiles
                ? $"已选 {_sendItems.Count} 个文件 · 共 {FormatSize(_sendItems.Sum(i => i.Length))} · 点击附近设备发送"
                : "尚未选择待发送内容";
    }

    // Nearby Devices & Peer Discovery
    private void PeerScan_Click(object sender, RoutedEventArgs e) => _ = ScanPeersAsync(silent: false);

    private async Task ScanPeersAsync(bool silent)
    {
        if (_scanningPeers || _cleaned || _closing) return;
        _scanningPeers = true;
        PeerScanButton.IsEnabled = false;
        try
        {
            var found = await _service.DiscoverAsync(TimeSpan.FromSeconds(2));
            if (_cleaned || _closing) return;
            _nearbyPeers.Clear();
            foreach (var server in found.Where(s => s.DeviceId != _service.DeviceId))
                _nearbyPeers.Add(new PeerDeviceItem { Server = server });
            PeerEmptyHint.Visibility = _nearbyPeers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ShareInviteEmptyHint.Visibility = _nearbyPeers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!silent) ErrorText.Text = "";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsTransferException(ex))
        {
            if (!silent) ErrorText.Text = DescribeError(ex);
        }
        finally
        {
            _scanningPeers = false;
            PeerScanButton.IsEnabled = true;
        }
    }

    private void ToggleManualPeer_Click(object sender, RoutedEventArgs e)
    {
        ManualPeerBar.Visibility = ManualPeerBar.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (ManualPeerBar.Visibility == Visibility.Visible) ManualPeerAddressBox.Focus();
    }

    private void PeerSend_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not PeerDeviceItem peer) return;
        _ = SendToEndpointAsync(peer.Endpoint, peer.Name, peer.Server.RequiresPin ? ManualPeerPinBox.Password : null);
    }

    private void SendManualPeer_Click(object sender, RoutedEventArgs e)
    {
        var address = ManualPeerAddressBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(address)) { ErrorText.Text = "请输入接收方地址，例如 http://192.168.1.20:39200"; return; }
        _ = SendToEndpointAsync(address, address, ManualPeerPinBox.Password);
    }

    private async void PeerBrowseShare_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not PeerDeviceItem peer) return;
        SelectNav(NavSection.Browse);
        Modes.SelectedIndex = 1;
        Server.ItemsSource = _nearbyPeers.Where(p => p.Server.HasShareRoot).Select(p => p.Server).ToArray();
        Server.Text = peer.Endpoint;
        Code.Focus();
        await Task.CompletedTask;
    }

    private async Task SendToEndpointAsync(string address, string targetName, string? pin)
    {
        if (_cleaned || _closing) return;
        ErrorText.Text = "";

        if (_sendTextMode)
        {
            var text = SendTextInput.Text;
            if (string.IsNullOrWhiteSpace(text)) { ErrorText.Text = "请输入要发送的文本内容。"; return; }
            var task = new PeerTransferItem { Title = $"文本 → {targetName}", TargetAddress = address, IsRunning = true, Detail = "等待对方确认…" };
            AddPeerTask(task);
            try
            {
                var req = new LanPeerPrepareRequest(_service.DeviceId, _service.Name, "Windows", _service.Port, "text", pin, null, text, null);
                var resp = await _service.PreparePeerSendAsync(address, req, task.Cancellation.Token);
                if (!resp.Accepted)
                {
                    task.Failed = true;
                    task.Detail = resp.Message ?? "对方拒绝接收。";
                    return;
                }
                task.Progress = 100;
                task.Completed = true;
                task.Detail = "文本已送达";
            }
            catch (OperationCanceledException) { task.Detail = "已取消"; }
            catch (Exception ex) when (IsTransferException(ex))
            {
                task.Failed = true;
                task.Detail = DescribeError(ex);
            }
            finally { task.IsRunning = false; }
            return;
        }

        if (_sendItems.Count == 0)
        {
            ErrorText.Text = "请先添加要发送的文件、文件夹或文本。";
            return;
        }

        var snapshot = _sendItems.ToArray();
        var offers = snapshot.Select(i => new LanPeerFileOffer(i.Id, i.RelativePath, Path.GetFileName(i.SourcePath), i.Length)).ToArray();
        var job = new PeerTransferItem
        {
            Title = snapshot.Length == 1 ? $"{Path.GetFileName(snapshot[0].SourcePath)} → {targetName}" : $"{snapshot.Length} 个文件 → {targetName}",
            TargetAddress = address,
            IsRunning = true,
            Detail = "等待对方确认接收…"
        };
        AddPeerTask(job);
        job.Work = RunPeerFileSendAsync(job, address, snapshot, offers, pin);
        await job.Work;
    }

    private async Task RunPeerFileSendAsync(PeerTransferItem job, string address, SendSelectionItem[] items, LanPeerFileOffer[] offers, string? pin)
    {
        var token = job.Cancellation.Token;
        try
        {
            var req = new LanPeerPrepareRequest(_service.DeviceId, _service.Name, "Windows", _service.Port, "files", pin, offers, null, null);
            var resp = await _service.PreparePeerSendAsync(address, req, token);
            if (!resp.Accepted)
            {
                job.Failed = true;
                job.Detail = resp.Message ?? "对方拒绝接收。";
                return;
            }
            job.SessionId = resp.SessionId;
            job.TransferToken = resp.TransferToken;
            var accepted = new HashSet<string>(resp.AcceptedFileIds, StringComparer.Ordinal);
            var filesToSend = items.Where(i => accepted.Contains(i.Id)).ToArray();
            if (filesToSend.Length == 0)
            {
                job.Completed = true;
                job.Progress = 100;
                job.Detail = "对方未选择任何文件";
                return;
            }

            var totalBytes = filesToSend.Sum(f => f.Length);
            var perFileDone = new long[filesToSend.Length];
            var rateTracker = CreateRateProgress(totalBytes, (pct, bytes, rate, rem) =>
            {
                if (token.IsCancellationRequested) return;
                job.Progress = pct;
                job.Detail = rate is not null
                    ? $"{FormatSize(bytes)} / {FormatSize(totalBytes)} · {rate} · 剩余 {rem}"
                    : $"{FormatSize(bytes)} / {FormatSize(totalBytes)}";
            });

            var uploadTasks = filesToSend.Select(async (item, index) =>
            {
                await _peerSendSlots.WaitAsync(token);
                try
                {
                    var progress = new Progress<long>(done =>
                    {
                        Interlocked.Exchange(ref perFileDone[index], done);
                        long sum = 0;
                        for (var i = 0; i < perFileDone.Length; i++) sum += Volatile.Read(ref perFileDone[i]);
                        rateTracker.Report(sum);
                    });
                    await _service.UploadPeerFileParallelAsync(address, resp.SessionId, resp.TransferToken, item.Id, item.SourcePath, progress, token);
                }
                finally { _peerSendSlots.Release(); }
            }).ToArray();

            await Task.WhenAll(uploadTasks);
            job.Progress = 100;
            job.Completed = true;
            job.Detail = $"已发送 {filesToSend.Length} 个文件（{FormatSize(totalBytes)}）";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            job.Detail = "已取消发送";
            if (!string.IsNullOrEmpty(job.SessionId) && !string.IsNullOrEmpty(job.TransferToken) && !string.IsNullOrEmpty(job.TargetAddress))
                await _service.CancelPeerSessionAsync(job.TargetAddress, job.SessionId, job.TransferToken);
        }
        catch (Exception ex) when (IsTransferException(ex))
        {
            job.Failed = true;
            job.Detail = DescribeError(ex);
        }
        finally
        {
            job.IsRunning = false;
        }
    }

    private void AddPeerTask(PeerTransferItem task)
    {
        if (_peerTasks.Count >= 100) _peerTasks.RemoveAt(0);
        _peerTasks.Add(task);
        PeerTransfersCard.Visibility = Visibility.Visible;
    }

    private void PeerTransferAction_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is PeerTransferItem item && item.IsRunning)
            item.Cancellation.Cancel();
    }

    private void ClearPeerTransfers_Click(object sender, RoutedEventArgs e)
    {
        foreach (var done in _peerTasks.Where(t => !t.IsRunning).ToArray())
        {
            done.Cancellation.Dispose();
            _peerTasks.Remove(done);
        }
        PeerTransfersCard.Visibility = _peerTasks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // Shared-Directory Invite (Push share root invite directly to nearby device)
    private async void SendShareInvite_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not PeerDeviceItem peer) return;
        if (!_service.HasShareRoot)
        {
            ErrorText.Text = "请先选择共享根目录并点击“启动服务”，再向附近设备发送目录邀请。";
            return;
        }
        ErrorText.Text = "";
        ServerShareStatus.Text = $"正在向 {peer.Name} 发送目录浏览邀请…";
        try
        {
            var invite = new LanPeerShareInvite(_service.Name, _service.EndpointAddresses.ToArray(), _service.AccessCode);
            var req = new LanPeerPrepareRequest(_service.DeviceId, _service.Name, "Windows", _service.Port, "share-invite", null, null, null, invite);
            var resp = await _service.PreparePeerSendAsync(peer.Endpoint, req);
            ServerShareStatus.Text = resp.Accepted
                ? $"已邀请 {peer.Name} 接入共享目录浏览。"
                : (resp.Message ?? $"{peer.Name} 拒绝了共享目录邀请。");
        }
        catch (Exception ex) when (IsTransferException(ex))
        {
            ServerShareStatus.Text = "";
            ErrorText.Text = DescribeError(ex);
        }
    }

    // Incoming Offer Handling (LocalSend ReceivePage UX)
    private async Task<LanIncomingDecision> HandleIncomingOfferAsync(LanIncomingOffer offer, CancellationToken token)
    {
        await _incomingGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var decisionTask = await Dispatcher.InvokeAsync(() => BeginIncomingPromptOnUi(offer));
            using var reg = token.Register(() => Dispatcher.BeginInvoke(new Action(() => CancelPendingIncomingOnUi(offer.OfferId))));
            return await decisionTask.ConfigureAwait(false);
        }
        finally
        {
            _incomingGate.Release();
        }
    }

    private Task<LanIncomingDecision> BeginIncomingPromptOnUi(LanIncomingOffer offer)
    {
        if (_cleaned || _closing) return Task.FromResult(new LanIncomingDecision(false, RejectReason: "接收端正在关闭。"));

        if (_service.QuickSave && offer.Kind != LanPeerContentKind.ShareInvite)
        {
            if (offer.Kind == LanPeerContentKind.Text && offer.Text is { } text)
            {
                AddReceiveHistory(new ReceiveHistoryEntry
                {
                    Title = $"来自 {offer.SenderName} 的文本",
                    Detail = text.ReplaceLineEndings(" "),
                    TextContent = text,
                    ActionLabel = "复制"
                });
                return Task.FromResult(new LanIncomingDecision(true));
            }
            if (offer.Kind == LanPeerContentKind.Files)
            {
                AddReceiveHistory(new ReceiveHistoryEntry
                {
                    Title = $"自动接收 {offer.Files.Count} 个文件 ← {offer.SenderName}",
                    Detail = $"保存到 {_service.DefaultSaveDirectory}（共 {FormatSize(offer.TotalBytes)}）",
                    SavedPath = _service.DefaultSaveDirectory,
                    ActionLabel = "打开目录"
                });
                return Task.FromResult(new LanIncomingDecision(true, _service.DefaultSaveDirectory, offer.Files.Select(f => f.Id).ToArray()));
            }
        }

        var tcs = new TaskCompletionSource<LanIncomingDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = new PendingIncomingState { Offer = offer, Completion = tcs };
        foreach (var file in offer.Files) state.FileChoices.Add(new IncomingFileChoice { Offer = file });
        _pendingIncoming = state;

        IncomingSenderTitle.Text = offer.SenderName;
        IncomingSenderBadge.Text = $"{offer.SenderPlatform} · {offer.SenderAddress}";
        IncomingFilesArea.Visibility = offer.Kind == LanPeerContentKind.Files ? Visibility.Visible : Visibility.Collapsed;
        IncomingTextArea.Visibility = offer.Kind == LanPeerContentKind.Text ? Visibility.Visible : Visibility.Collapsed;
        IncomingInviteArea.Visibility = offer.Kind == LanPeerContentKind.ShareInvite ? Visibility.Visible : Visibility.Collapsed;
        IncomingCopyTextButton.Visibility = offer.Kind == LanPeerContentKind.Text ? Visibility.Visible : Visibility.Collapsed;
        IncomingOpenLinkButton.Visibility = offer.Kind == LanPeerContentKind.Text && IsWebLink(offer.Text) ? Visibility.Visible : Visibility.Collapsed;

        switch (offer.Kind)
        {
            case LanPeerContentKind.Files:
                IncomingSubtitle.Text = $"想向你发送 {offer.Files.Count} 个文件（共 {FormatSize(offer.TotalBytes)}）";
                IncomingFilesList.ItemsSource = state.FileChoices;
                IncomingSaveDirBox.Text = _service.DefaultSaveDirectory;
                IncomingDeclineButton.Visibility = Visibility.Visible;
                IncomingAcceptButton.Content = "接收";
                break;
            case LanPeerContentKind.Text:
                IncomingSubtitle.Text = "向你发送了一段文本";
                IncomingTextPreview.Text = offer.Text ?? string.Empty;
                IncomingDeclineButton.Visibility = Visibility.Collapsed;
                IncomingAcceptButton.Content = "关闭";
                break;
            case LanPeerContentKind.ShareInvite:
                IncomingSubtitle.Text = $"邀请你浏览共享目录「{offer.ShareInvite?.ServerName ?? offer.SenderName}」";
                IncomingInviteDetail.Text = string.Join(Environment.NewLine, offer.ShareInvite?.Addresses ?? []);
                IncomingDeclineButton.Visibility = Visibility.Visible;
                IncomingAcceptButton.Content = "接受并浏览";
                break;
        }

        IncomingBadge.Visibility = Visibility.Visible;
        ReceiveIdlePanel.Visibility = Visibility.Collapsed;
        IncomingOfferPanel.Visibility = Visibility.Visible;
        SelectNav(NavSection.Receive);
        return tcs.Task;
    }

    private void CancelPendingIncomingOnUi(string offerId)
    {
        if (_pendingIncoming is not { } state || state.Offer.OfferId != offerId) return;
        CompleteIncomingUi(new LanIncomingDecision(false, RejectReason: "发送方已取消。"));
    }

    private void RejectPendingIncoming(string reason)
    {
        if (_pendingIncoming is null) return;
        CompleteIncomingUi(new LanIncomingDecision(false, RejectReason: reason));
    }

    private void CompleteIncomingUi(LanIncomingDecision decision)
    {
        var state = _pendingIncoming;
        _pendingIncoming = null;
        IncomingOfferPanel.Visibility = Visibility.Collapsed;
        ReceiveIdlePanel.Visibility = Visibility.Visible;
        IncomingBadge.Visibility = Visibility.Collapsed;
        state?.Completion.TrySetResult(decision);
    }

    private async void IncomingAccept_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingIncoming is not { } state) return;
        var offer = state.Offer;
        if (offer.Kind == LanPeerContentKind.Text)
        {
            AddReceiveHistory(new ReceiveHistoryEntry
            {
                Title = $"来自 {offer.SenderName} 的文本",
                Detail = (offer.Text ?? string.Empty).ReplaceLineEndings(" "),
                TextContent = offer.Text,
                ActionLabel = "复制"
            });
            CompleteIncomingUi(new LanIncomingDecision(true));
            return;
        }
        if (offer.Kind == LanPeerContentKind.ShareInvite && offer.ShareInvite is { } invite)
        {
            AddReceiveHistory(new ReceiveHistoryEntry
            {
                Title = $"共享目录邀请 ← {offer.SenderName}",
                Detail = invite.ServerName,
                ShareInvite = invite,
                ActionLabel = "打开"
            });
            CompleteIncomingUi(new LanIncomingDecision(true));
            SelectNav(NavSection.Browse);
            Modes.SelectedIndex = 1;
            if (_busy)
            {
                _operationCancellation?.Cancel();
                await _operation;
            }
            await ApplySharedServerConnectionAsync(invite.Addresses, invite.AccessCode, invite.ServerName);
            return;
        }
        var selectedIds = state.FileChoices.Where(c => c.Selected).Select(c => c.Offer.Id).ToArray();
        if (selectedIds.Length == 0) { ErrorText.Text = "请至少选择一个文件。"; return; }
        var saveDir = string.IsNullOrWhiteSpace(IncomingSaveDirBox.Text) ? _service.DefaultSaveDirectory : IncomingSaveDirBox.Text.Trim();
        CompleteIncomingUi(new LanIncomingDecision(true, saveDir, selectedIds));
    }

    private void IncomingDecline_Click(object sender, RoutedEventArgs e) =>
        CompleteIncomingUi(new LanIncomingDecision(false, RejectReason: "对方拒绝了接收请求。"));

    private void IncomingCopyText_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingIncoming?.Offer.Text is not { } text) return;
        try { Clipboard.SetText(text); }
        catch (COMException) { ErrorText.Text = "剪贴板正被占用，请重试。"; }
    }

    private void IncomingOpenLink_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingIncoming?.Offer.Text is not { } text || !IsWebLink(text)) return;
        try { Process.Start(new ProcessStartInfo(text.Trim()) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { ErrorText.Text = ex.Message; }
    }

    private void ChooseIncomingSaveDir_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择本次接收保存目录" };
        if (Directory.Exists(IncomingSaveDirBox.Text)) dialog.InitialDirectory = IncomingSaveDirBox.Text;
        if (dialog.ShowDialog(this) == true) IncomingSaveDirBox.Text = dialog.FolderName;
    }

    private void OnPeerReceiveProgress(object? sender, LanPeerReceiveProgress e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_cleaned || _closing) return;
            var entry = _receiveHistory.FirstOrDefault(h => h.SessionId == e.SessionId && h.FileId == e.FileId);
            if (entry is null)
            {
                entry = new ReceiveHistoryEntry
                {
                    SessionId = e.SessionId,
                    FileId = e.FileId,
                    Title = e.FileName,
                    SavedPath = e.SavedPath,
                    ShowProgress = !e.Completed
                };
                AddReceiveHistory(entry);
            }
            entry.SavedPath = e.SavedPath;
            entry.Progress = e.TotalBytes <= 0 ? 100 : Math.Min(100, e.BytesReceived * 100d / e.TotalBytes);
            entry.ShowProgress = !e.Completed;
            entry.Detail = e.Completed
                ? $"已保存 ({FormatSize(e.TotalBytes)})：{e.SavedPath}"
                : $"接收中 {FormatSize(e.BytesReceived)} / {FormatSize(e.TotalBytes)}";
            if (e.Completed) entry.ActionLabel = "打开目录";
        }));
    }

    private void AddReceiveHistory(ReceiveHistoryEntry entry)
    {
        if (_receiveHistory.Count >= 100) _receiveHistory.RemoveAt(_receiveHistory.Count - 1);
        _receiveHistory.Insert(0, entry);
    }

    private async void HistoryAction_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not ReceiveHistoryEntry entry) return;
        if (entry.TextContent is { } text)
        {
            try { Clipboard.SetText(text); } catch (COMException) { }
            return;
        }
        if (entry.ShareInvite is { } invite)
        {
            SelectNav(NavSection.Browse);
            Modes.SelectedIndex = 1;
            await ApplySharedServerConnectionAsync(invite.Addresses, invite.AccessCode, invite.ServerName);
            return;
        }
        var dir = File.Exists(entry.SavedPath) ? Path.GetDirectoryName(entry.SavedPath)! : entry.SavedPath;
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true, ArgumentList = { dir } }); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { ErrorText.Text = ex.Message; }
        }
    }

    private void ClearReceiveHistory_Click(object sender, RoutedEventArgs e) => _receiveHistory.Clear();
    private void ToggleReceiveInfo_Click(object sender, RoutedEventArgs e)
    {
        ReceiveHistoryCard.Visibility = Visibility.Collapsed;
        ReceiveInfoCard.Visibility = ReceiveInfoCard.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }
    private void ToggleReceiveHistory_Click(object sender, RoutedEventArgs e)
    {
        ReceiveInfoCard.Visibility = Visibility.Collapsed;
        ReceiveHistoryCard.Visibility = ReceiveHistoryCard.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    // Settings Controls
    private void QuickSaveToggle_Click(object sender, RoutedEventArgs e)
    {
        var enabled = QuickSaveToggle.IsChecked == true;
        SettingsQuickSaveCheck.IsChecked = enabled;
        _service.QuickSave = enabled;
        PersistPreferences();
        UpdatePeerIdentityUi();
    }

    private void SettingsQuickSave_Click(object sender, RoutedEventArgs e)
    {
        var enabled = SettingsQuickSaveCheck.IsChecked == true;
        QuickSaveToggle.IsChecked = enabled;
        _service.QuickSave = enabled;
        PersistPreferences();
        UpdatePeerIdentityUi();
    }

    private async void ApplyAlias_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _service.UpdatePeerAliasAsync(AliasBox.Text);
            ErrorText.Text = "";
            PersistPreferences();
            UpdatePeerIdentityUi();
        }
        catch (Exception ex) when (ex is ArgumentException) { ErrorText.Text = ex.Message; }
    }

    private void ChooseDefaultSaveDir_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择默认保存目录" };
        if (Directory.Exists(DefaultSaveDirBox.Text)) dialog.InitialDirectory = DefaultSaveDirBox.Text;
        if (dialog.ShowDialog(this) != true) return;
        DefaultSaveDirBox.Text = dialog.FolderName;
        _service.DefaultSaveDirectory = dialog.FolderName;
        PersistPreferences();
        UpdatePeerIdentityUi();
    }

    private void OpenSaveDirectory_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = Path.GetFullPath(string.IsNullOrWhiteSpace(DefaultSaveDirBox.Text) ? _service.DefaultSaveDirectory : DefaultSaveDirBox.Text);
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true, ArgumentList = { dir } });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception or InvalidOperationException)
        {
            ErrorText.Text = ex.Message;
        }
    }

    private void ApplyPin_Click(object sender, RoutedEventArgs e)
    {
        _service.PeerPin = ReceivePinBox.Password;
        UpdatePeerIdentityUi();
    }

    private static bool IsWebLink(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.Trim();
        return !trimmed.Any(char.IsWhiteSpace)
            && Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https";
    }
}
