using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using EmbedDesk.App.ViewModels;
using Forms = System.Windows.Forms;

namespace EmbedDesk.App;

public partial class MainWindow
{
    private Forms.NotifyIcon? _tray;
    private System.Drawing.Icon? _trayIcon;
    private bool _mcpToggleBusy;
    private bool _balloonOpensConnectionCenter;
    internal TrayContextMenu? TrayMenu { get; private set; }

    internal void HideToTray()
    {
        if (_tray is null)
        {
            using var resource = Application.GetResourceStream(new Uri("pack://application:,,,/EmbedDesk.App;component/Assets/embeddesk.ico"))!.Stream;
            _trayIcon = new System.Drawing.Icon(resource);
            TrayMenu = new TrayContextMenu(_trayIcon, action =>
                Dispatcher.BeginInvoke(new Action(() => RunTrayAction(action))));
            TrayMenu.Opening += (_, _) => RefreshTrayMenu();
            _tray = new Forms.NotifyIcon { Icon = _trayIcon, Text = "EmbedDesk", ContextMenuStrip = TrayMenu };
            _tray.DoubleClick += (_, _) => Dispatcher.BeginInvoke(new Action(RestoreFromTray));
            _tray.BalloonTipClicked += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_balloonOpensConnectionCenter) ShowWorkspaceFromTray(0);
                else RestoreFromTray();
            }));
        }
        RefreshTrayMenu();
        _tray.Visible = true;
        Hide();
    }

    internal void RestoreFromTray()
    {
        TrayMenu?.Close();
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    internal void RefreshTrayMenu()
    {
        if (DataContext is not MainWindowViewModel model) return;
        var mcpSettings = model.McpSettings;
        TrayMenu?.UpdateState(new(model.Connections.IsOnline,
            model.Connections.Peers.Count, model.Connections.Approvals.Count, model.Connections.Node.DeviceId,
            mcpSettings.Enabled, _mcp.IsRunning, _mcpToggleBusy));
    }

    private void ShowWorkspaceFromTray(int index)
    {
        if (DataContext is MainWindowViewModel { RemoteDebug: { } remote })
        {
            remote.IsLocalShellFullscreen = false;
            if (remote.SelectedSession is { } session) session.IsTerminalFullscreen = false;
            if (remote.SelectedDesktop is { } desktop) desktop.IsFullscreen = false;
        }
        MainWorkspaceTabs.SelectedIndex = index;
        RestoreFromTray();
    }

    private void RunTrayAction(TrayMenuAction action)
    {
        if (_closing || _cleanupComplete || DataContext is not MainWindowViewModel model) return;
        if (!IsEnabled)
        {
            RestoreFromTray();
            OwnedWindows.Cast<Window>().LastOrDefault(window => window.IsVisible)?.Activate();
            return;
        }
        switch (action)
        {
            case TrayMenuAction.ShowWindow:
                RestoreFromTray();
                break;
            case TrayMenuAction.ConnectionCenter:
                ShowWorkspaceFromTray(0);
                break;
            case TrayMenuAction.DebugAssistant:
                ShowWorkspaceFromTray(1);
                break;
            case TrayMenuAction.NewLocalShell:
                ShowWorkspaceFromTray(2);
                model.RemoteDebug?.AddLocalShell();
                break;
            case TrayMenuAction.McpServer:
                _ = ToggleMcpFromTrayAsync(model);
                break;
            case TrayMenuAction.CopyDeviceId:
                if (string.IsNullOrWhiteSpace(model.Connections.Node.DeviceId)) return;
                try { Clipboard.SetText(model.Connections.Node.DeviceId); }
                catch (COMException)
                {
                    RestoreFromTray();
                    MessageBox.Show(this, "剪贴板暂时被占用，请稍后重试。", "复制设备 ID", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                break;
            case TrayMenuAction.Downloads:
            case TrayMenuAction.LanFiles:
                RestoreFromTray();
                NetworkToolsArea.OpenTool(action == TrayMenuAction.Downloads ? "Downloads" : "LanFiles");
                break;
            case TrayMenuAction.Settings:
                RestoreFromTray();
                ShowSettings();
                break;
            case TrayMenuAction.Logs:
                RestoreFromTray();
                ShowLogs();
                break;
            case TrayMenuAction.Exit:
                RestoreFromTray();
                _explicitExit = true;
                Close();
                break;
        }
    }

    private async Task ToggleMcpFromTrayAsync(MainWindowViewModel model)
    {
        if (_mcpToggleBusy) return;
        _mcpToggleBusy = true;
        RefreshTrayMenu();
        var enable = !_mcp.IsRunning;
        try
        {
            var settings = model.McpSettings;
            settings.Enabled = enable;
            model.AppSettings.Update(document => document.Mcp = settings);
            model.AppSettings.SaveNow();
            await _mcp.ApplySettingsAsync(settings);
            if (enable && !_mcp.IsRunning)
                throw new InvalidOperationException(_mcp.LastError ?? "MCP 服务未能启动。");
            ShowTrayNotification("MCP 自动化", enable
                ? $"MCP 服务已启动：{_mcp.Endpoint ?? "正在监听本机回环地址"}"
                : "MCP 服务已停止，现有调试会话保持不变。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception or System.Net.Sockets.SocketException)
        {
            ShowTrayNotification("MCP 服务切换失败", ex.Message);
        }
        finally
        {
            _mcpToggleBusy = false;
            RefreshTrayMenu();
        }
    }

    private void ShowTrayNotification(string title, string text)
    {
        _balloonOpensConnectionCenter = false;
        if (_tray is null) return;
        _tray.BalloonTipTitle = title;
        _tray.BalloonTipText = text;
        _tray.ShowBalloonTip(3500);
    }
    private void DisposeTray()
    {
        _tray?.Dispose();
        _tray = null;
        TrayMenu?.Dispose();
        TrayMenu = null;
        _trayIcon?.Dispose();
        _trayIcon = null;
    }
}
