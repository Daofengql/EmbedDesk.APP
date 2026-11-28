using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using EmbedDesk.Infrastructure.Networking;

namespace EmbedDesk.App;

public partial class DownloadManagerWindow : Window, IDebugToolWindow, IAsyncDisposable
{
    private static readonly int[] FileConcurrency = [1, 2, 3, 4, 6, 8];
    private static readonly int[] ConnectionCounts = [1, 2, 4, 8, 16];
    private readonly HttpDownloadManager _manager;
    private readonly bool _ownsManager;
    private readonly ObservableCollection<DownloadRow> _rows = [];
    private readonly DispatcherTimer _refresh;
    private readonly Action<DownloadToolPreferences>? _savePreferences;
    private bool _initialized, _cleaned;
    private Task? _shutdown;
    bool IDebugToolWindow.HasActiveWork => _manager.HasActiveWork;
    bool IDebugToolWindow.HasUnsavedChanges => false;

    public DownloadManagerWindow(DownloadToolPreferences? preferences = null, Action<DownloadToolPreferences>? savePreferences = null,
        HttpDownloadManager? manager = null)
    {
        _ownsManager = manager is null;
        _manager = manager ?? new HttpDownloadManager(preferences?.Concurrency ?? 3);
        _savePreferences = savePreferences;
        InitializeComponent(); WindowTheme.ApplyDarkTitleBar(this);
        DirectoryBox.Text = string.IsNullOrWhiteSpace(preferences?.Directory) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads") : preferences.Directory;
        ConcurrencyBox.SelectedIndex = Array.IndexOf(FileConcurrency, preferences?.Concurrency ?? 3);
        if (ConcurrencyBox.SelectedIndex < 0) ConcurrencyBox.SelectedIndex = 2;
        ConnectionsBox.SelectedIndex = Array.IndexOf(ConnectionCounts, preferences?.Connections ?? 8);
        if (ConnectionsBox.SelectedIndex < 0) ConnectionsBox.SelectedIndex = 3;
        DownloadList.ItemsSource = _rows;
        _refresh = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Background, (_, _) => { if (IsVisible) Refresh(); }, Dispatcher);
        _refresh.Start();
        _initialized = true;
    }

    public void RestoreFromBackground()
    {
        Show(); if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; Activate(); Refresh();
    }

    private int Connections => ConnectionCounts[Math.Clamp(ConnectionsBox.SelectedIndex, 0, 4)];
    private int Concurrency => FileConcurrency[Math.Clamp(ConcurrencyBox.SelectedIndex, 0, 5)];
    private void SavePreferences() => _savePreferences?.Invoke(new DownloadToolPreferences { Directory = DirectoryBox.Text.Trim(), Concurrency = Concurrency, Connections = Connections });
    private void Concurrency_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || _shutdown is not null) return;
        _manager.Concurrency = Concurrency;
        SavePreferences();
        StatusText.Text = "已更新文件并发上限；调低时等待正在下载的文件结束后生效。";
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (_shutdown is not null) return;
        try
        {
            var lines = UrlsBox.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var addresses = lines.Select(line => Uri.TryCreate(line, UriKind.Absolute, out var uri) ? uri : throw new FormatException("链接格式有误，请每行填写一条完整的 HTTP / HTTPS 链接。")).ToArray();
            if (string.IsNullOrWhiteSpace(DirectoryBox.Text)) throw new FormatException("请选择保存目录。");
            var added = _manager.Add(addresses, DirectoryBox.Text.Trim(), Connections);
            UrlsBox.Clear(); SavePreferences(); Refresh();
            StatusText.Text = $"已添加 {added.Count} 项；关闭此窗口后下载继续，退出程序会取消未完成任务。";
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        { StatusText.Text = ex.Message; }
    }

    private void ChooseDirectory_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择下载保存目录" };
        if (Directory.Exists(DirectoryBox.Text)) dialog.InitialDirectory = DirectoryBox.Text;
        if (dialog.ShowDialog(this) == true) { DirectoryBox.Text = dialog.FolderName; SavePreferences(); }
    }

    private void OpenDirectory_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = DownloadList.SelectedItem is DownloadRow row ? Path.GetDirectoryName(row.Destination)! : Path.GetFullPath(DirectoryBox.Text.Trim());
            if (!Directory.Exists(directory)) throw new IOException("保存目录尚不存在，请先添加任务或选择其他目录。");
            Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true, ArgumentList = { directory } });
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or Win32Exception or InvalidOperationException or NotSupportedException) { StatusText.Text = ex.Message; }
    }

    private void TaskAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: DownloadRow row }) return;
        if (row.Status is HttpDownloadStatus.Downloading or HttpDownloadStatus.Queued) _manager.Pause(row.Id); else _manager.Resume(row.Id);
        Refresh();
    }
    private void CancelTask_Click(object sender, RoutedEventArgs e) { if (sender is FrameworkElement { DataContext: DownloadRow row }) _manager.Cancel(row.Id); Refresh(); }
    private void PauseAll_Click(object sender, RoutedEventArgs e) { foreach (var row in _rows) _manager.Pause(row.Id); Refresh(); }
    private void ResumeAll_Click(object sender, RoutedEventArgs e) { foreach (var row in _rows.Where(r => r.Status == HttpDownloadStatus.Paused)) _manager.Resume(row.Id); Refresh(); }
    private void ClearFinished_Click(object sender, RoutedEventArgs e) { _manager.ClearFinished(); Refresh(); }

    private void Refresh()
    {
        var snapshots = _manager.Snapshot();
        var retained = snapshots.Select(s => s.Id).ToHashSet();
        foreach (var row in _rows.Where(r => !retained.Contains(r.Id)).ToArray()) _rows.Remove(row);
        var existing = _rows.ToDictionary(r => r.Id);
        foreach (var snapshot in snapshots)
        {
            if (!existing.TryGetValue(snapshot.Id, out var row)) { row = new DownloadRow(snapshot.Id); _rows.Add(row); }
            row.Update(snapshot);
        }
        var active = snapshots.Count(s => s.Status == HttpDownloadStatus.Downloading);
        var finished = snapshots.Count(s => s.Status == HttpDownloadStatus.Completed);
        SummaryText.Text = $"{snapshots.Count} 项 · 下载 {active} · 完成 {finished} · {Size(snapshots.Sum(s => s.BytesPerSecond))}/s";
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (!_cleaned)
        {
            e.Cancel = true;
            base.OnClosing(e);
            if (_shutdown is not null) return;
            SavePreferences();
            if (_manager.HasActiveWork) { Hide(); return; }
            await ShutdownAsync();
            _ = Dispatcher.BeginInvoke(new Action(Close));
            return;
        }
        base.OnClosing(e);
    }

    public Task ShutdownAsync() => _shutdown ??= ShutdownCoreAsync();
    public ValueTask DisposeAsync() => new(ShutdownAsync());
    private async Task ShutdownCoreAsync()
    {
        IsEnabled = false; _refresh.Stop(); SavePreferences();
        if (_ownsManager) await _manager.DisposeAsync();
        _cleaned = true;
    }

    private static string Size(double bytes)
    {
        var units = new[] { "B", "KiB", "MiB", "GiB", "TiB" }; var unit = 0;
        while (bytes >= 1024 && unit < units.Length - 1) { bytes /= 1024; unit++; }
        return bytes.ToString(unit == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    private sealed class DownloadRow(Guid id) : INotifyPropertyChanged
    {
        private HttpDownloadSnapshot _snapshot = new(id, "", "", 0, -1, 0, HttpDownloadStatus.Queued, "", "");
        public Guid Id => id;
        public string Name => _snapshot.Name;
        public string Destination => _snapshot.Destination;
        public string Detail => _snapshot.Detail;
        public string Mode => _snapshot.Mode;
        public HttpDownloadStatus Status => _snapshot.Status;
        public string StatusText => Status switch
        {
            HttpDownloadStatus.Queued => "排队中", HttpDownloadStatus.Downloading => "下载中", HttpDownloadStatus.Pausing => "正在暂停",
            HttpDownloadStatus.Paused => "已暂停", HttpDownloadStatus.Canceling => "正在取消", HttpDownloadStatus.Canceled => "已取消",
            HttpDownloadStatus.Completed => "已完成", _ => "失败"
        };
        public string Size => DownloadManagerWindow.Size(_snapshot.Downloaded) + (_snapshot.Length < 0 ? " / 未知" : " / " + DownloadManagerWindow.Size(_snapshot.Length));
        public string Speed => Status == HttpDownloadStatus.Downloading ? DownloadManagerWindow.Size(_snapshot.BytesPerSecond) + "/s" : "—";
        public double Progress => _snapshot.Length > 0 ? Math.Clamp(100.0 * _snapshot.Downloaded / _snapshot.Length, 0, 100) : Status == HttpDownloadStatus.Completed ? 100 : 0;
        public bool IsIndeterminate => _snapshot.Length < 0 && Status == HttpDownloadStatus.Downloading;
        public string ActionText => Status is HttpDownloadStatus.Downloading or HttpDownloadStatus.Queued or HttpDownloadStatus.Pausing ? "暂停" : Status is HttpDownloadStatus.Failed or HttpDownloadStatus.Canceled ? "重试" : Status == HttpDownloadStatus.Completed ? "完成" : "继续";
        public bool CanAct => Status is HttpDownloadStatus.Queued or HttpDownloadStatus.Downloading or HttpDownloadStatus.Paused or HttpDownloadStatus.Failed or HttpDownloadStatus.Canceled;
        public bool CanCancel => Status is HttpDownloadStatus.Queued or HttpDownloadStatus.Downloading or HttpDownloadStatus.Pausing or HttpDownloadStatus.Paused or HttpDownloadStatus.Failed;
        public event PropertyChangedEventHandler? PropertyChanged;
        internal void Update(HttpDownloadSnapshot snapshot) { if (_snapshot == snapshot) return; _snapshot = snapshot; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("")); }
    }
}
