using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using EmbedDesk.App.Controls;
using EmbedDesk.Infrastructure.Diagnostics;
using EmbedDesk.Infrastructure.SerialRouting;
using Microsoft.Web.WebView2.Core;

namespace EmbedDesk.App;

public partial class SerialRouterWindow
{
    private bool _flowWebInitializing;
    private bool _flowWebReady;
    private bool _flowWebFailed;
    private bool _paletteDragging;

    internal bool IsFlowWebViewReady => _flowWebReady;

    private async void InitializeFlowCanvasAsync()
    {
        if (_cleaned || _flowWebReady || _flowWebInitializing) return;
        _flowWebInitializing = true;
        try
        {
            FlowCanvasBrowser.DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 11, 15, 22);
            var environment = await CoreWebView2Environment.CreateAsync(null, AppDataPaths.TerminalDirectory);
            if (_cleaned) return;
            await FlowCanvasBrowser.EnsureCoreWebView2Async(environment);
            if (_cleaned) return;

            var settings = FlowCanvasBrowser.CoreWebView2.Settings;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreDevToolsEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.IsZoomControlEnabled = false;
            settings.IsPinchZoomEnabled = false;
            settings.AreBrowserAcceleratorKeysEnabled = false;
            FlowCanvasBrowser.ZoomFactor = 1;

            FlowCanvasBrowser.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "flowcanvas.local",
                FlowCanvasAssets.DirectoryPath,
                CoreWebView2HostResourceAccessKind.DenyCors);

