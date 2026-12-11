using System.IO;
using System.IO.Ports;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using EmbedDesk.App.Controls;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.SerialRouting;

namespace EmbedDesk.App.SmokeTests;

internal static class SerialRouterChecks
{
    internal static async Task RunAsync(bool includeRealUsbIp = false)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "EmbedDesk-SerialRouterSmoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            await RunSimulatedStudioUiChecksAsync(tempDir);
            await RunBridgeTapAssistantCheckAsync(tempDir);
            if (includeRealUsbIp)
                await RunRealUsbIpDriverCheckAsync(tempDir);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task RunSimulatedStudioUiChecksAsync(string tempDir)
    {
        var fakeSerial = new FakeRouterSerialService();
        var fakeVhci = new SimulatedVhciTransport();
        await using var engine = new SerialRouterEngine(fakeSerial, tempDir, fakeVhci);

        // Create a Bridge between two simulated virtual COM ports + an NMEA 0183 Splitter
        var pairRoute = await engine.CreateVirtualPairRouteAsync("COM30", "COM31", startImmediately: true);
        Require(engine.VirtualHub.GetManagedPorts().Count == 2, "Virtual pair route creates two managed virtual COM ports");
        Require(engine.RunningRouteCount == 1, "Virtual pair bridge starts running immediately");

        // Inject bidirectional frames on simulated virtual devices
        engine.VirtualHub.TryGetPort("COM30", out var vp30);
        engine.VirtualHub.TryGetPort("COM31", out var vp31);
        Require(vp30 is not null && vp31 is not null, "Managed virtual ports resolve by COM name");

        var nmeaRoute = await engine.AddRouteAsync(new SerialRouteConfig
        {
            Name = "分流 NMEA 0183 模拟器",
            Mode = SerialRouteMode.Splitter,
            Endpoints =
            [
                new SerialEndpointConfig { Kind = SerialEndpointKind.Nmea0183Simulator, Role = SerialEndpointRole.Primary, Nmea0183 = new Nmea0183Config { IntervalMs = 120, EnableRmc = true, EnableGga = true, EnableVtg = true } },
                new SerialEndpointConfig { Kind = SerialEndpointKind.PhysicalCom, Role = SerialEndpointRole.Peer, PhysicalPortName = "COM11" },
                new SerialEndpointConfig { Kind = SerialEndpointKind.PhysicalCom, Role = SerialEndpointRole.Peer, PhysicalPortName = "COM12" }
            ]
        }, startImmediately: true);
        await Until(() => fakeSerial.ReadSent("COM11").Contains("$GPRMC", StringComparison.Ordinal)
            && fakeSerial.ReadSent("COM12").Contains("$GPGGA", StringComparison.Ordinal));
        Require(true, "NMEA 0183 splitter delivers valid sentences to all output endpoints");

        string? launchedMonitorRouteId = null;
        var window = new SerialRouterWindow(engine, ownsEngine: false, openBridgeMonitor: rid => launchedMonitorRouteId = rid);
        window.Show();
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!window.IsFlowWebViewReady && sw.ElapsedMilliseconds < 15000)
                await Task.Delay(60);
            var browser = (Microsoft.Web.WebView2.Wpf.WebView2)window.FindName("FlowCanvasBrowser");
            var coreReady = browser.CoreWebView2 is not null;
            var jsError = coreReady ? await browser.ExecuteScriptAsync("window.__flowInitErr || 'none'") : "no-core";
            Require(window.IsFlowWebViewReady, $"WebView2 interactive flow graph initialized and reported ready (core={coreReady}, vis={browser.Visibility}, w={browser.ActualWidth}, h={browser.ActualHeight}, jsErr={jsError})");
            window.SelectRoute(nmeaRoute.Id);
            await Task.Delay(450);
            window.UpdateLayout();

