using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using EmbedDesk.App.ViewModels;
using Microsoft.Win32;

namespace EmbedDesk.App;

public partial class LogWindow : Window
{
    private readonly ObservableCollection<LogEntryViewModel> _rows = [];
    private readonly ObservableCollection<string> _categories = ["全部模块"];
    private readonly ListCollectionView _view;
    private ObservableCollection<LogEntryViewModel>? _source;
    private bool _paused;

    public LogWindow()
    {
        InitializeComponent();
        _view = new ListCollectionView(_rows) { Filter = Matches };
        LogGrid.ItemsSource = _view;
        CategoryBox.ItemsSource = _categories;
        CategoryBox.SelectedIndex = 0;
        KindBox.ItemsSource = new[] { "全部类型", "错误", "已连接", "已断开", "状态", "信息", "接收", "发送" };
        KindBox.SelectedIndex = 0;
        DataContextChanged += (_, _) => AttachSource();
        Closed += (_, _) => { if (_source is not null) _source.CollectionChanged -= SourceChanged; };
        WindowTheme.ApplyDarkTitleBar(this);
        UpdateCount();
    }

    private void AttachSource()
    {
        if (_source is not null) _source.CollectionChanged -= SourceChanged;
        _source = (DataContext as MainWindowViewModel)?.Logs;
        if (_source is not null) _source.CollectionChanged += SourceChanged;
        Synchronize();
    }

    private void SourceChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!_paused)
        {
            if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems is not null)
                for (var i = 0; i < e.NewItems.Count; i++)
                {
                    var row = (LogEntryViewModel)e.NewItems[i]!;
                    AddCategory(row);
                    _rows.Insert(e.NewStartingIndex + i, row);
                }
            else if (e.Action == NotifyCollectionChangedAction.Remove && e.OldItems is not null)
                foreach (LogEntryViewModel row in e.OldItems) _rows.Remove(row);
            else Synchronize();
        }
        UpdateCount();
    }

    private void Synchronize()
    {
        _rows.Clear();
        foreach (var row in _source ?? []) { AddCategory(row); _rows.Add(row); }
        UpdateCount();
    }

    private void AddCategory(LogEntryViewModel row)
    {
        if (!_categories.Contains(row.Category)) _categories.Add(row.Category);
    }

    private bool Matches(object value)
    {
        var row = (LogEntryViewModel)value;
        return (CategoryBox.SelectedIndex <= 0 || row.Category == CategoryBox.SelectedItem as string)
            && (KindBox.SelectedIndex <= 0 || row.KindLabel == KindBox.SelectedItem as string)
            && (string.IsNullOrWhiteSpace(SearchBox.Text) || row.FullText.Contains(SearchBox.Text.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (_view is null) return;
        _view.Refresh();
        UpdateCount();
    }

    private void UpdateCount()
    {
        if (_view is null) return;
        CountText.Text = $"显示 {_view.Count} 条 / 当前保留 {_source?.Count ?? 0} 条" + (_paused ? " · 已暂停显示，后台仍在记录" : " · 实时更新");
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        _paused = !_paused;
        PauseButton.Content = _paused ? "恢复显示" : "暂停显示";
        if (!_paused) Synchronize();
        UpdateCount();
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        _source?.Clear();
        _rows.Clear();
        DetailsBox.Clear();
        UpdateCount();
    }

    private void Log_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        DetailsBox.Text = (LogGrid.SelectedItem as LogEntryViewModel)?.FullText ?? string.Empty;

    internal string ExportText() => string.Join(Environment.NewLine, _view.Cast<LogEntryViewModel>().Select(row => row.FullText));

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        var selected = LogGrid.SelectedItems.Cast<LogEntryViewModel>().OrderByDescending(row => row.Timestamp).ToArray();
        var text = selected.Length == 0 ? ExportText() : string.Join(Environment.NewLine, selected.Select(row => row.FullText));
        if (text.Length == 0) return;
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.COMException) { CountText.Text = "剪贴板正忙，请重试。"; }
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Title = "导出当前筛选日志", Filter = "文本日志 (*.log)|*.log", FileName = $"EmbedDesk-{DateTime.Now:yyyyMMdd-HHmmss}.log" };
        if (dialog.ShowDialog(this) != true) return;
        try { File.WriteAllText(dialog.FileName, ExportText(), new UTF8Encoding(false)); CountText.Text = "已导出当前筛选日志。"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { CountText.Text = $"导出失败：{ex.Message}"; }
    }
}
