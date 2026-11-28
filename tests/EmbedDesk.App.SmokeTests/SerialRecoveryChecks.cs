using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using EmbedDesk.App.Controls;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Bridging;
using EmbedDesk.Infrastructure.Networking;
using EmbedDesk.Infrastructure.Serial;

namespace EmbedDesk.App.SmokeTests;

internal static class SerialRecoveryChecks
{
    public static async Task RunAsync()
    {
        var ports = new Ports();
        var recovery = new Recovery(ports);
        using var settings = new TemporarySettingsDirectory();
        using var shared = new SharedSerialPortService(ports);
        await using var remote = new RemoteSerialClient();
        await using var vm = new MainWindowViewModel(new TcpUdpTransportService(), shared, new FakeBridge(), remote,
            remoteSettingsDirectory: settings.DirectoryPath, serialPortAccessRecovery: recovery);
        await vm.InitializeAsync();
        var first = vm.AddSerialSession();
        var window = new MainWindow(vm); ((TabControl)window.FindName("MainWorkspaceTabs")).SelectedIndex = 1;
        window.Show();
        try
        {
            Require(!first.ForceOpenSerialCommand.CanExecute(null), "Force release is unavailable before an access-denied failure");
            await first.OpenSelectedSerialCommand.ExecuteAsync(null);
            Require(first.CanForceOpenSerial && !first.IsOpen && ports.Channels.Last().Disposed,
                "An access-denied local open offers recovery after disposing the failed channel");
            window.UpdateLayout();
            var view = Descendants<SerialWorkspace>(window).Single(item => item.DataContext == first);
            var button = (Button)view.FindName("ForceOpenButton");
            Require(button.IsVisible && button.IsEnabled && recovery.Inspections == 0, "Failed connection exposes a deliberate recovery action without scanning or releasing automatically");
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-serial-recovery-entry.png");
            window.Width = 1080; window.Height = 680;
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-serial-recovery-entry-small.png");
            Require(button.TransformToAncestor(window).TransformBounds(new Rect(button.RenderSize)).Right <= window.ActualWidth,
                "Recovery action stays inside the minimum-size main window");

            await WithDialogAsync(first, async dialog =>
            {
                var confirm = (Button)dialog.FindName("ReleaseButton");
                Require(!confirm.IsEnabled && ((Button)dialog.FindName("CancelButton")).IsDefault,
                    "Risk dialog starts with release disabled and Cancel as its default action");
                Require(((TextBlock)dialog.FindName("RiskText")).Text.Contains("烧录") && ((ItemsControl)dialog.FindName("OwnersList")).Items.Count == 2,
                    "Risk dialog identifies the owner programs and explains interrupted flashing");
                confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Require(dialog.IsVisible && recovery.Releases == 0, "Unchecked acknowledgement cannot invoke release even through the click handler");
                await FileWorkspaceChecks.CaptureAsync(dialog, "embeddesk-serial-recovery-warning.png");
                dialog.DialogResult = false;
            });
            Require(recovery.Releases == 0 && recovery.LastAttempt!.Disposed && !first.IsOpen && first.CanForceOpenSerial,
                "Canceling recovery disposes inspection references, retains retry and never closes a foreign handle");

            var second = vm.AddSerialSession();
            await second.OpenSelectedSerialCommand.ExecuteAsync(null);
            var otherChannel = ports.Channels.Last();
            vm.SelectedSerialSession = first;
            ports.BeforeSuccessfulOpen = () => Require(recovery.LastAttempt?.Disposed == true,
                "Inspection duplicates are closed before retrying the exclusive COM open");
            await WithDialogAsync(first, dialog =>
            {
                ((CheckBox)dialog.FindName("RiskAcknowledged")).IsChecked = true;
                var confirm = (Button)dialog.FindName("ReleaseButton");
                Require(confirm.IsEnabled, "Acknowledging the risk enables the explicit release button");
                confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                return Task.CompletedTask;
            });
            ports.BeforeSuccessfulOpen = null;
            Require(recovery.Releases == 1 && first.IsOpen && !first.CanForceOpenSerial && second.IsOpen && !otherChannel.Disposed,
                "Confirmed recovery retries the connection and preserves the other serial session");
            await first.CloseAsync();

            ports.Denied = true;
            await first.OpenSelectedSerialCommand.ExecuteAsync(null);
            recovery.Errors = ["Test protected handle"];
            await WithDialogAsync(first, ConfirmAsync);
            Require(!first.IsOpen && first.ConnectionError.Contains("Test protected handle") && recovery.LastAttempt!.Disposed,
                "Partial release errors stay visible and are never reported as a successful connection");
            recovery.Errors = [];

            recovery.NoOwners = true;
            var releases = recovery.Releases;
            await first.ForceOpenSerialCommand.ExecuteAsync(null);
            Require(recovery.Releases == releases && first.ConnectionError.Contains("未找到可释放") && recovery.LastAttempt!.Disposed,
                "Unknown or protected ownership cannot trigger an unreviewed release");
            recovery.NoOwners = false;

            shared.SetSharedPorts(["COM3"]);
            await vm.ScanSerialPortsCommand.ExecuteAsync(null);
            Require(!first.CanForceOpenSerial && !first.ForceOpenSerialCommand.CanExecute(null), "Shared reservations cannot be overridden by recovery");
            shared.SetSharedPorts([]);
            await vm.ScanSerialPortsCommand.ExecuteAsync(null);

            first.SelectedSerialPort = first.SerialPorts.Single(port => port.PortName == "COM7");
            await first.OpenSelectedSerialCommand.ExecuteAsync(null);
            Require(!first.CanForceOpenSerial && second.IsOpen && !otherChannel.Disposed,
                "Application-owned COM ports retain their normal tab arbitration");
            first.SelectedSerialPort = first.SerialPorts.Single(port => port.PortName == "COM3");

            ports.OpenFailure = new IOException("Test disconnected device");
            await first.OpenSelectedSerialCommand.ExecuteAsync(null);
            Require(!first.CanForceOpenSerial, "Ordinary driver and device errors do not enable force release");
            ports.OpenFailure = null;
            await first.OpenSelectedSerialCommand.ExecuteAsync(null);
            await WithDialogAsync(first, async dialog =>
            {
                await vm.CloseSerialSessionAsync(first);
                Require(!dialog.IsVisible, "Closing a recovering tab dismisses its confirmation and waits for cleanup");
            });
            Require(recovery.Releases == releases && recovery.LastAttempt!.Disposed && second.IsOpen,
                "Closing during confirmation cancels release and leaves other connections running");

            await CheckNativeValidationAsync();
        }
        finally { window.Close(); }
        Console.WriteLine("PASS serial access recovery checks");
    }

