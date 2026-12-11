using System.IO;
using System.IO.Ports;
using System.Windows;
using EmbedDesk.App.Controls;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Bridging;
using EmbedDesk.Infrastructure.Diagnostics;

namespace EmbedDesk.App.SmokeTests;

internal static class WorkspaceStateChecks
{
    private static readonly string[] DebugTitles = ["串口测试", "PID 测试", "摄像头测试", "TCP 测试", "UDP 测试", "MQTT 测试", "HTTP 测试"];
    private static readonly string[] RemoteTitles = ["SSH 测试", "本地测试", "Telnet 测试", "RDP 测试", "VNC 测试", "S3 测试"];
    public static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "EmbedDesk-Workspace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            Seed(directory);
            var serial = new ChangingSerialService();
            var transports = new CountingTransportService();
            var remoteService = new CountingRemoteService();
            await using (var remote = new RemoteSerialClient())
            await using (var vm = new MainWindowViewModel(transports, serial, new FakeBridge(), remote, remoteService, directory))
            {
                var debug = new DebugAssistantWorkspace { DataContext = vm };
                var remoteVm = vm.RemoteDebug!;
                var window = new Window { Content = debug, Width = 1100, Height = 720, Title = "Restored debug workspace" };
                window.Show();
                try
                {
                    await Task.Delay(400);
                    Require(debug.Tabs.Select(tab => tab.Name).SequenceEqual(DebugTitles),
                        "Debug restoration preserves every session type, title and order");
                    Require(debug.Tabs[2].IsSelected && !debug.HasActiveWork && serial.ChannelCount == 0 && transports.Starts == 0,
                        "Debug restoration preserves selection without opening ports, listening or connecting");
                    var serialTab = (SerialSessionViewModel)debug.Tabs[0].Owner;
                    Require(serialTab.ShellMode && serialTab.SelectedSerialPort is { PortName: "COM41", IsAvailable: false, BaudRate: 230400, DataBits: 7, Parity: Parity.Even, Handshake: Handshake.RequestToSend },
                        "An offline serial tab keeps shell mode and all serial settings");
                    Require(serialTab.SerialSendText.Length == 0 && serialTab.Terminal.Entries.Count == 0 && serialTab.SerialSendQueue.Count == 0,
                        "Restored serial tabs have no send content, queue or traffic history");
                    var mqtt = (NetworkSessionViewModel)debug.Tabs[5].Owner;
                    Require(mqtt.Options.MqttPassword is null && mqtt.Options.ScheduledPayload is null && mqtt.Options.SendInterval is null,
                        "Network restoration excludes credentials and scheduled send jobs");
                    var httpView = (HttpServerView)debug.Tabs[6].Owner;
                    Require(!httpView.HasActiveWork && httpView.ExportPreferences() is { ListenAddress: "127.0.0.1", Port: 0 } httpPrefs && httpPrefs.Rules.Count >= 2,
                        "HTTP server restoration migrates saved configuration without starting the listener");
                    Require(remoteVm.Tabs.Select(tab => ((IRemoteTabViewModel)tab).TabTitle).SequenceEqual(RemoteTitles)
                        && ReferenceEquals(remoteVm.ActiveTab, remoteVm.Tabs[3]) && !remoteVm.IsManagerView,
                        "Remote restoration preserves mixed tab order and the selected desktop workspace");
                    Require(remoteVm.LocalShells.All(shell => !shell.IsRunning) && remoteVm.DesktopSessions.All(desktop => !desktop.AutoConnect && !desktop.IsConnecting)
                        && remoteVm.Sessions.All(session => !session.IsConnected) && remoteService.Created == 0 && remoteVm.S3Sessions.All(browser => browser.Status.StartsWith("未连接", StringComparison.Ordinal)),
                        "Restored Shell, SSH, Telnet, RDP, VNC and S3 tabs wait for manual startup");
                    Require(remoteVm.Sessions.All(session => session.Profile.Password.Length == 0 && session.Profile.PrivateKeyPassphrase.Length == 0),
                        "Remote tab metadata never restores a password or key passphrase");
                    await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-restored-debug.png");

                    serialTab.CustomTitle = "重命名串口";
                    serialTab.SelectedSerialPort!.CustomBaudRate = 250000;
                    serialTab.ShellMode = false;
                    debug.Tabs.Move(0, 2);
                    debug.SelectTab(debug.Tabs[2]);
                    remoteVm.SetTabTitle(remoteVm.Tabs[0], "重命名 SSH");
                    remoteVm.MoveTab(remoteVm.Tabs[0], remoteVm.Tabs[2], after: true);
                    remoteVm.SelectTab(remoteVm.S3Sessions.Single());
                    await debug.ShutdownAsync();

                    window.Content = new RemoteDebugWorkspace { DataContext = remoteVm };
                    var local = remoteVm.LocalShells.Single();
                    remoteVm.SelectTab(local);
                    await Task.Delay(400);
                    Require(!local.IsRunning, "Displaying a restored local terminal leaves its process stopped");
                    await local.SendAsync("\r");
                    Require(local.IsRunning, "Pressing Enter starts a restored local terminal manually");
                    remoteVm.SelectTab(remoteVm.DesktopSessions.First());
                    await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-restored-remote.png");
                    remoteVm.SelectTab(remoteVm.S3Sessions.Single());
                    await Task.Delay(100);
                    Require(remoteService.Created == 0 && remoteVm.DesktopSessions.All(desktop => !desktop.IsConnecting && !desktop.IsConnected)
                        && remoteVm.S3Sessions.Single().Status.StartsWith("未连接", StringComparison.Ordinal),
                        "Displaying restored remote views does not connect, authenticate or start probes");
                }
                finally { await debug.ShutdownAsync(); window.Close(); }
            }

