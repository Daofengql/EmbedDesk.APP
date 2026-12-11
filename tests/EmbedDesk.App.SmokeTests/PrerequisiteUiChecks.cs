using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Connections;
using EmbedDesk.Infrastructure.Diagnostics;
using EmbedDesk.Infrastructure.Serial;
using EmbedDesk.Infrastructure.SerialRouting;

namespace EmbedDesk.App.SmokeTests;

internal static class PrerequisiteUiChecks
{
    internal static async Task RunAsync()
    {
        await VerifyInstallWindowReadyAndFailureAsync();
        await VerifyRemoteSerialWindowButtonAsync();
        await VerifyRouterDiagnosticsModalAsync();
        Console.WriteLine("PASS PrerequisiteUiChecks");
    }

    private static async Task VerifyInstallWindowReadyAndFailureAsync()
    {
        var cacheDir = Path.Combine(Path.GetTempPath(), $"ed-smoke-prereq-{Guid.NewGuid():N}");
        var fakeService = new PrerequisiteInstallerService(
            () => new HttpClient(),
            new StubProcessRunner(5),
            new StubVerifier(new AuthenticodeVerifyResult(false, null, "Simulated signature check failure")),
            cacheDir,
            kind => new PrerequisiteStatus(kind, false, null, "未安装"));

        var window = new PrerequisiteInstallWindow(fakeService, PrerequisiteKind.UsbIpWin2Driver, startImmediately: false)
        {
            ShowActivated = false
        };
        window.Show();
        await Task.Delay(150);
        window.UpdateLayout();

        var noticeBanner = (Border)window.FindName("NoticeBanner");
        var localBtn = (Button)window.FindName("SelectLocalButton");
        var primaryBtn = (Button)window.FindName("PrimaryActionButton");
        var cancelBtn = (Button)window.FindName("CancelOrCloseButton");
        Require(noticeBanner.Visibility == Visibility.Visible, "usbip-win2 install dialog displays USB reset notice");
        Require(localBtn.IsVisible && localBtn.ActualWidth > 60, "Select local installer fallback button renders cleanly");
        Require(primaryBtn.IsEnabled && Equals(primaryBtn.Content, "开始下载并安装"), "Initial button shows start download action");
        Require(primaryBtn.ActualWidth > 40 && cancelBtn.ActualHeight > 20, "Action buttons render with valid geometry");
        await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-prereq-ready.png");

        var failResult = await fakeService.InstallAsync(
            PrerequisiteKind.WebView2Runtime,
            null,
            new Uri("http://127.0.0.1:1/fail.exe"),
            CancellationToken.None);
        Require(!failResult.Succeeded && failResult.ManualDownloadUrl is not null, "Unreachable WebView2 returns manual fallback URL");

        window.Close();
        try { if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, recursive: true); } catch { }
    }

    private static async Task VerifyRemoteSerialWindowButtonAsync()
    {
        var services = new[]
        {
            new DeviceRemoteService(
                "DEV-SMOKE",
                "ABCDEF012345",
                new SharedDeviceService { Kind = SharedServiceKind.Serial, Name = "COM9 · USB-SERIAL", PortName = "COM9" })
        };
        var pairs = new[] { new VirtualSerialPair("AUTO", "", "", "未检测到可用的 usbip-win2 驱动") };
        var window = new RemoteSerialUseWindow(services, pairs) { ShowActivated = false };
        window.Show();
        await Task.Delay(100);

        var usageMode = (ComboBox)window.FindName("UsageMode");
        usageMode.SelectedIndex = 1;
        await Task.Delay(120);
        window.UpdateLayout();

        var installBtn = (Button)window.FindName("InstallDriverButton");
        Require(installBtn.Visibility == Visibility.Visible, "InstallDriverButton appears when virtual serial reports missing driver");
        await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-remote-serial-prereq.png");
        window.Close();
    }

    private static async Task VerifyRouterDiagnosticsModalAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"ed-smoke-router-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        await using var engine = new SerialRouterEngine(new FakeRouterSerialService(), tempRoot, new MissingDriverVhciTransport());
        var window = new SerialRouterWindow(engine, ownsEngine: false) { ShowActivated = false };
        window.Show();
        await Task.Delay(250);

        var installUsbIpBannerBtn = (Button)window.FindName("InstallUsbIpBannerButton");
        var openDiagBtn = (Button)window.FindName("InstallUsbIpDiagButton");
        var diagLayer = (Grid)window.FindName("DiagnosticsModalLayer");
        var diagDetails = (TextBox)window.FindName("DiagDetailsBox");
        var wv2Btn = (Button)window.FindName("InstallWebView2DiagButton");

        var navPortsBtn = (Button)window.FindName("NavVirtualButton");
        navPortsBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(120);
        window.UpdateLayout();

        Require(installUsbIpBannerBtn.Visibility == Visibility.Visible, "VirtualPorts banner shows InstallUsbIpBannerButton when driver missing");
        await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-router-virtualports-missing.png");

        var diagButtons = Descendants<Button>(window).Where(b => Equals(b.Content, "驱动与环境诊断")).ToList();
        Require(diagButtons.Count == 1, "VirtualPorts banner shows updated diagnostics button");
        diagButtons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(120);
        window.UpdateLayout();

        Require(diagLayer.Visibility == Visibility.Visible, "Diagnostics modal opens cleanly");
        Require(diagDetails.Text.Contains("WebView2 运行环境：", StringComparison.Ordinal), "Diagnostics shows WebView2 status");
        Require(openDiagBtn.IsVisible, "Diagnostics shows auto-install usbip-win2 primary button");
        Require(wv2Btn is not null, "InstallWebView2DiagButton exists in modal");
        await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-router-diagnostics.png");

        window.Close();
        await Task.Delay(80);
        try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("PrerequisiteUiChecks failed: " + message);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T typed) yield return typed;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private sealed class StubProcessRunner(int exitCode) : IPrerequisiteProcessRunner
    {
        public Task<int> RunAsync(string filePath, string arguments, CancellationToken cancellationToken) =>
            Task.FromResult(exitCode);
    }

    private sealed class StubVerifier(AuthenticodeVerifyResult result) : IPrerequisiteVerifier
    {
        public AuthenticodeVerifyResult VerifyAuthenticode(string filePath) => result;
    }

    private sealed class MissingDriverVhciTransport : IVhciDriverTransport
    {
        public VirtualDriverDiagnostics ProbeDiagnostics() =>
            new(true, false, false, true, 0, "", "未检测到 usbip-win2 驱动（测试桩）。", null);
        public int Attach(string host, int tcpPort, string busId, string? serialNumber, bool once = true) => throw new NotSupportedException();
        public bool Detach(int vhciPort) => true;
        public IReadOnlyList<VhciImportedDevice> GetImportedDevices() => [];
        public string? FindComPortByUsbSerial(string serialNumber, ushort vendorId = UsbIpCdcAcmConstants.VendorId, ushort productId = UsbIpCdcAcmConstants.ProductId) => null;
        public bool TryRenameComPort(string serialNumber, string targetComPort, ushort vendorId, ushort productId, out string error)
        {
            error = "no driver";
            return false;
        }
    }

    private sealed class FakeRouterSerialService : ISerialPortService
    {
        public Task<IReadOnlyList<SerialPortDescriptor>> ScanAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SerialPortDescriptor>>([]);
        public ISerialPortChannel CreateChannel(SerialPortSettings settings) => throw new NotSupportedException();
    }
}