    private static Task ConfirmAsync(SerialPortRecoveryWindow dialog)
    {
        ((CheckBox)dialog.FindName("RiskAcknowledged")).IsChecked = true;
        ((Button)dialog.FindName("ReleaseButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        return Task.CompletedTask;
    }

    private static async Task WithDialogAsync(SerialSessionViewModel session, Func<SerialPortRecoveryWindow, Task> act)
    {
        var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += async (_, _) =>
        {
            if (Application.Current.Windows.OfType<SerialPortRecoveryWindow>().FirstOrDefault() is not { } dialog) return;
            timer.Stop();
            try { await act(dialog); handled.TrySetResult(); }
            catch (Exception ex) { if (dialog.IsVisible) dialog.DialogResult = false; handled.TrySetException(ex); }
        };
        timer.Start();
        try
        {
            await session.ForceOpenSerialCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(15));
            await handled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { timer.Stop(); }
    }

    private static async Task CheckNativeValidationAsync()
    {
        var native = new WindowsSerialPortAccessRecovery();
        try { await native.InspectAsync("REMOTE:1"); throw new InvalidOperationException("Remote inspection was accepted"); }
        catch (ArgumentException) { Require(true, "Native recovery rejects remote and arbitrary device paths"); }
        try { await native.InspectAsync("COM999999999"); throw new InvalidOperationException("Missing COM was accepted"); }
        catch (IOException) { Require(true, "Missing COM devices produce a real native lookup error"); }
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine($"PASS {message}");
    }

    private sealed class Recovery(Ports ports) : ISerialPortAccessRecovery
    {
        public int Inspections { get; private set; }
        public int Releases { get; private set; }
        public bool NoOwners { get; set; }
        public string[] Errors { get; set; } = [];
        public Attempt? LastAttempt { get; private set; }
        public Task<ISerialPortRecoveryAttempt> InspectAsync(string portName, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested(); Inspections++;
            LastAttempt = new Attempt(this, ports, portName, NoOwners ? [] : [new(1234, "serial-monitor.exe", 1), new(5678, "firmware-tool-with-a-long-program-name.exe", 1)]);
            return Task.FromResult<ISerialPortRecoveryAttempt>(LastAttempt);
        }
        public sealed class Attempt(Recovery recovery, Ports ports, string portName, IReadOnlyList<SerialPortLockOwner> owners) : ISerialPortRecoveryAttempt
        {
            public string PortName => portName;
            public IReadOnlyList<SerialPortLockOwner> Owners => owners;
            public bool Disposed { get; private set; }
            public Task<SerialPortReleaseResult> ReleaseAsync(CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested(); recovery.Releases++;
                if (recovery.Errors.Length == 0) ports.Denied = false;
                return Task.FromResult(new SerialPortReleaseResult(1, recovery.Errors));
            }
            public void Dispose() => Disposed = true;
        }
    }
    private sealed class Ports : ISerialPortService
    {
        public bool Denied { get; set; } = true;
        public Exception? OpenFailure { get; set; }
        public Action? BeforeSuccessfulOpen { get; set; }
        public List<Channel> Channels { get; } = [];
        public Task<IReadOnlyList<SerialPortDescriptor>> ScanAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SerialPortDescriptor>>([new("COM3", "Test UART", null, null), new("COM7", "Other UART", null, null)]);
        public ISerialPortChannel CreateChannel(SerialPortSettings settings)
        {
            var channel = new Channel(this, settings); Channels.Add(channel); return channel;
        }
    }
    private sealed class Channel(Ports ports, SerialPortSettings settings) : ISerialPortChannel
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public SerialPortSettings Settings => settings;
        public bool IsOpen { get; private set; }
        public bool Disposed { get; private set; }
        public event EventHandler<ReadOnlyMemory<byte>>? DataReceived { add { } remove { } }
        public Task OpenAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (settings.PortName == "COM3")
            {
                if (ports.OpenFailure is not null) throw ports.OpenFailure;
                if (ports.Denied) throw new UnauthorizedAccessException("Test COM access denied");
                ports.BeforeSuccessfulOpen?.Invoke();
            }
            IsOpen = true; return Task.CompletedTask;
        }
        public Task CloseAsync(CancellationToken cancellationToken = default) { IsOpen = false; return Task.CompletedTask; }
        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() { Disposed = true; IsOpen = false; return ValueTask.CompletedTask; }
    }
}
