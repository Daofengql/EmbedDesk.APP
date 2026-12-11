using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Infrastructure.Diagnostics;
using Microsoft.Win32;

namespace EmbedDesk.App.Controls;

public partial class StreamSessionConsole : UserControl, IProtocolHelperHost
{
    private readonly TerminalBufferViewModel _buffer = new();
    private readonly BufferedTrafficPresenter _presenter;
    private readonly ObservableCollection<SerialSendQueueItem> _queue = [];
    private CancellationTokenSource? _loopCts;
    private CancellationTokenSource? _queueCts;
    private bool _loading;

    public StreamSessionConsole()
    {
        InitializeComponent();
        _loading = true;
        _presenter = new BufferedTrafficPresenter(ReceiveLogBox);
        _presenter.Bind(_buffer);

        EncodingBox.ItemsSource = SerialEncodingCatalog.Options;
        EncodingBox.SelectedItem = SerialEncodingCatalog.Default;
        ChecksumBox.ItemsSource = PayloadChecksumCodec.AllModes;
        ChecksumBox.SelectedItem = PayloadChecksumMode.None;
        LineEndingBox.ItemsSource = Enum.GetValues<SerialLineEnding>();
        LineEndingBox.SelectedItem = SerialLineEnding.None;
        QueueListBox.ItemsSource = _queue;
        _queue.Add(new SerialSendQueueItem { Payload = "01 03 00 00 00 02" });
        _loading = false;

        ModbusDtuPane.DataContext = this;
        ApplyDisplayOptions();
        UpdatePreview();
        UpdateSendButtonState();
    }

    public bool IsNetworkDefault { get; set; }
    public Func<bool>? IsConnectedPredicate { get; set; }
    public Func<ReadOnlyMemory<byte>, Task>? SendRawDelegate { get; set; }
    public Action<string>? StatusReporter { get; set; }
    public bool CanDirectSend => (IsConnectedPredicate?.Invoke() ?? false) && SendRawDelegate is not null;
    public bool HasActiveTasks => _loopCts is not null || _queueCts is not null;
    public ModbusDtuHelperPanel ModbusPanel => ModbusDtuPane;
    public TerminalBufferViewModel TrafficBuffer => _buffer;
    public event EventHandler<byte[]>? FrameReceived;

    public void NotifyConnectionStateChanged()
    {
        UpdateSendButtonState();
        if (!(IsConnectedPredicate?.Invoke() ?? false))
        {
            _ = StopSendingTasksAsync();
        }
    }

    public void AppendRxBytes(ReadOnlyMemory<byte> data, string sourceNote = "")
    {
        if (data.IsEmpty) return;
        var bytes = data.ToArray();
        void Apply()
        {
            _buffer.Add(DateTimeOffset.Now, isReceived: true, bytes);
            UpdateCounter();
            FrameReceived?.Invoke(this, bytes);
            if (!string.IsNullOrEmpty(sourceNote)) StatusReporter?.Invoke(sourceNote);
        }

        if (Dispatcher.CheckAccess()) Apply();
        else Dispatcher.BeginInvoke(Apply);
    }

    public void AppendSystemNote(string note)
    {
        if (string.IsNullOrWhiteSpace(note)) return;
        void Apply() => TaskStatusText.Text = note;
        if (Dispatcher.CheckAccess()) Apply();
        else Dispatcher.BeginInvoke(Apply);
    }

    public void FillSendBuffer(string text, bool asHex, bool appendCrLf = false, bool clearChecksum = true)
    {
        SendHexBox.IsChecked = asHex;
        if (clearChecksum) ChecksumBox.SelectedItem = PayloadChecksumMode.None;
        LineEndingBox.SelectedItem = appendCrLf && !asHex ? SerialLineEnding.CrLf : SerialLineEnding.None;
        SendTextBox.Text = text;
        UpdatePreview();
    }

    public void EnqueuePayload(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        _queue.Add(new SerialSendQueueItem { Enabled = true, Payload = text.Trim() });
        SendToolsTab.IsChecked = true;
        TaskStatusText.Text = $"已加入发送队列（共 {_queue.Count} 条）。";
    }

