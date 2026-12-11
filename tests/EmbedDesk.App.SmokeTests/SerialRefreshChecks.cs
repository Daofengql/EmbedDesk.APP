using System.IO;
using System.Windows;
using System.Windows.Controls;
using EmbedDesk.App.Controls;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Bridging;
using EmbedDesk.Infrastructure.Diagnostics;
using EmbedDesk.Infrastructure.Connections;
using EmbedDesk.Infrastructure.Serial;
using static EmbedDesk.App.SmokeTests.WorkspaceStateChecks;

namespace EmbedDesk.App.SmokeTests;

internal static class SerialRefreshChecks
{
    public static async Task RunAsync()
    {
        await StandaloneAsync();
        await VirtualPairsAsync();
        var directory = Path.Combine(Path.GetTempPath(), "EmbedDesk-PortEvents-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var source = new ChangingSerialService();
            source.SetPorts("COM41");
            await using var remote = new RemoteSerialClient();
            await using var vm = new MainWindowViewModel(new CountingTransportService(), source, new FakeBridge(), remote, remoteSettingsDirectory: directory);
            await vm.ScanSerialPortsCommand.ExecuteAsync(null);
            var workspace = new DebugAssistantWorkspace { DataContext = vm };
            var pid = (PidDebugView)workspace.AddPidSession()!.Owner;
            var camera = (CameraDebugView)workspace.AddCameraSession()!.Owner;
            var endpoint = new DebugToolEndpoint(DebugToolTransport.Serial, "127.0.0.1", 9000, new() { PortName = "COM41", BaudRate = 230400 });
            pid.ConnectionPanel.ApplyEndpoint(endpoint);
            camera.ConnectionPanel.ApplyEndpoint(endpoint);
            var editor = new DebugSessionDialog(vm, DebugSessionKind.Serial, endpoint);
            var stack = new StackPanel(); stack.Children.Add(editor); stack.Children.Add(workspace);
            var window = new Window { Content = stack, Width = 1100, Height = 850, Title = "Serial device event checks" };
            var sharing = new SharedServiceEditorWindow(defaultKind: SharedServiceKind.Serial, devices: vm.Connections.LocalSerialDevices);
            window.Show();
            sharing.Show();
            try
            {
                await Task.Delay(350);
                var row = vm.SerialPorts.Single();
                source.SetPorts("COM41", "COM42");
                await UntilAsync(() => HasPort(pid.ConnectionPanel, "COM42") && HasPort(camera.ConnectionPanel, "COM42")
                    && ((ComboBox)editor.FindName("PortBox")).Items.Cast<SerialPortRowViewModel>().Any(port => port.PortName == "COM42"));
                Require(((ComboBox)sharing.FindName("PortName")).Items.Cast<SerialPortRowViewModel>().Any(port => port.PortName == "COM42"),
                    "The connection center's shared serial editor follows device changes while open");
                Require(ReferenceEquals(row, vm.SerialPorts[0]), "An unchanged serial row keeps its identity during device insertion");
                Require(pid.ConnectionPanel.CaptureEndpoint().Serial is { PortName: "COM41", BaudRate: 230400 }
                    && editor.ReadEndpoint().Serial is { PortName: "COM41", BaudRate: 230400 },
                    "Embedded PID/camera panels and the edit dialog refresh without losing selection or baud rate");
                source.SetPorts("COM42");
                await UntilAsync(() => vm.SerialPorts.Count == 1 && vm.SerialPorts[0].PortName == "COM42");
                await Task.Delay(350);
                Require(pid.ConnectionPanel.CaptureEndpoint().Serial?.PortName == "COM41", "Removing a device keeps the tool's selected offline endpoint editable");
                Require(editor.ReadEndpoint().Serial?.PortName == "COM41", "Removing a device keeps the dialog's selected offline endpoint editable: " + editor.ReadEndpoint().Serial?.PortName);
                Require(((ComboBox)sharing.FindName("PortName")).SelectedItem is SerialPortRowViewModel { PortName: "COM41", IsAvailable: false },
                    "The shared serial editor retains and marks its offline device");
                var portEditor = (ComboBox)editor.FindName("PortBox");
                portEditor.Text = "COM99";
                source.SetPorts("COM41", "COM42");
                await UntilAsync(() => vm.SerialPorts.Count == 2);
                await Task.Delay(600);
                Require(editor.ReadEndpoint().Serial?.PortName == "COM99", "Device refresh preserves a manually typed port name");
                var scans = source.Scans;
                await Task.Delay(600);
                Require(source.Scans == scans, "Workspace notifications settle without a scan-notify-scan loop");
                Require(source.ChannelCount == 0 && !workspace.HasActiveWork, "Device refresh never opens a serial channel");
                await workspace.ShutdownAsync();
            }
            finally { await workspace.ShutdownAsync(); sharing.Close(); window.Close(); }
            await vm.DisposeAsync();
            Require(source.Subscribers == 0, "Disposing the workspace removes the underlying device notification subscription");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task VirtualPairsAsync()
    {
        var source = new ChangingSerialService();
        var pair = VirtualSerialPair.CreateUsbIpTarget("COM101", "ED000001");
        IReadOnlyList<VirtualSerialPair> pairs = [pair];
        var service = new DeviceRemoteService("test", "0123456789AB", new() { Id = "serial-test", Name = "test", Kind = SharedServiceKind.Serial, PortName = "COM41", Enabled = true });
        var window = new RemoteSerialUseWindow([service], null, serialService: source, scanPairs: () => pairs);
        window.Show();
        try
        {
            await window.ScanTask;
            ((ComboBox)window.FindName("UsageMode")).SelectedIndex = 1;
            pairs = [pair, VirtualSerialPair.CreateUsbIpTarget("COM102", "ED000002")];
            source.SetPorts("COM101", "COM102");
            await UntilAsync(() => ((ComboBox)window.FindName("PairBox")).Items.Count == 2);
            Require(window.SelectedPair == pair, "System device events refresh virtual COM pairs without changing the selected mapping");
            pairs = [];
            source.SetPorts();
            await UntilAsync(() => window.SelectedPair?.Problem.Length > 0);
            Require(!((Button)window.FindName("UseSerialButton")).IsEnabled, "A removed virtual COM pair stays selected and blocks mapping until available");
            window.Width = 560; window.Height = 580;
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-virtual-pair-offline.png");
            pairs = [pair];
            source.SetPorts("COM101");
            await UntilAsync(() => window.SelectedPair == pair);
            Require(((Button)window.FindName("UseSerialButton")).IsEnabled, "Reappearing virtual COM pairs become available without a manual refresh");
        }
        finally { window.Close(); }
        Require(source.Subscribers == 0, "The virtual COM dialog unsubscribes device events when closed");
    }

    private static async Task StandaloneAsync()
    {
        var source = new ChangingSerialService();
        source.SetPorts("COM41");
        var panel = new DebugToolConnectionPanel(); panel.Initialize(source);
        var window = new Window { Content = panel, Width = 800, Height = 300, Title = "Standalone serial events" };
        window.Show();
        try
        {
            await UntilAsync(() => HasPort(panel, "COM41"));
            panel.ApplyEndpoint(new(DebugToolTransport.Serial, "127.0.0.1", 9000, new() { PortName = "COM41", BaudRate = 250000 }));
            var scans = source.Scans;
            for (var index = 0; index < 10; index++) source.SetPorts("COM41", "COM42");
            await UntilAsync(() => HasPort(panel, "COM42"));
            Require(source.Scans == scans + 1 && panel.CaptureEndpoint().Serial?.BaudRate == 250000,
                "Standalone tool panels debounce device events and retain a custom baud rate");
            source.SetPorts("COM42");
            window.Content = null;
            await UntilAsync(() => source.Subscribers == 0);
            scans = source.Scans;
            await Task.Delay(450);
            Require(source.Scans == scans, "Unloading a tool cancels its pending refresh and unsubscribes device events");
            window.Content = panel;
            await UntilAsync(() => source.Subscribers == 1 && source.Scans > scans);
            Require(panel.CaptureEndpoint().Serial?.PortName == "COM41", "Reloading the panel refreshes devices while retaining an offline selection");
        }
        finally { window.Close(); }
    }

    private static bool HasPort(DebugToolConnectionPanel panel, string name) => ((ComboBox)panel.FindName("PortBox")).Items.Cast<SerialPortDescriptor>().Any(port => port.PortName == name);
    private static async Task UntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (!predicate()) { if (DateTime.UtcNow >= deadline) throw new TimeoutException("Serial notification did not reach the UI."); await Task.Delay(30); }
    }
}