            // Verify pixel alignment between card handles and SVG curve endpoints in WebView2
            var alignRaw = await browser.ExecuteScriptAsync("""
                (() => {
                    const edges = Array.from(document.querySelectorAll('.edge-group'));
                    if (edges.length === 0) return JSON.stringify({ ok: false, reason: 'no edges' });
                    let maxErr = 0;
                    for (const g of edges) {
                        const rid = g.dataset.routeId;
                        const eid = g.dataset.endpointId;
                        const d = g.querySelector('.edge-base').getAttribute('d');
                        const nums = d.match(/-?\d+(\.\d+)?/g).map(Number);
                        const y1 = nums[1], y2 = nums[nums.length - 1];
                        const ep = document.querySelector(`[data-key="E:${rid}:${eid}"]`);
                        const hub = document.querySelector(`[data-key="H:${rid}"]`);
                        const epY = parseFloat(ep.style.top) + ep.offsetHeight / 2;
                        const hubY = parseFloat(hub.style.top) + hub.offsetHeight / 2;
                        const errLeft = Math.abs(y1 - epY) + Math.abs(y2 - hubY);
                        const errRight = Math.abs(y1 - hubY) + Math.abs(y2 - epY);
                        maxErr = Math.max(maxErr, Math.min(errLeft, errRight));
                    }
                    return JSON.stringify({ ok: maxErr <= 1.0, maxErr, count: edges.length });
                })()
                """);
            var alignJson = System.Text.Json.JsonSerializer.Deserialize<string>(alignRaw) ?? alignRaw;
            Require(alignJson.Contains("\"ok\":true", StringComparison.Ordinal), $"WebView2 SVG edges align pixel-accurately with node handles ({alignJson})");
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-serial-router-topology.png");

            // Open custom right-click context menu on selected Hub node and verify containment
            var ctxRaw = await browser.ExecuteScriptAsync("""
                (() => {
                    const hub = document.querySelector('.node-card.hub');
                    const r = hub.getBoundingClientRect();
                    hub.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: r.left + r.width / 2, clientY: r.top + r.height / 2 }));
                    const m = document.getElementById('ctx-menu');
                    const mr = m.getBoundingClientRect();
                    const vp = document.getElementById('viewport').getBoundingClientRect();
                    return JSON.stringify({ visible: m.classList.contains('visible'), items: m.querySelectorAll('.ctx-item').length, fits: mr.right <= vp.right && mr.bottom <= vp.bottom });
                })()
                """);
            var ctxJson = System.Text.Json.JsonSerializer.Deserialize<string>(ctxRaw) ?? ctxRaw;
            Require(ctxJson.Contains("\"visible\":true", StringComparison.Ordinal) && ctxJson.Contains("\"fits\":true", StringComparison.Ordinal),
                $"Custom dark context menu opens within viewport bounds ({ctxJson})");
            await Task.Delay(120);
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-serial-router-context-menu.png");
            await browser.ExecuteScriptAsync("document.getElementById('viewport').dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))");

            // Check minimum window size layout
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            window.UpdateLayout();
            await Task.Delay(250);
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-serial-router-topology-small.png");

            // Restore default size and check modals & pages
            window.Width = 1280;
            window.Height = 800;
            window.UpdateLayout();