            var json = await File.ReadAllTextAsync(Path.Combine(directory, "workspace-tabs.json"));
            var leaked = new[] { "TEST-SECRET", "TEST-PAYLOAD", "Password", "ScheduledPayload" }
                .Where(token => json.Contains(token, StringComparison.Ordinal))
                .ToArray();
            Require(leaked.Length == 0,
                leaked.Length == 0
                    ? "The saved workspace contains no passwords, tokens or send payloads"
                    : $"The saved workspace contains no passwords, tokens or send payloads (leaked: {string.Join(", ", leaked)})");
            await using (var remote = new RemoteSerialClient())
            await using (var vm = new MainWindowViewModel(transports, serial, new FakeBridge(), remote, remoteService, directory))
            {
                var debug = new DebugAssistantWorkspace { DataContext = vm };
                Require(debug.Tabs[2].Name == "重命名串口" && debug.Tabs[2].IsSelected
                    && debug.Tabs[2].Owner is SerialSessionViewModel { ShellMode: false, SelectedSerialPort.BaudRate: 250000 },
                    "A second launch retains edited names, serial settings, order and selection after shutdown");
                Require(debug.Tabs[6].Owner is HttpServerView restoredHttp && !restoredHttp.HasActiveWork
                    && restoredHttp.ExportPreferences() is { ListenAddress: "127.0.0.1", Port: 0 } && restoredHttp.ExportPreferences().Rules.Count >= 2,
                    "A second launch restores persisted HTTP server configuration and starter rules without auto-starting");
                Require(vm.RemoteDebug!.Tabs[2] is RemoteWorkspaceViewModel { CustomTitle: "重命名 SSH" }
                    && ReferenceEquals(vm.RemoteDebug.ActiveTab, vm.RemoteDebug.S3Sessions.Single()),
                    "Shutdown cleanup preserves remote tab order and selection instead of saving an empty workspace");
                var session = vm.RemoteDebug.Sessions.First();
                remoteService.AddPreview();
                await session.ConnectCommand.ExecuteAsync(null);
                Require(remoteService.Created == 1 && session.IsConnected, "A restored SSH tab can be connected manually");
                await session.OpenEntryAsync(session.DirectoryEntries.Single());
                Require(vm.RemoteDebug.Documents.Count == 1, "The preview exclusion check opens an actual document tab");
                await debug.ShutdownAsync();
            }