            FlowCanvasBrowser.CoreWebView2.WebMessageReceived += OnFlowCanvasMessage;
            FlowCanvasBrowser.CoreWebView2.Navigate("https://flowcanvas.local/index.html");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"FlowCanvas WebView2 init failed: {ex}");
            // Keep native WPF fallback canvas active if WebView2 Runtime is unavailable.
            _flowWebReady = false;
            _flowWebFailed = true;
            SyncFlowWebViewVisibility();
        }
        finally
        {
            _flowWebInitializing = false;
        }
    }

    private void SyncFlowWebViewVisibility()
    {
        var modalOpen = NewRouteModalLayer.Visibility == Visibility.Visible
            || DiagnosticsModalLayer.Visibility == Visibility.Visible
            || RenameModalLayer.Visibility == Visibility.Visible
            || RenameRouteModalLayer.Visibility == Visibility.Visible
            || ConflictModalLayer.Visibility == Visibility.Visible;
        var showWeb = !_flowWebFailed && _activePage == "Topology" && !modalOpen && !_paletteDragging;
        var wasVisible = FlowCanvasBrowser.Visibility == Visibility.Visible;
        FlowCanvasBrowser.Visibility = showWeb ? Visibility.Visible : Visibility.Collapsed;
        WpfFallbackControls.Visibility = showWeb ? Visibility.Collapsed : Visibility.Visible;
        MinimapBorder.Visibility = showWeb ? Visibility.Collapsed : Visibility.Visible;
        WebView2FallbackPrompt.Visibility = _flowWebFailed && !modalOpen && _activePage == "Topology"
            && !_prereqInstaller.ProbeStatus(PrerequisiteKind.WebView2Runtime).IsInstalled
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (showWeb && !wasVisible && _flowWebReady)
        {
            // Push latest state whenever WebView becomes visible after modal/page switches.
            Dispatcher.BeginInvoke(new Action(PushFlowGraphToWebView), System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    private async void OnFlowCanvasMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_cleaned) return;
        try
        {
            var raw = e.TryGetWebMessageAsString();
            var node = JsonNode.Parse(raw);
            var type = node?["type"]?.GetValue<string>();
            if (string.IsNullOrEmpty(type)) return;

            switch (type)
            {
                case "ready":
                    _flowWebReady = true;
                    SyncFlowWebViewVisibility();
                    PushFlowGraphToWebView();
                    break;

                case "selectRoute":
                {
                    var routeId = node?["routeId"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(routeId))
                    {
                        _selectedRouteId = routeId;
                        _lastRenderedTrafficSeq = 0;
                        RebuildInspectorStructure();
                        RefreshTrafficMonitor(forceFull: true);
                    }
                    break;
                }

                case "toggleRoute":
                {
                    var routeId = node?["routeId"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(routeId))
                        await ToggleRouteRunAsync(routeId);
                    break;
                }

                case "nodeMoved":
                {
                    var routeId = node?["routeId"]?.GetValue<string>();
                    var kind = node?["kind"]?.GetValue<string>();
                    var endpointId = node?["endpointId"]?.GetValue<string>();
                    var x = node?["x"]?.GetValue<double>() ?? double.NaN;
                    var y = node?["y"]?.GetValue<double>() ?? double.NaN;
                    if (!string.IsNullOrEmpty(routeId) && !double.IsNaN(x) && !double.IsNaN(y))
                    {
                        var key = kind == "hub" ? HubKey(routeId) : EndpointKey(routeId, endpointId ?? string.Empty);
                        _nodePositions[key] = new Point(x, y);
                        PersistCanvasPositionsForRoute(routeId);
                    }
                    break;
                }

                case "autoLayout":
                    AutoLayoutAllRoutes();
                    break;

                case "editRoute":
                {
                    var routeId = node?["routeId"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(routeId))
                        OpenEditRouteModal(routeId);
                    break;
                }

                case "renameRoute":
                {
                    var routeId = node?["routeId"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(routeId) && _engine.GetRouteConfig(routeId) is { } cfg)
                        OpenRenameRouteModal(cfg);
                    break;
                }

                case "duplicateRoute":
                {
                    var routeId = node?["routeId"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(routeId))
                        OpenDuplicateRouteModal(routeId);
                    break;
                }

                case "toggleAutoStart":
                {
                    var routeId = node?["routeId"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(routeId) && _engine.GetRouteConfig(routeId) is { } cfg)
                    {
                        _engine.UpdateRouteMetadata(routeId, autoStart: !cfg.AutoStart);
                        ShowCanvasBanner($"已{(cfg.AutoStart ? "关闭" : "开启")}“{cfg.Name}”自动启动。", isError: false);
                    }
                    break;
                }

                case "deleteRoute":
                {
                    var routeId = node?["routeId"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(routeId))
                        await RequestDeleteRouteAsync(routeId);
                    break;
                }

                case "removeEndpoint":
                {
                    var routeId = node?["routeId"]?.GetValue<string>();
                    var endpointId = node?["endpointId"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(routeId) && !string.IsNullOrEmpty(endpointId))
                        await RequestRemoveEndpointAsync(routeId, endpointId);
                    break;
                }

                case "renameVirtualPortFromEndpoint":
                {
                    var routeId = node?["routeId"]?.GetValue<string>();
                    var endpointId = node?["endpointId"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(routeId) && !string.IsNullOrEmpty(endpointId))
                        await RequestRenameVirtualPortByEndpointAsync(routeId, endpointId);
                    break;
                }

                case "quickAddEndpoint":
                {
                    var routeId = node?["routeId"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(routeId))
                        await RequestAddEndpointToRouteAsync(routeId);
                    break;
                }

                case "quickAddMonitor":
                {
                    var routeId = node?["routeId"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(routeId))
                        OpenEditRouteModal(routeId, appendMonitorBranch: true);
                    break;
                }

                case "openBridgeMonitor":
                {
                    var routeId = node?["routeId"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(routeId))
                        OpenRouteInSerialAssistantMonitor(routeId);
                    break;
                }

                case "newRoute":
                {
                    var modeStr = node?["mode"]?.GetValue<string>();
                    if (Enum.TryParse<SerialRouteMode>(modeStr, out var mode))
                        OpenNewRouteModal(mode);
                    break;
                }

                case "quickPair":
                    await QuickCreatePairAsync();
                    break;

                case "exportBackup":
                    ExportBackup_Click(this, new RoutedEventArgs());
                    break;

                case "importBackup":
                    ImportBackup_Click(this, new RoutedEventArgs());
                    break;

                case "copyText":
                {
                    var text = node?["text"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(text))
                    {
                        Clipboard.SetText(text);
                        ShowCanvasBanner($"已复制到剪贴板：{text}", isError: false);
                    }
                    break;
                }
            }
        }
        catch { }
    }

    private void PushFlowGraphToWebView()
    {
        if (!_flowWebReady || FlowCanvasBrowser.CoreWebView2 is null) return;
        try
        {
            var configs = _engine.SnapshotConfigs();
            var snaps = _engine.SnapshotRuntimes().ToDictionary(s => s.RouteId, StringComparer.OrdinalIgnoreCase);

            var routesPayload = configs.Select(cfg =>
            {
                var snap = snaps[cfg.Id];
                var eps = cfg.Endpoints.Select(epCfg =>
                {
                    var epSnap = snap.Endpoints.FirstOrDefault(e => e.EndpointId == epCfg.Id)
                        ?? SerialRouterEngine.BuildStoppedEndpointSnapshot(epCfg, _engine.VirtualHub);
                    return new
                    {
                        id = epCfg.Id,
                        kind = epCfg.Kind.ToString(),
                        role = epCfg.Role.ToString(),
                        name = epSnap.DisplayName,
                        subtitle = epSnap.Subtitle,
                        format = epSnap.FormatSummary,
                        isActive = epSnap.IsActive,
                        txBps = epSnap.SendBytesPerSecond,
                        rxBps = epSnap.ReceiveBytesPerSecond,
                        x = double.IsNaN(epCfg.CanvasX) ? (double?)null : epCfg.CanvasX,
                        y = double.IsNaN(epCfg.CanvasY) ? (double?)null : epCfg.CanvasY
                    };
                }).ToArray();

                return new
                {
                    id = cfg.Id,
                    name = cfg.Name,
                    mode = cfg.Mode.ToString(),
                    autoStart = cfg.AutoStart,
                    isRunning = snap.IsRunning,
                    totalBps = snap.TotalBytesPerSecond,
                    hubX = double.IsNaN(cfg.HubX) ? (double?)null : cfg.HubX,
                    hubY = double.IsNaN(cfg.HubY) ? (double?)null : cfg.HubY,
                    endpoints = eps
                };
            }).ToArray();

            var envelope = new
            {
                type = "setGraph",
                payload = new
                {
                    selectedRouteId = _selectedRouteId,
                    routes = routesPayload
                }
            };
            FlowCanvasBrowser.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(envelope));
        }
        catch { }
    }

    private void PushFlowMetricsToWebView()
    {
        if (!_flowWebReady || FlowCanvasBrowser.CoreWebView2 is null || FlowCanvasBrowser.Visibility != Visibility.Visible) return;
        try
        {
            var snaps = _engine.SnapshotRuntimes();
            var envelope = new
            {
                type = "updateMetrics",
                payload = new
                {
                    routes = snaps.Select(s => new
                    {
                        id = s.RouteId,
                        isRunning = s.IsRunning,
                        totalBps = s.TotalBytesPerSecond,
                        endpoints = s.Endpoints.Select(ep => new
                        {
                            id = ep.EndpointId,
                            subtitle = ep.Subtitle,
                            format = ep.FormatSummary,
                            isActive = ep.IsActive,
                            txBps = ep.SendBytesPerSecond,
                            rxBps = ep.ReceiveBytesPerSecond
                        }).ToArray()
                    }).ToArray()
                }
            };
            FlowCanvasBrowser.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(envelope));
        }
        catch { }
    }

    private void RequestFlowWebViewFit()
    {
        if (!_flowWebReady || FlowCanvasBrowser.CoreWebView2 is null) return;
        try
        {
            FlowCanvasBrowser.CoreWebView2.PostWebMessageAsJson("{\"type\":\"fitView\"}");
        }
        catch { }
    }
}