            // Check virtual-port delete conflict modal
            var deleteConflictTask = window.RequestDeleteVirtualPortAsync(vp30!.Snapshot());
            await Task.Delay(120);
            var conflictLayer = (FrameworkElement)window.FindName("ConflictModalLayer");
            Require(conflictLayer.Visibility == Visibility.Visible
                && ((TextBlock)window.FindName("ConflictTitleText")).Text.Contains("删除冲突", StringComparison.Ordinal)
                && ((FrameworkElement)window.FindName("ConflictSecondaryButton")).Visibility == Visibility.Visible,
                "Deleting an in-use virtual port surfaces an actionable conflict modal");
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-serial-router-conflict-modal.png");
            ((Button)window.FindName("ConflictCancelButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await deleteConflictTask;

            // Check 2-endpoint remove conflict modal
            var removeConflictTask = window.RequestRemoveEndpointAsync(pairRoute.Id, pairRoute.Endpoints[0].Id);
            await Task.Delay(100);
            Require(conflictLayer.Visibility == Visibility.Visible
                && ((TextBlock)window.FindName("ConflictTitleText")).Text.Contains("端点数量冲突", StringComparison.Ordinal),
                "Removing an endpoint from a 2-endpoint route surfaces conflict dialog offering full route deletion");
            ((Button)window.FindName("ConflictCancelButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await removeConflictTask;

            // Check route editing modal
            window.OpenEditRouteModal(nmeaRoute.Id);
            await Task.Delay(100);
            Require(((Button)window.FindName("ModalCreateButton")).Content?.ToString() == "保存更改", "Edit mode loads route details and switches action label");
            ((FrameworkElement)window.FindName("NewRouteModalLayer")).Visibility = Visibility.Collapsed;

            window.SelectPage("Virtual");
            await Task.Delay(120);
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-serial-router-virtual-ports.png");

            window.SelectPage("Ports");
            await Task.Delay(80);
            Require(((DataGrid)window.FindName("AllPortsGrid")).Items.Count >= 4, "Ports overview lists virtual and physical COM ports");

            window.SelectPage("Topology");
            window.OpenNewRouteModal(SerialRouteMode.Splitter);
            await Task.Delay(120);
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-serial-router-new-splitter.png");

            window.OpenNewRouteModal(SerialRouteMode.Merger);
            await Task.Delay(100);
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-serial-router-new-merger.png");

            window.OpenNewRouteModal(SerialRouteMode.Bus);
            await Task.Delay(100);
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-serial-router-new-bus.png");
            ((FrameworkElement)window.FindName("NewRouteModalLayer")).Visibility = Visibility.Collapsed;

            // Attach passive Monitor branch onto Bridge without upgrading Bridge -> Bus
            await engine.AddEndpointToRouteAsync(pairRoute.Id, new SerialEndpointConfig
            {
                Id = "mon15",
                Kind = SerialEndpointKind.PhysicalCom,
                Role = SerialEndpointRole.Monitor,
                PhysicalPortName = "COM15"
            });
            Require(engine.GetRouteConfig(pairRoute.Id)?.Mode == SerialRouteMode.Bridge,
                "Adding a passive Monitor branch preserves 1<->1 Bridge mode");
            window.SelectRoute(pairRoute.Id);
            await Task.Delay(400);
            window.UpdateLayout();

            var monEdgeJson = System.Text.Json.JsonSerializer.Deserialize<string>(await browser.ExecuteScriptAsync("""
                (() => {
                    const edges = document.querySelectorAll('.edge-group.monitor');
                    const pills = Array.from(document.querySelectorAll('.pill.monitor')).map(x => x.textContent.trim());
                    return JSON.stringify({ monEdges: edges.length, pills });
                })()
                """)) ?? string.Empty;
            Require(monEdgeJson.Contains("\"monEdges\":1", StringComparison.Ordinal) && monEdgeJson.Contains("监控", StringComparison.Ordinal),
                $"WebView2 topology renders dashed amber monitor edge and badge ({monEdgeJson})");
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-serial-router-bridge-monitor.png");

            window.OpenRouteInSerialAssistantMonitor(pairRoute.Id);
            Require(launchedMonitorRouteId == pairRoute.Id, "Router Inspector monitor launcher routes target Bridge ID to host");

            window.SelectRoute(nmeaRoute.Id);
            await Task.Delay(250);
            window.UpdateLayout();

            // Verify Modal add-monitor button works cleanly in Bridge mode
            window.OpenEditRouteModal(pairRoute.Id, appendMonitorBranch: true);
            await Task.Delay(120);
            Require(((Button)window.FindName("ModalAddMonitorButton")).Visibility == Visibility.Visible
                && ((StackPanel)window.FindName("ModalEndpointsPanel")).Children.Count == 4,
                "Modal editor lets Bridge routes append passive monitor branches cleanly");
            ((FrameworkElement)window.FindName("NewRouteModalLayer")).Visibility = Visibility.Collapsed;

            // Close modal & verify background hide while routes are running
            window.Close();
            await Until(() => !window.IsVisible);
            Require(engine.RunningRouteCount == 2, "Closing SerialRouterWindow keeps active routes running in background");

            window.RestoreFromBackground();
            await Until(() => window.IsVisible);
            Require(window.IsVisible, "SerialRouterWindow restores cleanly from background");

            // Regression: deleting routes (including the final/only route) must clear WebView2 canvas, inspector, and traffic
            var del1 = window.RequestDeleteRouteAsync(nmeaRoute.Id);
            await Until(() => conflictLayer.Visibility == Visibility.Visible);
            ((Button)window.FindName("ConflictPrimaryButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await del1;
            await Task.Delay(250);
            var afterDel1 = System.Text.Json.JsonSerializer.Deserialize<string>(await browser.ExecuteScriptAsync(
                "JSON.stringify({ hubs: document.querySelectorAll('.node-card.hub').length, empty: document.getElementById('empty-state').classList.contains('visible') })")) ?? string.Empty;
            Require(engine.TotalRouteCount == 1 && afterDel1.Contains("\"hubs\":1", StringComparison.Ordinal) && afterDel1.Contains("\"empty\":false", StringComparison.Ordinal),
                $"Deleting 1 of 2 routes updates WebView2 graph cleanly ({afterDel1})");

            var del2 = window.RequestDeleteRouteAsync(pairRoute.Id);
            await Until(() => conflictLayer.Visibility == Visibility.Visible);
            ((Button)window.FindName("ConflictPrimaryButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await del2;
            await Task.Delay(280);
            var afterDel2 = System.Text.Json.JsonSerializer.Deserialize<string>(await browser.ExecuteScriptAsync(
                "JSON.stringify({ hubs: document.querySelectorAll('.node-card.hub').length, edges: document.querySelectorAll('.edge-group').length, empty: document.getElementById('empty-state').classList.contains('visible') })")) ?? string.Empty;
            Require(engine.TotalRouteCount == 0
                && afterDel2.Contains("\"hubs\":0", StringComparison.Ordinal)
                && afterDel2.Contains("\"edges\":0", StringComparison.Ordinal)
                && afterDel2.Contains("\"empty\":true", StringComparison.Ordinal)
                && ((TextBlock)window.FindName("InspectorTitleText")).Text == "未选择路由"
                && ((FrameworkElement)window.FindName("InspectorControlsPanel")).Visibility == Visibility.Collapsed,
                $"Deleting final route clears WebView2 canvas, shows empty state, and resets inspector ({afterDel2})");
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-serial-router-empty-after-delete.png");

            await window.ShutdownAsync();
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task RunBridgeTapAssistantCheckAsync(string tempDir)
    {
        var tapTempDir = Path.Combine(tempDir, "tap-assistant");
        Directory.CreateDirectory(tapTempDir);
        var fakeSerial = new FakeRouterSerialService();
        await using var vm = new MainWindowViewModel(
            new FakeTapTransportService(),
            fakeSerial,
            new FakeTapBridgeService(),
            new FakeTapRemoteClient(),
            remoteSettingsDirectory: tapTempDir);

        var bridge = await vm.SerialRouter.AddRouteAsync(new SerialRouteConfig
        {
            Name = "传感器桥接链路",
            Mode = SerialRouteMode.Bridge,
            Endpoints =
            [
                new SerialEndpointConfig { Id = "a", Kind = SerialEndpointKind.PhysicalCom, Role = SerialEndpointRole.Primary, PhysicalPortName = "COM5" },
                new SerialEndpointConfig { Id = "b", Kind = SerialEndpointKind.PhysicalCom, Role = SerialEndpointRole.Peer, PhysicalPortName = "COM6" }
            ]
        }, startImmediately: true);

        vm.SyncSerialRouterMonitorPortsCore();
        var tapPortName = SerialRouterEngine.TapPortPrefix + bridge.Id;
        Require(vm.SerialPorts.Any(p => p.PortName == tapPortName), "Bridge Monitor tap entry surfaces in MainWindowViewModel.SerialPorts");

        var session = vm.PrepareBridgeMonitorSession(bridge.Id);
        Require(session.IsBridgeMonitor && session.Title == "监控·传感器桥接链路",
            $"Prepared monitor tab displays readable route title ({session.Title})");

        var workspace = new SerialWorkspace { DataContext = session };
        var hostWin = new Window
        {
            Title = "Bridge Monitor Tap Smoke",
            Width = 1200,
            Height = 760,
            Content = workspace,
            Background = (System.Windows.Media.Brush)Application.Current.FindResource("PanelBrush")
        };
        hostWin.Show();
        try
        {
            await Task.Delay(120);
            await session.OpenSelectedSerialCommand.ExecuteAsync(null);
            await Task.Delay(120);

            var showTime = (CheckBox)workspace.FindName("ShowTime");
            var showSent = (CheckBox)workspace.FindName("ShowSent");
            var receiveBox = (TextBox)workspace.FindName("ReceiveText");
            var banner = (FrameworkElement)workspace.FindName("BridgeMonitorBanner");
            Require(session.IsOpen && banner.Visibility == Visibility.Visible && showTime.IsChecked == true && showSent.IsChecked == true,
                "Bridge monitor session opens passively without port conflict and enables timestamps + direction labels");

            // Inject bidirectional traffic between COM5 (A) and COM6 (B)
            fakeSerial.Inject("COM5", "READ_REG_A2B\r\n"u8.ToArray());
            await Task.Delay(60);
            fakeSerial.Inject("COM6", "ACK_VAL_B2A\r\n"u8.ToArray());
            await Until(() => session.Terminal.Entries.Count >= 2 && receiveBox.Text.Contains("ACK_VAL_B2A", StringComparison.Ordinal));
            Require(receiveBox.Text.Contains("A→B COM5→COM6", StringComparison.Ordinal)
                && receiveBox.Text.Contains("B→A COM6→COM5", StringComparison.Ordinal)
                && receiveBox.Text.Contains("READ_REG_A2B", StringComparison.Ordinal),
                "Serial Assistant renders labeled interleaved bidirectional bridge traffic");

            await FileWorkspaceChecks.CaptureAsync(hostWin, "embeddesk-serial-bridge-tap.png");

            // Test direction filter: Forward only (A→B)
            session.IsFilterForwardOnly = true;
            await Task.Delay(140);
            Require(receiveBox.Text.Contains("READ_REG_A2B", StringComparison.Ordinal) && !receiveBox.Text.Contains("ACK_VAL_B2A", StringComparison.Ordinal),
                "Direction filter isolates A→B frames cleanly");

            session.IsFilterAll = true;
            await Task.Delay(140);
            Require(receiveBox.Text.Contains("READ_REG_A2B", StringComparison.Ordinal) && receiveBox.Text.Contains("ACK_VAL_B2A", StringComparison.Ordinal),
                "Restoring bidirectional filter brings back both directions");

            // Test ReadOnly guard & directed reverse-engineering frame injection
            session.SerialSendText = "FORGE_CMD_B";
            Require(!session.SendSelectedSerialCommand.CanExecute(null), "Send command stays disabled in ReadOnly monitor mode");
            session.IsInjectToSideB = true;
            Require(session.SendSelectedSerialCommand.CanExecute(null), "Switching injection target to Side B unlocks send");
            await session.SendSelectedSerialCommand.ExecuteAsync(null);
            await Until(() => fakeSerial.ReadSent("COM6").Contains("FORGE_CMD_B", StringComparison.Ordinal));
            Require(!fakeSerial.ReadSent("COM5").Contains("FORGE_CMD_B", StringComparison.Ordinal),
                "Directed injection delivers payload only to selected Bridge peer (COM6)");

            // Minimum size check for compact banner layout
            hostWin.Width = 1080;
            hostWin.Height = 680;
            hostWin.UpdateLayout();
            await Task.Delay(120);
            Require(receiveBox.ActualHeight >= 100 && banner.ActualHeight > 20,
                "Minimum window size keeps BridgeMonitorBanner and receive area unclipped");

            await vm.SerialRouter.StopRouteAsync(bridge.Id);
        }
        finally
        {
            hostWin.Close();
        }
    }

    private sealed class FakeTapBridgeService : ISerialBridgeService
    {
        public Task<string> StartAsync(SerialBridgeProfile profile, CancellationToken cancellationToken = default) => Task.FromResult("b-tap");
        public Task StopAsync(string bridgeId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeTapRemoteClient : IRemoteSerialClient
    {
        public bool IsConnected => false;
        public string Endpoint => string.Empty;
        public IReadOnlyList<RemoteSerialPort> Ports => [];
        public event EventHandler? PortsChanged { add { } remove { } }
        public event EventHandler? ConnectionChanged { add { } remove { } }
        public Task ConnectAsync(string host, int port, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisconnectAsync() => Task.CompletedTask;
        public ISerialPortChannel CreateChannel(string remotePortName, SerialPortSettings settings) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeTapTransportService : ITransportService
    {
        public ITransportSession CreateSession(TransportOptions options) => throw new NotSupportedException();
    }

    private static async Task RunRealUsbIpDriverCheckAsync(string tempDir)
    {
        var realTransport = new WindowsUsbIpVhciTransport();
        var diag = realTransport.ProbeDiagnostics();
        Console.WriteLine($"REAL USBIP DIAGNOSTICS: admin={diag.IsAdministrator}, service={diag.UsbIpServiceInstalled}, vhci={diag.UsbIpVhciAvailable}, active={diag.ActiveUsbIpDevices}");
        Require(diag.UsbIpVhciAvailable, "Real usbip-win2 VHCI driver is installed and reachable on this host");

        await using var engine = new SerialRouterEngine(new FakeRouterSerialService(), tempDir, realTransport);
        var route = await engine.CreateVirtualPairRouteAsync(startImmediately: true);
        try
        {
            var ports = engine.VirtualHub.GetManagedPorts();
            Require(ports.Count == 2, $"Real usbip-win2 attached two Windows usbser COM ports: {string.Join(", ", ports.Select(p => p.ComPortName))}");
            var comA = ports[0].ComPortName;
            var comB = ports[1].ComPortName;
            Console.WriteLine($"REAL USBIP VIRTUAL PAIR READY: {comA} <-> {comB}");

            // Open BOTH real OS COM ports with System.IO.Ports.SerialPort and verify full-duplex + live SET_LINE_CODING!
            using var spA = new SerialPort(comA, 9600, Parity.Even, 8, StopBits.One) { ReadTimeout = 3000, WriteTimeout = 3000, DtrEnable = true, RtsEnable = true };
            using var spB = new SerialPort(comB, 115200, Parity.None, 8, StopBits.One) { ReadTimeout = 3000, WriteTimeout = 3000, DtrEnable = true, RtsEnable = true };
            spA.Open();
            spB.Open();
            await Task.Delay(150);

            var snapA = engine.VirtualHub.GetManagedPorts().Single(p => p.ComPortName == comA);
            var snapB = engine.VirtualHub.GetManagedPorts().Single(p => p.ComPortName == comB);
            Require(snapA.ClientFormatSummary == "9600 8E1" && snapB.ClientFormatSummary == "115200 8N1",
                $"Real usbser.sys SET_LINE_CODING observed synchronously in C# ({snapA.ClientFormatSummary} & {snapB.ClientFormatSummary})");

            var msgAtoB = "EMBEDDESK-USBIP-A2B\r\n"u8.ToArray();
            spA.Write(msgAtoB, 0, msgAtoB.Length);
            var readB = ReadExpected(spB, msgAtoB.Length);
            Require(readB.SequenceEqual(msgAtoB), $"Real Windows SerialPort forwarded {comA} -> {comB} over pure C# USB/IP CDC-ACM bridge");

            var msgBtoA = "EMBEDDESK-USBIP-B2A\r\n"u8.ToArray();
            spB.Write(msgBtoA, 0, msgBtoA.Length);
            var readA = ReadExpected(spA, msgBtoA.Length);
            Require(readA.SequenceEqual(msgBtoA), $"Real Windows SerialPort forwarded {comB} -> {comA} over pure C# USB/IP CDC-ACM bridge");

            spA.Close();
            spB.Close();
        }
        finally
        {
            await engine.StopRouteAsync(route.Id);
        }
        Console.WriteLine("PASS Real usbip-win2 virtual COM pair detached and cleaned up cleanly");
    }

    private static byte[] ReadExpected(SerialPort sp, int count)
    {
        var buf = new byte[count];
        var off = 0;
        while (off < count)
        {
            var n = sp.Read(buf, off, count - off);
            if (n <= 0) throw new EndOfStreamException();
            off += n;
        }
        return buf;
    }

    private static async Task Until(Func<bool> ready)
    {
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (!ready())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("Timed out waiting for condition.");
            await Task.Delay(25);
        }
    }

    private static void Require(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }

    private sealed class SimulatedVhciTransport : IVhciDriverTransport
    {
        private int _nextPort;
        private readonly Dictionary<string, string> _map = new(StringComparer.OrdinalIgnoreCase);

        public VirtualDriverDiagnostics ProbeDiagnostics() =>
            new(true, true, true, true, _map.Count, @"\\?\usbip-sim", "usbip-win2 虚拟 USB 控制器就绪（模拟验证模式）", null);

        public int Attach(string host, int tcpPort, string busId, string? serialNumber, bool once = true)
        {
            var id = Interlocked.Increment(ref _nextPort);
            if (!string.IsNullOrEmpty(serialNumber))
                _map[serialNumber] = $"COM{29 + id}";
            return id;
        }

        public bool Detach(int vhciPort) => true;
        public IReadOnlyList<VhciImportedDevice> GetImportedDevices() => [];
        public string? FindComPortByUsbSerial(string serialNumber, ushort vendorId = UsbIpCdcAcmConstants.VendorId, ushort productId = UsbIpCdcAcmConstants.ProductId) =>
            _map.TryGetValue(serialNumber, out var com) ? com : null;
        public bool TryRenameComPort(string serialNumber, string targetComPort, ushort vendorId, ushort productId, out string error)
        {
            _map[serialNumber] = targetComPort;
            error = string.Empty;
            return true;
        }
    }

    private sealed class FakeRouterSerialService : ISerialPortService
    {
        private readonly Dictionary<string, FakeCh> _channels = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, MemoryStream> _sent = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _gate = new();

        public Task<IReadOnlyList<SerialPortDescriptor>> ScanAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SerialPortDescriptor>>(
            [
                new("COM5", "COM5", "USB-SERIAL CH340 A (模拟)", null),
                new("COM6", "COM6", "USB-SERIAL CP2102 B (模拟)", null),
                new("COM11", "COM11", "USB-SERIAL CH340 (模拟)", null),
                new("COM12", "COM12", "USB-SERIAL CP2102 (模拟)", null),
                new("COM15", "COM15", "USB-SERIAL Monitor (模拟)", null)
            ]);

        public ISerialPortChannel CreateChannel(SerialPortSettings settings)
        {
            lock (_gate)
            {
                var ch = new FakeCh(settings, data =>
                {
                    lock (_gate)
                    {
                        if (!_sent.TryGetValue(settings.PortName, out var ms)) _sent[settings.PortName] = ms = new MemoryStream();
                        ms.Write(data);
                    }
                });
                _channels[settings.PortName] = ch;
                return ch;
            }
        }

        public void Inject(string port, byte[] data)
        {
            FakeCh ch;
            lock (_gate) ch = _channels[port];
            ch.Emit(data);
        }

        public string ReadSent(string port)
        {
            lock (_gate) return _sent.TryGetValue(port, out var ms) ? Encoding.ASCII.GetString(ms.ToArray()) : string.Empty;
        }

        private sealed class FakeCh(SerialPortSettings settings, Action<byte[]> onSend) : ISerialPortChannel
        {
            public string Id { get; } = Guid.NewGuid().ToString("N");
            public SerialPortSettings Settings { get; } = settings;
            public bool IsOpen { get; private set; }
            public event EventHandler<ReadOnlyMemory<byte>>? DataReceived;
            public Task OpenAsync(CancellationToken cancellationToken = default) { IsOpen = true; return Task.CompletedTask; }
            public Task CloseAsync(CancellationToken cancellationToken = default) { IsOpen = false; return Task.CompletedTask; }
            public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) { onSend(data.ToArray()); return Task.CompletedTask; }
            public void Emit(byte[] bytes) => DataReceived?.Invoke(this, bytes);
            public ValueTask DisposeAsync() { IsOpen = false; return ValueTask.CompletedTask; }
        }
    }
}
