using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using EmbedDesk.App.ViewModels;
using Microsoft.Win32;

namespace EmbedDesk.App.Controls;

public partial class SerialWorkspace : UserControl
{
    private SerialSessionViewModel? _viewModel;
    private readonly BufferedTrafficPresenter _presenter;
    private bool _lastBridgeMonitorFlag;

    public SerialWorkspace()
    {
        InitializeComponent();
        _presenter = new BufferedTrafficPresenter(ReceiveText);
        RefreshReceive();
        Unloaded += (_, _) =>
        {
            if (_viewModel?.IsDisposed != true) return;
            DisposeView();
        };
        DataContextChanged += (_, _) =>
        {
            if (_viewModel is not null) _viewModel.PropertyChanged -= OnViewModelChanged;
            _viewModel = DataContext as SerialSessionViewModel;
            if (_viewModel is not null) _viewModel.PropertyChanged += OnViewModelChanged;
            _lastBridgeMonitorFlag = false;
            ApplyBridgeMonitorDisplayDefaults();
            BindBuffer();
        };
    }

    internal void DisposeView()
    {
        if (_viewModel is not null) _viewModel.PropertyChanged -= OnViewModelChanged;
        _presenter.Bind(null); Shell.Dispose();
    }
    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SerialSessionViewModel.SelectedSerialPort))
        {
            ApplyBridgeMonitorDisplayDefaults();
            BindBuffer();
        }
        else if (args.PropertyName == nameof(SerialSessionViewModel.IsBridgeMonitor))
        {
            ApplyBridgeMonitorDisplayDefaults();
            RefreshReceive();
        }
        else if (args.PropertyName is nameof(SerialSessionViewModel.SerialTextEncoding) or nameof(SerialSessionViewModel.BridgeMonitorDirectionFilter))
        {
            RefreshReceive();
        }
    }
    private void ApplyBridgeMonitorDisplayDefaults()
    {
        var isMon = _viewModel?.IsBridgeMonitor == true;
        if (isMon && !_lastBridgeMonitorFlag && ShowTime is not null && ShowSent is not null)
        {
            ShowTime.IsChecked = true;
            ShowSent.IsChecked = true;
        }
        _lastBridgeMonitorFlag = isMon;
    }
    private void BindBuffer()
    {
        _presenter.Bind(_viewModel?.Terminal);
        RefreshReceive();
    }
    private void DisplayOption_Changed(object sender, RoutedEventArgs args) => RefreshReceive();
    private void EncodingSelector_SelectionChanged(object sender, SelectionChangedEventArgs args) => RefreshReceive();
    private void WordWrap_Changed(object sender, RoutedEventArgs args)
    {
        if (ReceiveText is null) return;
        ReceiveText.TextWrapping = WordWrapBox.IsChecked == true ? TextWrapping.Wrap : TextWrapping.NoWrap;
    }
    private void SendToolTab_Changed(object sender, RoutedEventArgs args)
    {
        if (SendQueueToolPane is null || ModbusDtuPane is null) return;
        var modbus = ModbusDtuToolTab.IsChecked == true;
        SendQueueToolPane.Visibility = modbus ? Visibility.Collapsed : Visibility.Visible;
        ModbusDtuPane.Visibility = modbus ? Visibility.Visible : Visibility.Collapsed;
    }
    private void RefreshReceive()
    {
        var encodingName = _viewModel?.SerialTextEncoding
            ?? EncodingSelector.SelectedItem as string
            ?? SerialEncodingCatalog.Default;
        var filter = _viewModel?.IsBridgeMonitor == true ? _viewModel.BridgeMonitorDirectionFilter : 0;
        _presenter?.Configure(
            new(HexDisplay.IsChecked == true, ShowTime.IsChecked == true, ShowSent.IsChecked == true, EncodingName: encodingName, MonitorFlowFilter: filter),
            AutoScroll.IsChecked == true);
    }
    private async void Shell_InputReceived(object? sender, string text) { if (_viewModel is not null) await _viewModel.SendShellInputAsync(text); }
    private async void SaveReceive_Click(object sender, RoutedEventArgs e)
    {
        _presenter.Flush();
        var dialog = new SaveFileDialog { Filter = "文本文件|*.txt", FileName = $"serial-{DateTime.Now:yyyyMMdd-HHmmss}.txt" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) await File.WriteAllTextAsync(dialog.FileName, ReceiveText.Text);
    }
}
