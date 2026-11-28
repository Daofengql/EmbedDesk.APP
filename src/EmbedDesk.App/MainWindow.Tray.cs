using System.Runtime.InteropServices;
using System.Windows;
using EmbedDesk.App.ViewModels;
using Forms = System.Windows.Forms;

namespace EmbedDesk.App;

public partial class MainWindow
{
    private Forms.NotifyIcon? _tray;
    private System.Drawing.Icon? _trayIcon;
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
                ShowWorkspaceFromTray(0);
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
        TrayMenu?.UpdateState(new(model.Connections.IsOnline,
            model.Connections.Peers.Count, model.Connections.Approvals.Count, model.Connections.Node.DeviceId));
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