            json = await File.ReadAllTextAsync(Path.Combine(directory, "workspace-tabs.json"));
            Require(!json.Contains("TEST-PREVIEW-CONTENT", StringComparison.Ordinal), "Preview contents stay out of the saved workspace");
            await using (var manager = new RemoteDebugWorkspaceViewModel(remoteService, directory))
                Require(manager.Documents.Count == 0 && manager.ActiveTab is RemoteWorkspaceViewModel && remoteService.Created == 1,
                    "A preview tab restores its owning session selection without reopening the document or connection");

            using (var store = new WorkspaceStateStore(directory)) { store.SaveDebug([], -1); store.SaveRemote([], -1); }
            await using (var remote = new RemoteSerialClient())
            await using (var vm = new MainWindowViewModel(transports, serial, new FakeBridge(), remote, remoteService, directory))
            {
                var debug = new DebugAssistantWorkspace { DataContext = vm };
                Require(debug.Tabs.Count == 0 && vm.RemoteDebug!.Tabs.Count == 0, "An explicitly empty workspace stays empty on restart");
                await debug.ShutdownAsync();
            }
            foreach (var invalid in new[] { "{broken", "{\"Version\":99,\"RemoteTabs\":[]}" })
            {
                await File.WriteAllTextAsync(Path.Combine(directory, "workspace-tabs.json"), invalid);
                using var store = new WorkspaceStateStore(directory);
                Require(store.Snapshot().RemoteTabs is null && store.Snapshot().DebugTabs is null, "Invalid or unsupported workspace files fall back safely");
            }
            await File.WriteAllTextAsync(Path.Combine(directory, "workspace-tabs.json"), """
                {"Version":1,"RemoteTabs":[null,{"Profile":{"Protocol":999}}],"DebugTabs":[null,{"Kind":999},{"Kind":0,"Endpoint":{"Transport":0,"Serial":{"PortName":null}}},{"Kind":3,"Endpoint":{"Transport":1,"Host":"127.0.0.1","Port":-1}}]}
                """);
            await using (var remote = new RemoteSerialClient())
            await using (var vm = new MainWindowViewModel(transports, serial, new FakeBridge(), remote, remoteService, directory))
            {
                var debug = new DebugAssistantWorkspace { DataContext = vm };
                Require(debug.Tabs.Count == 0 && vm.RemoteDebug!.Tabs.Count == 0, "Invalid individual records are skipped without creating partial tabs or crashing startup");
                await debug.ShutdownAsync();
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static void Seed(string directory)
    {
        var settings = new SerialPortSettings { PortName = "COM41", BaudRate = 230400, DataBits = 7, Parity = Parity.Even, StopBits = StopBits.Two, Handshake = Handshake.RequestToSend };
        var serial = new DebugToolEndpoint(DebugToolTransport.Serial, "127.0.0.1", 9000, settings);
        using var store = new WorkspaceStateStore(directory);
        var remotes = new List<RemoteTabState>();
        foreach (var (protocol, name, port) in new[] { (RemoteProtocol.Ssh, "SSH 测试", 22), (RemoteProtocol.Telnet, "Telnet 测试", 23),
            (RemoteProtocol.Rdp, "RDP 测试", 3389), (RemoteProtocol.Vnc, "VNC 测试", 5900), (RemoteProtocol.S3, "S3 测试", 443) })
        {
            remotes.Add(new() { CustomTitle = name, IsDirectoryPaneExpanded = true, Profile = RemoteTabProfile.Capture(new()
            {
                Protocol = protocol, Name = name, Host = "127.0.0.1", Port = port, Username = "test", Password = "TEST-SECRET-PASSWORD",
                PrivateKeyPassphrase = "TEST-SECRET-KEY", S3AccessKeyId = "TEST-SECRET-ACCESS", S3SecretAccessKey = "TEST-SECRET-TOKEN"
            }) });
        }
        remotes.Insert(1, new() { IsLocalShell = true, CustomTitle = "本地测试", Directory = directory });
        store.SaveRemote(remotes.ToArray(), 3);
        store.SaveDebug([
            new() { Kind = DebugSessionKind.Serial, CustomTitle = "串口测试", Endpoint = serial, ShellMode = true },
            new() { Kind = DebugSessionKind.Pid, CustomTitle = "PID 测试", Endpoint = serial },
            new() { Kind = DebugSessionKind.Camera, CustomTitle = "摄像头测试", Endpoint = new(DebugToolTransport.TcpClient, "127.0.0.1", 9001) },
            Network(DebugSessionKind.NetworkClient, "TCP 测试", TransportProtocol.Tcp, TransportMode.Client),
            Network(DebugSessionKind.NetworkServer, "UDP 测试", TransportProtocol.Udp, TransportMode.Server),
            Network(DebugSessionKind.Mqtt, "MQTT 测试", TransportProtocol.Mqtt, TransportMode.Client),
            Network(DebugSessionKind.HttpServer, "HTTP 测试", TransportProtocol.Tcp, TransportMode.Server)
        ], 2);
    }

    private static DebugTabState Network(DebugSessionKind kind, string name, TransportProtocol protocol, TransportMode mode) => new()
    {
        Kind = kind, CustomTitle = name, Network = DebugTabState.CaptureNetwork(new()
        {
            Protocol = protocol, Mode = mode, LocalHost = "127.0.0.1", LocalPort = 0, RemoteHost = "127.0.0.1", RemotePort = 9000,
            MqttPassword = "TEST-SECRET-MQTT", ScheduledPayload = "TEST-PAYLOAD", SendInterval = TimeSpan.FromMilliseconds(50),
            TreatAsHttp = kind == DebugSessionKind.HttpServer, LockFirstUdpPeer = protocol == TransportProtocol.Udp
        })
    };

    private sealed class CountingRemoteService : IRemoteDebugService
    {
        private readonly FakeRemoteDebugService _inner = new();
        public int Created { get; private set; }
        public void AddPreview() => _inner.Files["/config.txt"] = System.Text.Encoding.UTF8.GetBytes("TEST-PREVIEW-CONTENT");
        public IRemoteDebugSession CreateSession(RemoteConnectionProfile profile) { Created++; return _inner.CreateSession(profile); }
    }

    internal sealed class CountingTransportService : ITransportService
    {
        public int Starts { get; private set; }
        public ITransportSession CreateSession(TransportOptions options) => new Session(options, this);
        private sealed class Session(TransportOptions options, CountingTransportService owner) : ITransportSession
        {
            public string Id { get; } = Guid.NewGuid().ToString();
            public TransportOptions Options => options;
            public TransportSessionState State => TransportSessionState.Created;
            public event EventHandler<TransportMessage>? MessageReceived { add { } remove { } }
            public Task StartAsync(CancellationToken cancellationToken = default) { owner.Starts++; return Task.CompletedTask; }
            public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    internal sealed class ChangingSerialService : ISerialPortService, ISerialPortChangeNotifier
    {
        private EventHandler? _changed;
        public int Subscribers { get; private set; }
        public int Scans { get; private set; }
        public int ChannelCount { get; private set; }
        public IReadOnlyList<SerialPortDescriptor> Ports { get; private set; } = [];
        public event EventHandler? PortsChanged { add { _changed += value; Subscribers++; } remove { _changed -= value; Subscribers--; } }
        public void SetPorts(params string[] names) { Ports = names.Select(name => new SerialPortDescriptor(name, name + " test device", "Loopback device", null)).ToArray(); _changed?.Invoke(this, EventArgs.Empty); }
        public Task<IReadOnlyList<SerialPortDescriptor>> ScanAsync(CancellationToken cancellationToken = default) { Scans++; return Task.FromResult(Ports); }
        public ISerialPortChannel CreateChannel(SerialPortSettings settings) { ChannelCount++; throw new InvalidOperationException("A restored tab must not open a test port."); }
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }
}