    public async Task DirectSendRawAsync(byte[] bytes, string summary)
    {
        if (bytes.Length == 0) return;
        if (!CanDirectSend || SendRawDelegate is null)
            throw new InvalidOperationException("请先连接蓝牙设备后再发送。");
        await SendRawDelegate(bytes);
        _buffer.Add(DateTimeOffset.Now, isReceived: false, bytes);
        UpdateCounter();
        TaskStatusText.Text = $"{summary}（{bytes.Length} B）";
    }

    public async Task StopSendingTasksAsync()
    {
        var loop = Interlocked.Exchange(ref _loopCts, null);
        if (loop is not null)
        {
            loop.Cancel();
            loop.Dispose();
        }
        var queue = Interlocked.Exchange(ref _queueCts, null);
        if (queue is not null)
        {
            queue.Cancel();
            queue.Dispose();
        }
        LoopToggleButton.Content = "开始循环";
        QueueToggleButton.Content = "执行队列";
        await Task.CompletedTask;
    }

    private void UpdateCounter()
        => CounterText.Text = $"RX {_buffer.ReceivedBytes} B · TX {_buffer.SentBytes} B";

    private void UpdateSendButtonState()
    {
        var connected = CanDirectSend;
        SendButton.IsEnabled = connected && !string.IsNullOrWhiteSpace(SendTextBox.Text);
        if (!connected && !HasActiveTasks)
            TaskStatusText.Text = "连接蓝牙通道后即可发送或自动轮询。";
        else if (connected && !HasActiveTasks)
            TaskStatusText.Text = "通道已连接，可执行发送、循环或 Modbus 调试。";
    }

    private void ApplyDisplayOptions()
    {
        if (_loading || !IsInitialized) return;
        var enc = EncodingBox.SelectedItem as string ?? SerialEncodingCatalog.Default;
        _presenter.Configure(
            new TrafficDisplayOptions(
                Hex: ShowHexBox.IsChecked == true,
                Time: ShowTimeBox.IsChecked == true,
                Sent: ShowSentBox.IsChecked == true,
                SeparateMessages: false,
                EncodingName: enc),
            AutoScrollBox.IsChecked == true);
        ReceiveLogBox.TextWrapping = AutoWrapBox.IsChecked == true ? TextWrapping.Wrap : TextWrapping.NoWrap;
    }

    private void UpdatePreview()
    {
        if (_loading || !IsInitialized) return;
        var mode = ChecksumBox.SelectedItem is PayloadChecksumMode m ? m : PayloadChecksumMode.None;
        var asHex = SendHexBox.IsChecked == true;
        var le = LineEndingBox.SelectedItem is SerialLineEnding l ? l : SerialLineEnding.None;
        var enc = EncodingBox.SelectedItem as string ?? SerialEncodingCatalog.Default;
        LineEndingBox.IsEnabled = !asHex;
        ChecksumPreviewText.Text = SendPayload.TryPreviewChecksum(SendTextBox.Text, asHex, le, enc, mode);
        UpdateSendButtonState();
    }

    private byte[] EncodeText(string text)
    {
        var mode = ChecksumBox.SelectedItem is PayloadChecksumMode m ? m : PayloadChecksumMode.None;
        var asHex = SendHexBox.IsChecked == true;
        var le = LineEndingBox.SelectedItem is SerialLineEnding l ? l : SerialLineEnding.None;
        var enc = EncodingBox.SelectedItem as string ?? SerialEncodingCatalog.Default;
        return SendPayload.Encode(text, asHex, le, enc, mode);
    }

    private async Task SendSingleTextAsync(string text, string label)
    {
        var bytes = EncodeText(text);
        if (bytes.Length == 0) return;
        await DirectSendRawAsync(bytes, label);
    }

