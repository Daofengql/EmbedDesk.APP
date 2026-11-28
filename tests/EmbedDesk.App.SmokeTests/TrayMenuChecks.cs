using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Mcp;
using Forms = System.Windows.Forms;

namespace EmbedDesk.App.SmokeTests;

internal static class TrayMenuChecks
{
    internal static async Task RunAsync(MainWindowViewModel model)
    {
        await using var isolation = new RelayTrafficIsolation(model);
        await model.InitializeAsync();
        await model.Connections.StopAsync();
        var serial = model.AddSerialSession();
        serial.SelectedSerialPort = serial.SerialPorts.Single(port => port.PortName == "COM7");
        await serial.OpenSelectedSerialCommand.ExecuteAsync(null);
        model.AppSettings.Update(settings => settings.Mcp = new McpServerSettings { Enabled = false, Port = FreePort() });
        var main = new MainWindow(model);
        main.Show();
        await Task.Delay(100);
        TrayContextMenu? menu = null;
        try
        {
            main.HideToTray();
            menu = main.TrayMenu!;
            Require(serial.IsOpen && !main.IsVisible, "Hiding to tray preserves the active serial session");
            var workArea = Forms.Screen.PrimaryScreen!.WorkingArea;
            menu.Show(new(workArea.Right - 8, workArea.Bottom - 8), Forms.ToolStripDropDownDirection.AboveLeft);
            await Task.Delay(150);
            Require(menu.Visible && workArea.Contains(menu.Bounds), "The complete tray menu stays inside the screen work area");
            Require(!menu.ActionItem(TrayMenuAction.CopyDeviceId).Enabled, "Copy device ID stays disabled until the node has an actual ID");
            Require(menu.ActionItem(TrayMenuAction.McpServer).Text == "启用 MCP 服务",
                "The tray exposes the MCP quick toggle in its disabled state");
            Capture(menu, "embeddesk-tray-offline.png");
            // Synthetic online state is used only for this rendered menu screenshot.
            menu.UpdateState(new(true, 2, 3, "ABCDEF012345", false, false, false));
            menu.ActionItem(TrayMenuAction.NewLocalShell).Select();
            Capture(menu, "embeddesk-tray-online.png");
            Require(menu.ActionItem(TrayMenuAction.ConnectionCenter).Text.Contains("3 项待授权", StringComparison.Ordinal)
                && menu.ActionItem(TrayMenuAction.CopyDeviceId).Enabled, "The tray exposes pending approvals and enables a valid device ID");
            menu.Close();
            menu.Show(new(workArea.Left + 8, workArea.Top + 8));
            await Task.Delay(100);
            Require(!menu.ActionItem(TrayMenuAction.CopyDeviceId).Enabled
                && menu.ActionItem(TrayMenuAction.ConnectionCenter).Text == "连接中心", "Reopening the menu refreshes stale status from the live model");
            Capture(menu, "embeddesk-tray-top-left.png");
            menu.Close();
            menu.ActionItem(TrayMenuAction.McpServer).PerformClick();
            await UntilAsync(() => menu.ActionItem(TrayMenuAction.McpServer).Text == "停止 MCP 服务");
            Require(model.McpSettings.Enabled,
                "The tray starts and persists the local MCP service");
            Require(serial.IsOpen, "Starting MCP from the tray keeps the active serial session");
            menu.ActionItem(TrayMenuAction.McpServer).PerformClick();
            await UntilAsync(() => menu.ActionItem(TrayMenuAction.McpServer).Text == "启用 MCP 服务");
            Require(!model.McpSettings.Enabled && serial.IsOpen,
                "The tray stops and persists the local MCP service without closing debug sessions");
            menu.Close();

            var remote = model.RemoteDebug!;
            var shellCount = remote.LocalShells.Count;
            menu.ActionItem(TrayMenuAction.NewLocalShell).PerformClick();
            await UntilAsync(() => main.IsVisible && remote.LocalShells.Count == shellCount + 1);
            var shell = remote.SelectedLocalShell!;
            Require(model.AppSettings.Snapshot().LastWorkspaceIndex == 2 && remote.IsLocalShellSelected && serial.IsOpen,
                "New local Shell opens one independent remote-workspace tab without interrupting serial");
            await remote.CloseLocalShellAsync(shell);

            main.HideToTray();
            Require(ReferenceEquals(main.TrayMenu, menu), "Repeated tray hides reuse one menu and notification icon");
            menu.ActionItem(TrayMenuAction.DebugAssistant).PerformClick();
            await UntilAsync(() => main.IsVisible && model.AppSettings.Snapshot().LastWorkspaceIndex == 1);
            Require(ReferenceEquals(model.SelectedSerialSession, serial) && serial.IsOpen, "The debugging shortcut returns to the existing session");

            model.Connections.Approvals.Add(new("tray-check", "ABCDEF012345"));
            main.HideToTray();
            menu.Show(new(workArea.Right - 8, workArea.Bottom - 8), Forms.ToolStripDropDownDirection.AboveLeft);
            Require(menu.ActionItem(TrayMenuAction.ConnectionCenter).Text.Contains("1 项待授权", StringComparison.Ordinal),
                "Pending approvals appear in the real tray opening path");
            menu.ActionItem(TrayMenuAction.ConnectionCenter).PerformClick();
            await UntilAsync(() => main.IsVisible && model.AppSettings.Snapshot().LastWorkspaceIndex == 0);
            model.Connections.Approvals.Clear();

            await CheckToolReuseAsync<DownloadManagerWindow>(TrayMenuAction.Downloads);
            await CheckToolReuseAsync<LanFileShareWindow>(TrayMenuAction.LanFiles);
            await CheckToolReuseAsync<LogWindow>(TrayMenuAction.Logs);
            main.HideToTray();
            menu.ActionItem(TrayMenuAction.ShowWindow).PerformClick();
            await UntilAsync(() => main.IsVisible);
            Require(serial.IsOpen && model.SelectedSerialSession == serial, "Show window preserves live sessions and the selected serial tab");

            // Exercise the same exit action against this isolated smoke window.
            await serial.CloseAsync();
            main.HideToTray();
            menu.ActionItem(TrayMenuAction.Exit).PerformClick();
            await UntilAsync(() => menu.IsDisposed);
            Require(!main.IsVisible && main.TrayMenu is null, "Exiting disposes the tray menu and notification icon");

            async Task CheckToolReuseAsync<T>(TrayMenuAction action) where T : Window
            {
                main.HideToTray();
                menu.ActionItem(action).PerformClick();
                await UntilAsync(() => main.OwnedWindows.OfType<T>().Count() == 1);
                var window = main.OwnedWindows.OfType<T>().Single();
                window.Hide();
                main.HideToTray();
                menu.ActionItem(action).PerformClick();
                await UntilAsync(() => window.IsVisible);
                Require(main.OwnedWindows.OfType<T>().Count() == 1 && serial.IsOpen,
                    $"{action} restores its existing window and keeps the active session");
                window.Close();
            }
        }
        finally
        {
            menu?.Close();
            if (main.TrayMenu is not null) main.Close();
        }
    }

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }
    private static void Capture(TrayContextMenu menu, string name)
    {
        using var bitmap = new System.Drawing.Bitmap(menu.Width, menu.Height);
        menu.DrawToBitmap(bitmap, new System.Drawing.Rectangle(0, 0, menu.Width, menu.Height));
        var path = Path.Combine(Path.GetTempPath(), name);
        bitmap.Save(path, ImageFormat.Png);
        Console.WriteLine("UI SCREENSHOT " + path);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Tray shortcut did not complete");
            await Task.Delay(40);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }
}