    private async void Send_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await SendSingleTextAsync(SendTextBox.Text, "已发送");
        }
        catch (Exception ex)
        {
            TaskStatusText.Text = "发送失败：" + ex.Message;
            StatusReporter?.Invoke(TaskStatusText.Text);
        }
    }

    private void SendTextBox_TextChanged(object sender, TextChangedEventArgs e) => UpdatePreview();

    private void SendTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && SendButton.IsEnabled)
        {
            e.Handled = true;
            Send_Click(sender, new RoutedEventArgs());
        }
    }

    private void DisplayOption_Changed(object sender, EventArgs e) => ApplyDisplayOptions();
    private void SendOption_Changed(object sender, EventArgs e) => UpdatePreview();

    private void ClearTraffic_Click(object sender, RoutedEventArgs e)
    {
        _buffer.Clear();
        UpdateCounter();
    }

    private void SaveTraffic_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "导出蓝牙收发日志",
            Filter = "文本日志|*.txt|所有文件|*.*",
            FileName = $"bluetooth-log-{DateTime.Now:yyyyMMdd-HHmmss}.txt"
        };
        var owner = Window.GetWindow(this);
        if ((owner is not null ? dlg.ShowDialog(owner) : dlg.ShowDialog()) == true)
        {
            File.WriteAllText(dlg.FileName, ReceiveLogBox.Text, Encoding.UTF8);
            TaskStatusText.Text = $"已导出日志至 {Path.GetFileName(dlg.FileName)}。";
        }
    }

    private void SidebarTab_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        var modbus = ModbusDtuTab.IsChecked == true;
        SendToolsPane.Visibility = modbus ? Visibility.Collapsed : Visibility.Visible;
        ModbusDtuPane.Visibility = modbus ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void LoopToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_loopCts is { } existing)
        {
            existing.Cancel();
            existing.Dispose();
            _loopCts = null;
            LoopToggleButton.Content = "开始循环";
            TaskStatusText.Text = "循环发送已停止。";
            return;
        }

        if (!CanDirectSend || string.IsNullOrWhiteSpace(SendTextBox.Text))
        {
            TaskStatusText.Text = "请先连接设备并填写发送内容。";
            return;
        }
        if (!int.TryParse(LoopIntervalBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var intervalMs) || intervalMs < 20)
        {
            TaskStatusText.Text = "循环周期请输入不小于 20 ms 的整数。";
            return;
        }

        var cts = new CancellationTokenSource();
        _loopCts = cts;
        LoopToggleButton.Content = "停止循环";
        TaskStatusText.Text = $"循环发送中（每 {intervalMs} ms）…";
        try
        {
            while (!cts.IsCancellationRequested && CanDirectSend)
            {
                await SendSingleTextAsync(SendTextBox.Text, "循环发送");
                await Task.Delay(intervalMs, cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            TaskStatusText.Text = "循环发送中断：" + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_loopCts, cts)) _loopCts = null;
            cts.Dispose();
            LoopToggleButton.Content = "开始循环";
        }
    }

    private async void QueueToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_queueCts is { } existing)
        {
            existing.Cancel();
            existing.Dispose();
            _queueCts = null;
            QueueToggleButton.Content = "执行队列";
            TaskStatusText.Text = "队列发送已停止。";
            return;
        }

        var items = _queue.Where(q => q.Enabled && !string.IsNullOrWhiteSpace(q.Payload)).Select(q => q.Payload).ToArray();
        if (!CanDirectSend || items.Length == 0)
        {
            TaskStatusText.Text = "请先连接设备并勾选至少一条有效队列报文。";
            return;
        }
        if (!int.TryParse(QueueIntervalBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var stepMs) || stepMs < 20)
        {
            TaskStatusText.Text = "步间隔请输入不小于 20 ms 的整数。";
            return;
        }

        var cts = new CancellationTokenSource();
        _queueCts = cts;
        QueueToggleButton.Content = "停止队列";
        var repeat = QueueLoopCheckBox.IsChecked == true;
        try
        {
            do
            {
                foreach (var payload in items)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    if (!CanDirectSend) return;
                    await SendSingleTextAsync(payload, "队列发送");
                    await Task.Delay(stepMs, cts.Token);
                }
            } while (repeat && !cts.IsCancellationRequested);
            TaskStatusText.Text = "队列发送已完成。";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            TaskStatusText.Text = "队列发送中断：" + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_queueCts, cts)) _queueCts = null;
            cts.Dispose();
            QueueToggleButton.Content = "执行队列";
        }
    }

    private void AddQueueItem_Click(object sender, RoutedEventArgs e)
    {
        var text = string.IsNullOrWhiteSpace(SendTextBox.Text) ? "01 03 00 00 00 02" : SendTextBox.Text.Trim();
        _queue.Add(new SerialSendQueueItem { Enabled = true, Payload = text });
    }

    private void RemoveQueueItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SerialSendQueueItem item })
            _queue.Remove(item);
    }

    private void ClearQueue_Click(object sender, RoutedEventArgs e) => _queue.Clear();
}
