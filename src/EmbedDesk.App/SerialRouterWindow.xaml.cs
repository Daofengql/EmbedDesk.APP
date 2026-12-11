using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Diagnostics;
using EmbedDesk.Infrastructure.SerialRouting;
using Microsoft.Win32;

namespace EmbedDesk.App;

public partial class SerialRouterWindow : Window, IDebugToolWindow, IAsyncDisposable
{
    private static readonly Brush RunningBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4CC9B0"));
    private static readonly Brush WarningBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E0B15A"));
    private static readonly Brush ErrorBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E36D78"));
    private static readonly Brush IdleBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#7F8992"));
    private static readonly Brush SplitterBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#38BDF8"));
    private static readonly Brush MergerBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#A78BFA"));
    private static readonly Brush BridgeBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4CC9B0"));
    private static readonly Brush BusBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E0B15A"));

    private readonly SerialRouterEngine _engine;
    private readonly bool _ownsEngine;
    private readonly Action<string>? _openBridgeMonitor;
    private readonly DispatcherTimer _refreshTimer;
    private readonly ObservableCollection<PortOverviewRow> _allPortRows = [];
    private readonly PrerequisiteInstallerService _prereqInstaller = new();

    private IReadOnlyList<SerialPortDescriptor> _physicalPorts = [];
    private string _activePage = "Topology";
    private bool _railCollapsed;
    private string? _selectedRouteId;
    private bool _trafficHexMode;
    private bool _trafficPaused;
    private long _lastRenderedTrafficSeq;
    private bool _structureDirty = true;
    private bool _cleaned;
    private Task? _shutdown;
    private string? _renamingPortId;
    private string? _renamingRouteId;
    private TaskCompletionSource<ConflictChoice>? _conflictTcs;

    private enum ConflictChoice
    {
        Cancel,
        Primary,
        Secondary
    }

    bool IDebugToolWindow.HasActiveWork => _engine.RunningRouteCount > 0;
    bool IDebugToolWindow.HasUnsavedChanges => false;

    public SerialRouterWindow(SerialRouterEngine engine, bool ownsEngine = false, Action<string>? openBridgeMonitor = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _ownsEngine = ownsEngine;
        _openBridgeMonitor = openBridgeMonitor;
        InitializeComponent();
        WindowTheme.ApplyDarkTitleBar(this);

        AllPortsGrid.ItemsSource = _allPortRows;
        _engine.StateChanged += OnEngineStateChanged;
        _engine.TrafficObserved += OnEngineTrafficObserved;
        NewRouteModalLayer.IsVisibleChanged += (_, _) => SyncFlowWebViewVisibility();
        DiagnosticsModalLayer.IsVisibleChanged += (_, _) => SyncFlowWebViewVisibility();
        RenameModalLayer.IsVisibleChanged += (_, _) => SyncFlowWebViewVisibility();
        RenameRouteModalLayer.IsVisibleChanged += (_, _) => SyncFlowWebViewVisibility();
        ConflictModalLayer.IsVisibleChanged += (_, _) => SyncFlowWebViewVisibility();
        CanvasViewport.ContextMenu = BuildWpfCanvasBlankContextMenu();

        _refreshTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) =>
        {
            if (!IsVisible) return;
            RefreshMetricsAndTraffic();
        }, Dispatcher);

        Loaded += async (_, _) =>
        {
            SelectPage("Topology");
            InitializeFlowCanvasAsync();
            await RefreshPhysicalPortsAsync();
            RebuildAllViews();
            UpdateTrafficModeButtons();
            _refreshTimer.Start();
            if (_engine.SnapshotConfigs().Any(r => r.AutoStart) && _engine.RunningRouteCount == 0)
            {
                _ = Task.Run(() => _engine.StartAutoStartRoutesAsync());
            }
        };
    }

    internal SerialRouterEngine Engine => _engine;

    public void RestoreFromBackground()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        _structureDirty = true;
        RebuildAllViews();
    }

    private void OnEngineStateChanged(object? sender, EventArgs e)
    {
        _structureDirty = true;
        Dispatcher.BeginInvoke(() =>
        {
            if (IsVisible && _structureDirty) RebuildAllViews();
        }, DispatcherPriority.Background);
    }

    private void OnEngineTrafficObserved(object? sender, SerialTrafficEntry entry)
    {
        // Traffic is polled and batch-rendered on the 250ms UI timer.
    }

    private async Task RefreshPhysicalPortsAsync()
    {
        try
        {
            _physicalPorts = await _engine.SerialPortService.ScanAsync();
        }
        catch
        {
            _physicalPorts = [];
        }
    }

    private void RebuildAllViews()
    {
        _structureDirty = false;
        RebuildPalette();
        RebuildTopologyCanvas();
        RebuildInspectorStructure();
        RebuildPortsOverview();
        RebuildVirtualPortsPage();
        RefreshSummaryCounters();
    }

    private void RefreshMetricsAndTraffic()
    {
        if (_structureDirty)
        {
            RebuildAllViews();
            return;
        }
        RefreshSummaryCounters();
        UpdateCanvasLiveMetrics();
        PushFlowMetricsToWebView();
        UpdateInspectorLiveMetrics();
        if (!_trafficPaused) RefreshTrafficMonitor();
    }

    private void RefreshSummaryCounters()
    {
        var snapshots = _engine.SnapshotRuntimes();
        var running = snapshots.Count(s => s.IsRunning);
        RunningSummaryDot.Fill = running > 0 ? RunningBrush : IdleBrush;
        RunningSummaryText.Text = $"{running}/{snapshots.Count} 个连接运行中";

        double totalTx = 0, totalRx = 0;
        foreach (var route in snapshots)
        {
            foreach (var ep in route.Endpoints)
            {
                totalTx += ep.SendBytesPerSecond;
                totalRx += ep.ReceiveBytesPerSecond;
            }
        }
        TotalThroughputText.Text = $"↑ {FormatRate(totalTx)}  ↓ {FormatRate(totalRx)}";
    }

    private void NavPage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string page }) SelectPage(page);
    }

    internal void SelectPage(string page)
    {
        _activePage = page;
        TopologyPage.Visibility = page == "Topology" ? Visibility.Visible : Visibility.Collapsed;
        PortsPage.Visibility = page == "Ports" ? Visibility.Visible : Visibility.Collapsed;
        VirtualPortsPage.Visibility = page == "Virtual" ? Visibility.Visible : Visibility.Collapsed;

        HighlightNav(NavTopologyButton, page == "Topology");
        HighlightNav(NavPortsButton, page == "Ports");
        HighlightNav(NavVirtualButton, page == "Virtual");

        if (page == "Virtual") RebuildVirtualPortsPage();
        else if (page == "Ports") RebuildPortsOverview();
        else if (page == "Topology") RebuildAllViews();
        SyncFlowWebViewVisibility();
    }

    private void HighlightNav(Button button, bool active)
    {
        button.Background = active ? (Brush)FindResource("SelectedBrush") : Brushes.Transparent;
    }

    private void CollapseRail_Click(object sender, RoutedEventArgs e)
    {
        _railCollapsed = !_railCollapsed;
        RailColumn.Width = new GridLength(_railCollapsed ? 48 : 148);
        var labelVis = _railCollapsed ? Visibility.Collapsed : Visibility.Visible;
        RailBrandPanel.Visibility = labelVis;
        NavTopologyText.Visibility = labelVis;
        NavPortsText.Visibility = labelVis;
        NavVirtualText.Visibility = labelVis;
        CollapseRailLabel.Visibility = labelVis;
        RailFooterStatus.Visibility = labelVis;
        CollapseRailIcon.Text = _railCollapsed ? "\uE76C" : "\uE76B";
    }

    private async void RefreshPorts_Click(object sender, RoutedEventArgs e)
    {
        await RefreshPhysicalPortsAsync();
        RebuildAllViews();
    }

    private void RebuildPortsOverview()
    {
        _allPortRows.Clear();
        var managed = _engine.VirtualHub.GetManagedPorts();
        var managedSet = new HashSet<string>(managed.Select(m => m.ComPortName), StringComparer.OrdinalIgnoreCase);

        foreach (var vp in managed)
        {
            _allPortRows.Add(new PortOverviewRow(
                vp.ComPortName,
                "虚拟串口 (usbip-win2)",
                string.IsNullOrEmpty(vp.InUseByRouteName) ? (vp.IsClientOpen ? $"空闲 · 程序已打开 ({vp.ClientFormatSummary})" : "就绪 · 空闲") : $"使用中：{vp.InUseByRouteName}",
                $"{vp.HardwareId} · Bus {vp.BusId}"));
        }

        foreach (var p in _physicalPorts)
        {
            if (managedSet.Contains(p.PortName)) continue;
            var isRemote = p.PortName.StartsWith("remote:", StringComparison.OrdinalIgnoreCase);
            _allPortRows.Add(new PortOverviewRow(
                p.PortName,
                isRemote ? "远程串口" : "物理串口",
                isRemote ? "远程共享" : "本机硬件",
                string.IsNullOrWhiteSpace(p.Description) ? p.DisplayName : p.Description));
        }
    }

    private void RebuildVirtualPortsPage()
    {
        var diag = _engine.VirtualHub.ProbeDiagnostics();
        DriverStatusDot.Fill = diag.UsbIpVhciAvailable ? RunningBrush : ErrorBrush;
        DriverStatusText.Text = diag.Summary;
        InstallUsbIpBannerButton.Visibility = diag.UsbIpVhciAvailable ? Visibility.Collapsed : Visibility.Visible;

        VirtualPortCardsPanel.Children.Clear();
        var managed = _engine.VirtualHub.GetManagedPorts();
        EmptyVirtualPortsHint.Visibility = managed.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var vp in managed)
        {
            VirtualPortCardsPanel.Children.Add(BuildVirtualPortCard(vp));
        }
    }

    private Border BuildVirtualPortCard(ManagedVirtualPortSnapshot vp)
    {
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var nameText = new TextBlock { Text = vp.ComPortName, FontWeight = FontWeights.SemiBold, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
        var badge = new Border
        {
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(6, 1, 6, 1),
            CornerRadius = new CornerRadius(3),
            Background = vp.IsAttached ? new SolidColorBrush(Color.FromArgb(40, 76, 201, 176)) : new SolidColorBrush(Color.FromArgb(40, 227, 109, 120)),
            Child = new TextBlock
            {
                Text = vp.IsClientOpen ? "程序已打开" : (vp.IsAttached ? "就绪" : "离线"),
                FontSize = 10.5,
                Foreground = vp.IsAttached ? RunningBrush : ErrorBrush
            }
        };
        Grid.SetColumn(badge, 1);
        header.Children.Add(nameText);
        header.Children.Add(badge);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        var renameBtn = new Button { Content = "# 更改编号", MinHeight = 24, Height = 24, Padding = new Thickness(8, 1, 8, 1), FontSize = 11, Margin = new Thickness(0, 0, 6, 0) };
        renameBtn.Click += async (_, _) => await RequestRenameVirtualPortAsync(vp);
        var deleteBtn = new Button { Content = "删除", MinHeight = 24, Height = 24, Padding = new Thickness(8, 1, 8, 1), FontSize = 11, Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFB4A5")) };
        deleteBtn.Click += async (_, _) => await RequestDeleteVirtualPortAsync(vp);
        actions.Children.Add(renameBtn);
        actions.Children.Add(deleteBtn);

        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(new TextBlock { Text = vp.HardwareId, FontFamily = new FontFamily("Consolas"), FontSize = 11, Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(0, 4, 0, 0) });
        stack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(vp.InUseByRouteName) ? $"空闲 · {vp.ClientFormatSummary}" : $"被“{vp.InUseByRouteName}”使用 · {vp.ClientFormatSummary}",
            FontSize = 11.5,
            Foreground = (Brush)FindResource("MutedBrush"),
            Margin = new Thickness(0, 5, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        stack.Children.Add(actions);

        var cardBorder = new Border
        {
            Width = 290,
            Margin = new Thickness(4),
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = new CornerRadius(6),
            Background = (Brush)FindResource("SurfaceBrush"),
            BorderBrush = (Brush)FindResource("LineBrush"),
            BorderThickness = new Thickness(1),
            Child = stack
        };
        cardBorder.ContextMenu = BuildVirtualPortCardContextMenu(vp);
        return cardBorder;
    }

    private ContextMenu BuildVirtualPortCardContextMenu(ManagedVirtualPortSnapshot vp)
    {
        var menu = new ContextMenu();
        var token = $"Virtual:{vp.PortId}";
        AddMenuItem(menu, "# 更改 COM 编号...", async () => await RequestRenameVirtualPortAsync(vp));
        AddMenuItem(menu, $"以此创建分流 (1 → N) · {vp.ComPortName}", () => OpenNewRouteWithPresetSource(token, SerialRouteMode.Splitter));
        AddMenuItem(menu, $"以此创建桥接 (1 ↔ 1) · {vp.ComPortName}", () => OpenNewRouteWithPresetSource(token, SerialRouteMode.Bridge));
        AddMenuItem(menu, $"复制端口号 ({vp.ComPortName})", () => CopyToClipboard(vp.ComPortName));
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "卸载删除此虚拟串口...", async () => await RequestDeleteVirtualPortAsync(vp));
        return menu;
    }

    private ContextMenu BuildWpfCanvasBlankContextMenu()
    {
        var menu = new ContextMenu();
        AddMenuItem(menu, "新建分流 (1 → N)...", () => OpenNewRouteModal(SerialRouteMode.Splitter));
        AddMenuItem(menu, "新建合并 (N → 1)...", () => OpenNewRouteModal(SerialRouteMode.Merger));
        AddMenuItem(menu, "新建桥接 (1 ↔ 1)...", () => OpenNewRouteModal(SerialRouteMode.Bridge));
        AddMenuItem(menu, "新建总线 (N ↔ N)...", () => OpenNewRouteModal(SerialRouteMode.Bus));
        AddMenuItem(menu, "一键新建虚拟串口对", async () => await QuickCreatePairAsync());
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "自动整理布局", AutoLayoutAllRoutes);
        AddMenuItem(menu, "自适应居中全部节点", () => ZoomFit_Click(this, new RoutedEventArgs()));
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "导出拓扑配置备份...", () => ExportBackup_Click(this, new RoutedEventArgs()));
        AddMenuItem(menu, "导入拓扑配置备份...", () => ImportBackup_Click(this, new RoutedEventArgs()));
        return menu;
    }

    private void AllPortsGrid_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (AllPortsGrid.SelectedItem is not PortOverviewRow row)
        {
            AllPortsGrid.ContextMenu = null;
            return;
        }

        var menu = new ContextMenu();
        AddMenuItem(menu, $"复制端口号 ({row.PortName})", () => CopyToClipboard(row.PortName));
        AddMenuItem(menu, $"复制硬件标识 ({row.Detail})", () => CopyToClipboard(row.Detail));

        var vp = _engine.VirtualHub.GetManagedPorts().FirstOrDefault(p => string.Equals(p.ComPortName, row.PortName, StringComparison.OrdinalIgnoreCase));
        if (vp is not null)
        {
            menu.Items.Add(new Separator());
            AddMenuItem(menu, $"新建分流路由使用 {vp.ComPortName}...", () => OpenNewRouteWithPresetSource($"Virtual:{vp.PortId}", SerialRouteMode.Splitter));
            AddMenuItem(menu, "# 更改虚拟 COM 编号...", async () => await RequestRenameVirtualPortAsync(vp));
            AddMenuItem(menu, "卸载删除此虚拟串口...", async () => await RequestDeleteVirtualPortAsync(vp));
        }
        else if (!row.PortName.StartsWith("remote:", StringComparison.OrdinalIgnoreCase))
        {
            menu.Items.Add(new Separator());
            AddMenuItem(menu, $"新建分流路由使用 {row.PortName}...", () => OpenNewRouteWithPresetSource($"Physical:{row.PortName}", SerialRouteMode.Splitter));
            AddMenuItem(menu, $"新建桥接路由使用 {row.PortName}...", () => OpenNewRouteWithPresetSource($"Physical:{row.PortName}", SerialRouteMode.Bridge));
        }

        menu.Items.Add(new Separator());
        AddMenuItem(menu, "刷新列表", () => RefreshPorts_Click(this, new RoutedEventArgs()));
        AllPortsGrid.ContextMenu = menu;
    }

    private async void CreateStandaloneVirtualPort_Click(object sender, RoutedEventArgs e)
    {
        VirtualNewPortButton.IsEnabled = false;
        try
        {
            var created = await _engine.CreateStandaloneVirtualPortAsync();
            RebuildAllViews();
            ShowCanvasBanner($"已挂载新的系统虚拟串口：{created.ComPortName}", isError: false);
        }
        catch (Exception ex)
        {
            var diag = _engine.VirtualHub.ProbeDiagnostics();
            var choice = await ShowConflictDialogAsync(
                "创建虚拟串口失败",
                ex.Message,
                !diag.UsbIpVhciAvailable
                    ? "未检测到 usbip-win2 虚拟主机控制器驱动（usbip2_ude），可直接自动下载安装。"
                    : (!diag.IsAdministrator ? "注意：部分端口分配/修改操作可能需要管理员权限。" : null),
                "知道了",
                !diag.UsbIpVhciAvailable ? "自动下载安装驱动" : "查看驱动诊断",
                isDanger: true);
            if (choice == ConflictChoice.Secondary)
            {
                if (!diag.UsbIpVhciAvailable) RunAutoInstallUsbIp(sender, e);
                else OpenDiagnostics_Click(sender, e);
            }
        }
        finally
        {
            VirtualNewPortButton.IsEnabled = true;
        }
    }

    private async void QuickCreatePair_Click(object sender, RoutedEventArgs e) => await QuickCreatePairAsync();

    private async Task QuickCreatePairAsync()
    {
        QuickPairButton.IsEnabled = false;
        VirtualNewPairButton.IsEnabled = false;
        try
        {
            var route = await _engine.CreateVirtualPairRouteAsync(startImmediately: true);
            AssignNextFreeRouteLayout(route.Id);
            _selectedRouteId = route.Id;
            SelectPage("Topology");
            RebuildAllViews();
            ZoomFit_Click(this, new RoutedEventArgs());
            RequestFlowWebViewFit();
        }
        catch (Exception ex)
        {
            var diag = _engine.VirtualHub.ProbeDiagnostics();
            var choice = await ShowConflictDialogAsync(
                "创建虚拟串口对失败",
                ex.Message,
                !diag.UsbIpVhciAvailable
                    ? "请先安装微软签名的 usbip-win2 驱动后重试。"
                    : null,
                "知道了",
                !diag.UsbIpVhciAvailable ? "自动下载安装驱动" : null,
                isDanger: true);
            if (choice == ConflictChoice.Secondary)
                RunAutoInstallUsbIp(this, new RoutedEventArgs());
        }
        finally
        {
            QuickPairButton.IsEnabled = true;
            VirtualNewPairButton.IsEnabled = true;
        }
    }

    private void OpenDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        PopulateDiagnostics();
        DiagnosticsModalLayer.Visibility = Visibility.Visible;
    }

    private void RefreshDiagnostics_Click(object sender, RoutedEventArgs e) => PopulateDiagnostics();

    private void CloseDiagnostics_Click(object sender, RoutedEventArgs e) => DiagnosticsModalLayer.Visibility = Visibility.Collapsed;

    private void PopulateDiagnostics()
    {
        var d = _engine.VirtualHub.ProbeDiagnostics();
        var wv2 = _prereqInstaller.ProbeStatus(PrerequisiteKind.WebView2Runtime);
        DiagSummaryText.Text = d.Summary;
        var sb = new StringBuilder();
        sb.AppendLine($"管理员权限：{(d.IsAdministrator ? "已获取" : "未获取（创建/重命名虚拟 COM 需要管理员权限）")}");
        sb.AppendLine($"usbip2_ude 内核驱动服务：{(d.UsbIpServiceInstalled ? "已安装" : "未安装")}");
        sb.AppendLine($"VHCI 控制器设备接口：{(d.UsbIpVhciAvailable ? "可用" : "不可用")}");
        sb.AppendLine($"Windows 内置 usbser 服务：{(d.UsbSerServiceInstalled ? "已存在" : "未检测到")}");
        sb.AppendLine($"当前 VHCI 挂载虚拟设备数：{d.ActiveUsbIpDevices}");
        sb.AppendLine($"WebView2 运行环境：{wv2.Summary}");
        if (!string.IsNullOrEmpty(d.UsbIpInterfacePath))
            sb.AppendLine($"接口路径：{d.UsbIpInterfacePath}");
        if (!string.IsNullOrEmpty(d.ErrorDetail))
            sb.AppendLine($"诊断错误：{d.ErrorDetail}");
        DiagDetailsBox.Text = sb.ToString().TrimEnd();

        InstallUsbIpDiagButton.Content = d.UsbIpVhciAvailable ? "重新安装 / 修复 usbip-win2" : "自动下载安装 usbip-win2";
        InstallWebView2DiagButton.Visibility = wv2.IsInstalled ? Visibility.Collapsed : Visibility.Visible;
    }

    private void AutoInstallUsbIp_Click(object sender, RoutedEventArgs e) => RunAutoInstallUsbIp(sender, e);

    private void RunAutoInstallUsbIp(object? sender, RoutedEventArgs e)
    {
        var result = PrerequisiteInstallWindow.ShowAndInstall(this, _prereqInstaller, PrerequisiteKind.UsbIpWin2Driver, startImmediately: false);
        PopulateDiagnostics();
        RebuildAllViews();
        if (result?.Succeeded == true)
            ShowCanvasBanner(result.Message);
    }

    private void InstallWebView2_Click(object sender, RoutedEventArgs e)
    {
        var result = PrerequisiteInstallWindow.ShowAndInstall(this, _prereqInstaller, PrerequisiteKind.WebView2Runtime, startImmediately: true);
        PopulateDiagnostics();
        if (result?.Succeeded == true && !result.NeedsRestart)
        {
            _flowWebFailed = false;
            SyncFlowWebViewVisibility();
            InitializeFlowCanvasAsync();
            ShowCanvasBanner(result.Message);
        }
    }

    private void OpenUsbIpReleases_Click(object sender, RoutedEventArgs e)
    {
        const string url = PrerequisiteInstallerService.UsbIpReleasesPageUrl;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { ShowCanvasBanner($"无法自动打开浏览器，请手动访问：{url}"); }
    }

    private void OpenRenameModal(ManagedVirtualPortSnapshot vp)
    {
        _renamingPortId = vp.PortId;
        RenameCurrentText.Text = $"当前端口：{vp.ComPortName}（{vp.HardwareId}）";
        RenameTargetBox.Text = vp.ComPortName;
        RenameErrorText.Visibility = Visibility.Collapsed;
        RenameModalLayer.Visibility = Visibility.Visible;
        RenameTargetBox.Focus();
        RenameTargetBox.SelectAll();
    }

    private void CloseRenameModal_Click(object sender, RoutedEventArgs e)
    {
        _renamingPortId = null;
        RenameModalLayer.Visibility = Visibility.Collapsed;
    }

    private async void ConfirmRenameModal_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_renamingPortId)) return;
        RenameConfirmButton.IsEnabled = false;
        RenameErrorText.Visibility = Visibility.Collapsed;
        try
        {
            await _engine.RenameVirtualPortAsync(_renamingPortId, RenameTargetBox.Text);
            RenameModalLayer.Visibility = Visibility.Collapsed;
            _renamingPortId = null;
            RebuildAllViews();
        }
        catch (Exception ex)
        {
            RenameErrorText.Text = ex.Message;
            RenameErrorText.Visibility = Visibility.Visible;
        }
        finally
        {
            RenameConfirmButton.IsEnabled = true;
        }
    }

    private void OpenRenameRouteModal(SerialRouteConfig cfg)
    {
        _renamingRouteId = cfg.Id;
        RenameRouteSubtitleText.Text = $"当前：{cfg.Name}（{ModeLabel(cfg.Mode)} · {cfg.Endpoints.Count} 个端点）";
        RenameRouteBox.Text = cfg.Name;
        RenameRouteErrorText.Visibility = Visibility.Collapsed;
        RenameRouteModalLayer.Visibility = Visibility.Visible;
        RenameRouteBox.Focus();
        RenameRouteBox.SelectAll();
    }

    private void CloseRenameRouteModal_Click(object sender, RoutedEventArgs e)
    {
        _renamingRouteId = null;
        RenameRouteModalLayer.Visibility = Visibility.Collapsed;
    }

    private void ConfirmRenameRouteModal_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_renamingRouteId)) return;
        var nextName = RenameRouteBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(nextName))
        {
            RenameRouteErrorText.Text = "请输入路由名称。";
            RenameRouteErrorText.Visibility = Visibility.Visible;
            return;
        }
        _engine.UpdateRouteMetadata(_renamingRouteId, name: nextName);
        _renamingRouteId = null;
        RenameRouteModalLayer.Visibility = Visibility.Collapsed;
        RebuildAllViews();
    }

    // ==================== Conflict & Confirmation Dialog Engine ====================

    private Task<ConflictChoice> ShowConflictDialogAsync(
        string title,
        string message,
        string? detail,
        string primaryLabel,
        string? secondaryLabel = null,
        string cancelLabel = "取消",
        bool isDanger = false,
        bool showCancel = true)
    {
        if (_conflictTcs is not null && !_conflictTcs.Task.IsCompleted)
            _conflictTcs.TrySetResult(ConflictChoice.Cancel);

        _conflictTcs = new TaskCompletionSource<ConflictChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        ConflictTitleText.Text = title;
        ConflictMessageText.Text = message;

        if (!string.IsNullOrWhiteSpace(detail))
        {
            ConflictDetailText.Text = detail;
            ConflictDetailBorder.Visibility = Visibility.Visible;
        }
        else
        {
            ConflictDetailBorder.Visibility = Visibility.Collapsed;
        }

        ConflictIconText.Text = isDanger ? "\uEA39" : "\uE7BA";
        ConflictIconText.Foreground = isDanger ? ErrorBrush : WarningBrush;
        ConflictIconBadge.Background = new SolidColorBrush(isDanger ? Color.FromArgb(46, 227, 109, 120) : Color.FromArgb(46, 224, 177, 90));

        ConflictPrimaryButton.Content = primaryLabel;
        if (isDanger)
        {
            ConflictPrimaryButton.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#B93E4A"));
            ConflictPrimaryButton.BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D25864"));
            ConflictPrimaryButton.Foreground = Brushes.White;
        }
        else
        {
            ConflictPrimaryButton.ClearValue(BackgroundProperty);
            ConflictPrimaryButton.ClearValue(BorderBrushProperty);
            ConflictPrimaryButton.ClearValue(ForegroundProperty);
        }
        ConflictCancelButton.Content = cancelLabel;
        ConflictCancelButton.Visibility = showCancel ? Visibility.Visible : Visibility.Collapsed;

        if (!string.IsNullOrWhiteSpace(secondaryLabel))
        {
            ConflictSecondaryButton.Content = secondaryLabel;
            ConflictSecondaryButton.Visibility = Visibility.Visible;
        }
        else
        {
            ConflictSecondaryButton.Visibility = Visibility.Collapsed;
        }

        ConflictModalLayer.Visibility = Visibility.Visible;
        return _conflictTcs.Task;
    }

    private void ConflictPrimary_Click(object sender, RoutedEventArgs e) => ResolveConflictModal(ConflictChoice.Primary);
    private void ConflictSecondary_Click(object sender, RoutedEventArgs e) => ResolveConflictModal(ConflictChoice.Secondary);
    private void ConflictCancel_Click(object sender, RoutedEventArgs e) => ResolveConflictModal(ConflictChoice.Cancel);

    private void ResolveConflictModal(ConflictChoice choice)
    {
        ConflictModalLayer.Visibility = Visibility.Collapsed;
        _conflictTcs?.TrySetResult(choice);
    }

    internal async Task RequestDeleteRouteAsync(string routeId)
    {
        var cfg = _engine.GetRouteConfig(routeId);
        if (cfg is null) return;

        var snap = _engine.SnapshotRuntimes().FirstOrDefault(s => string.Equals(s.RouteId, routeId, StringComparison.OrdinalIgnoreCase));
        var isRunning = snap is { IsRunning: true };
        var openClients = _engine.VirtualHub.GetManagedPorts()
            .Where(vp => cfg.Endpoints.Any(ep => ep.Kind == SerialEndpointKind.VirtualCom && string.Equals(ep.VirtualPortId, vp.PortId, StringComparison.OrdinalIgnoreCase)) && vp.IsClientOpen)
            .Select(vp => vp.ComPortName)
            .ToArray();

        string title = isRunning ? "停止并删除运行中的路由" : "删除串口路由";
        string msg = isRunning
            ? $"路由“{cfg.Name}”当前正在运行转发。删除将立即停止收发并释放其占用的端口。"
            : $"确定永久删除路由“{cfg.Name}”吗？";
        var details = new List<string>();
        if (openClients.Length > 0)
            details.Add($"外部串口警告：{string.Join("、", openClients)} 当前正被其他软件打开，删除会断开外部程序连接。");
        var virtualComCount = cfg.Endpoints.Count(e => e.Kind == SerialEndpointKind.VirtualCom);
        if (virtualComCount > 0)
            details.Add($"影响：{cfg.Endpoints.Count} 个关联端点配置将被移除（独立创建的虚拟串口保留在「虚拟串口」页中）。");

        var choice = await ShowConflictDialogAsync(
            title,
            msg,
            details.Count > 0 ? string.Join("\n", details) : null,
            isRunning ? "停止并删除" : "删除",
            null,
            "取消",
            isDanger: true);
        if (choice != ConflictChoice.Primary) return;

        try
        {
            await _engine.RemoveRouteAsync(cfg.Id);
            if (string.Equals(_selectedRouteId, cfg.Id, StringComparison.OrdinalIgnoreCase))
            {
                _selectedRouteId = _engine.SnapshotConfigs().FirstOrDefault()?.Id;
                _lastRenderedTrafficSeq = 0;
            }
            RebuildAllViews();
            if (_activePage == "Topology" && _selectedRouteId is null)
                TrafficMonitorBox.Text = "选择一个运行中的路由后，这里将实时展示各端点的往来帧数据。";
        }
        catch (Exception ex)
        {
            await ShowConflictDialogAsync("删除路由失败", ex.Message, null, "知道了", null, showCancel: false, isDanger: true);
        }
    }

    internal async Task RequestRemoveEndpointAsync(string routeId, string endpointId)
    {
        var cfg = _engine.GetRouteConfig(routeId);
        if (cfg is null) return;

        var epCfg = cfg.Endpoints.FirstOrDefault(e => string.Equals(e.Id, endpointId, StringComparison.OrdinalIgnoreCase));
        if (epCfg is null) return;
        var (epName, _, _) = SerialRouterEngine.DescribeEndpoint(epCfg, _engine.VirtualHub);

        var activeCount = cfg.Endpoints.Count(e => e.Role != SerialEndpointRole.Monitor);
        if (epCfg.Role != SerialEndpointRole.Monitor && activeCount <= 2)
        {
            var conflictChoice = await ShowConflictDialogAsync(
                "端点数量冲突",
                $"路由“{cfg.Name}”目前仅有 {activeCount} 个通信端点（最低要求 2 个），无法单独移除“{epName}”。",
                "您可以直接删除整条路由，或者打开编辑器替换该端点。",
                "删除整条路由",
                "编辑路由端点...",
                isDanger: true);
            if (conflictChoice == ConflictChoice.Primary)
                await RequestDeleteRouteAsync(routeId);
            else if (conflictChoice == ConflictChoice.Secondary)
                OpenEditRouteModal(routeId);
            return;
        }

        if (epCfg.Role == SerialEndpointRole.Primary && cfg.Mode is SerialRouteMode.Splitter or SerialRouteMode.Merger)
        {
            var primaryChoice = await ShowConflictDialogAsync(
                "主端点不可直接移除",
                $"在{ModeLabel(cfg.Mode)}模式下，“{epName}”是唯一的主{(cfg.Mode == SerialRouteMode.Splitter ? "源" : "输出")}端点，直接移除会破坏拓扑结构。",
                "请在「编辑路由」中替换主端口，或直接删除整条路由。",
                "打开编辑替换...",
                "删除整条路由");
            if (primaryChoice == ConflictChoice.Primary) OpenEditRouteModal(routeId);
            else if (primaryChoice == ConflictChoice.Secondary) await RequestDeleteRouteAsync(routeId);
            return;
        }

        var running = _engine.SnapshotRuntimes().FirstOrDefault(s => s.RouteId == routeId)?.IsRunning == true;
        var confirmChoice = await ShowConflictDialogAsync(
            "确认移除端点",
            $"确定将“{epName}”从路由“{cfg.Name}”中移除吗？",
            running ? "该路由正在运行，移除端点时会短暂停顿并重启其余端点。" : null,
            "移除端点",
            null,
            isDanger: true);
        if (confirmChoice != ConflictChoice.Primary) return;

        try
        {
            await _engine.RemoveEndpointFromRouteAsync(routeId, endpointId);
            RebuildAllViews();
        }
        catch (Exception ex)
        {
            await ShowConflictDialogAsync("移除端点失败", ex.Message, null, "知道了", null, showCancel: false, isDanger: true);
        }
    }

    internal async Task RequestDeleteVirtualPortAsync(ManagedVirtualPortSnapshot vp)
    {
        var livePort = _engine.VirtualHub.GetManagedPorts().FirstOrDefault(p => string.Equals(p.PortId, vp.PortId, StringComparison.OrdinalIgnoreCase)) ?? vp;
        if (!string.IsNullOrEmpty(livePort.InUseByRouteName))
        {
            var activeRoute = _engine.SnapshotConfigs().FirstOrDefault(r =>
                r.Endpoints.Any(e => e.Kind == SerialEndpointKind.VirtualCom && string.Equals(e.VirtualPortId, livePort.PortId, StringComparison.OrdinalIgnoreCase))
                && _engine.SnapshotRuntimes().FirstOrDefault(rt => rt.RouteId == r.Id)?.IsRunning == true);

            if (activeRoute is not null)
            {
                var choice = await ShowConflictDialogAsync(
                    $"删除冲突：{livePort.ComPortName} 正在使用中",
                    $"虚拟串口 {livePort.ComPortName} 正被运行中的路由“{activeRoute.Name}”占用，无法直接卸载。",
                    livePort.IsClientOpen
                        ? $"此外，当前已有外部软件打开该串口（{livePort.ClientFormatSummary}），强制停止路由会一并断开外部句柄。"
                        : $"您可以一键停止“{activeRoute.Name}”并卸载 {livePort.ComPortName}，或前往查看该路由。",
                    "停止占用路由并删除",
                    "查看占用路由",
                    isDanger: true);
                if (choice == ConflictChoice.Secondary)
                {
                    _selectedRouteId = activeRoute.Id;
                    SelectPage("Topology");
                    RebuildAllViews();
                    return;
                }
                if (choice != ConflictChoice.Primary) return;

                try
                {
                    await _engine.StopRouteAsync(activeRoute.Id);
                    await _engine.RemoveVirtualPortAsync(livePort.PortId);
                    RebuildAllViews();
                    ShowCanvasBanner($"已停止“{activeRoute.Name}”并卸载虚拟串口 {livePort.ComPortName}。", isError: false);
                }
                catch (Exception ex)
                {
                    await ShowConflictDialogAsync("卸载虚拟串口失败", ex.Message, null, "知道了", null, showCancel: false, isDanger: true);
                }
                return;
            }

            // Occupied by another app service (e.g. Connection Center remote serial mapping)
            await ShowConflictDialogAsync(
                $"无法删除：{livePort.ComPortName} 被外部会话占用",
                $"虚拟串口 {livePort.ComPortName} 当前正被“{livePort.InUseByRouteName}”占用。",
                "请先前往「连接中心」停用对应远程映射规则后，再删除此虚拟串口。",
                "知道了",
                null,
                showCancel: false);
            return;
        }

        var referencingRoutes = _engine.FindRoutesReferencingVirtualPort(livePort.PortId);
        if (referencingRoutes.Count > 0)
        {
            var names = string.Join("、", referencingRoutes.Select(r => $"“{r.Name}”"));
            var detailLines = new List<string> { $"受影响路由：{names}（卸载后将自动恢复为“自动分配 COM”，下次启动该路由时会按需重新生成）。" };
            if (livePort.IsClientOpen)
                detailLines.Add($"警告：外部软件当前正打开 {livePort.ComPortName}（{livePort.ClientFormatSummary}）。");

            var refChoice = await ShowConflictDialogAsync(
                $"卸载冲突：{livePort.ComPortName} 仍被路由配置引用",
                $"虽然关联路由已停止，但仍有 {referencingRoutes.Count} 条路由引用了固定虚拟串口 {livePort.ComPortName}。是否确认强制卸载并清理绑定？",
                string.Join("\n", detailLines),
                "卸载并解除绑定",
                "前往查看路由",
                isDanger: true);
            if (refChoice == ConflictChoice.Secondary)
            {
                _selectedRouteId = referencingRoutes[0].Id;
                SelectPage("Topology");
                RebuildAllViews();
                return;
            }
            if (refChoice != ConflictChoice.Primary) return;
        }
        else if (livePort.IsClientOpen)
        {
            var openChoice = await ShowConflictDialogAsync(
                $"外部软件占用警告：{livePort.ComPortName}",
                $"当前有外部软件正在读写 {livePort.ComPortName}（{livePort.ClientFormatSummary}）。",
                "继续卸载将从虚拟 USB 控制器拔出该设备，导致外部串口通信立即中断。",
                "仍要卸载删除",
                null,
                isDanger: true);
            if (openChoice != ConflictChoice.Primary) return;
        }
        else
        {
            var confirmChoice = await ShowConflictDialogAsync(
                "确认卸载虚拟串口",
                $"确定卸载并删除虚拟串口 {livePort.ComPortName}（{livePort.HardwareId}）吗？",
                null,
                "卸载删除",
                null,
                isDanger: false);
            if (confirmChoice != ConflictChoice.Primary) return;
        }

        try
        {
            await _engine.RemoveVirtualPortAsync(livePort.PortId);
            RebuildAllViews();
            ShowCanvasBanner($"已卸载虚拟串口 {livePort.ComPortName}。", isError: false);
        }
        catch (Exception ex)
        {
            await ShowConflictDialogAsync("卸载虚拟串口失败", ex.Message, null, "知道了", null, showCancel: false, isDanger: true);
        }
    }

    internal async Task RequestRenameVirtualPortAsync(ManagedVirtualPortSnapshot vp)
    {
        var livePort = _engine.VirtualHub.GetManagedPorts().FirstOrDefault(p => string.Equals(p.PortId, vp.PortId, StringComparison.OrdinalIgnoreCase)) ?? vp;
        if (!string.IsNullOrEmpty(livePort.InUseByRouteName))
        {
            var activeRoute = _engine.SnapshotConfigs().FirstOrDefault(r =>
                r.Endpoints.Any(e => e.Kind == SerialEndpointKind.VirtualCom && string.Equals(e.VirtualPortId, livePort.PortId, StringComparison.OrdinalIgnoreCase))
                && _engine.SnapshotRuntimes().FirstOrDefault(rt => rt.RouteId == r.Id)?.IsRunning == true);
            if (activeRoute is null)
            {
                await ShowConflictDialogAsync(
                    "无法更改 COM 编号",
                    $"虚拟串口 {livePort.ComPortName} 当前正被“{livePort.InUseByRouteName}”占用，请先前往「连接中心」停用对应映射。",
                    null, "知道了", null, showCancel: false);
                return;
            }

            var choice = await ShowConflictDialogAsync(
                $"更改编号冲突：{livePort.ComPortName} 正在使用中",
                $"更改虚拟 COM 编号需要短时断开并重新挂载 USB 虚拟设备，当前路由“{activeRoute.Name}”正在运行中。",
                "建议先停止路由再改编号；或由程序自动为您停止、改名并按需要重启。",
                "停止路由并继续改编号",
                "强行直接改编号");
            if (choice == ConflictChoice.Cancel) return;
            if (choice == ConflictChoice.Primary)
            {
                await _engine.StopRouteAsync(activeRoute.Id);
                RebuildAllViews();
                livePort = _engine.VirtualHub.GetManagedPorts().FirstOrDefault(p => string.Equals(p.PortId, vp.PortId, StringComparison.OrdinalIgnoreCase)) ?? vp;
            }
        }
        else if (livePort.IsClientOpen)
        {
            var choice = await ShowConflictDialogAsync(
                $"外部软件正在使用 {livePort.ComPortName}",
                $"当前有外部软件已打开 {livePort.ComPortName}（{livePort.ClientFormatSummary}），修改编号会使外部串口句柄失效。",
                null, "继续更改编号", null);
            if (choice != ConflictChoice.Primary) return;
        }

        OpenRenameModal(livePort);
    }

    internal async Task RequestRenameVirtualPortByEndpointAsync(string routeId, string endpointId)
    {
        var cfg = _engine.GetRouteConfig(routeId);
        var ep = cfg?.Endpoints.FirstOrDefault(e => string.Equals(e.Id, endpointId, StringComparison.OrdinalIgnoreCase));
        if (ep is null) return;

        ManagedVirtualPortSnapshot? target = null;
        if (!string.IsNullOrWhiteSpace(ep.VirtualPortId) && _engine.VirtualHub.TryGetPort(ep.VirtualPortId, out var port))
            target = port!.Snapshot();
        else if (!string.IsNullOrWhiteSpace(ep.PreferredComPort) && _engine.VirtualHub.TryGetPort(ep.PreferredComPort, out port))
            target = port!.Snapshot();

        if (target is null)
        {
            var editChoice = await ShowConflictDialogAsync(
                "尚未挂载系统虚拟串口",
                "此虚拟串口端点采用按需自动创建配置，尚未实际挂载。请先启动路由或进入「编辑路由」指定/创建端口。",
                null, "编辑此路由...", null);
            if (editChoice == ConflictChoice.Primary)
                OpenEditRouteModal(routeId);
            return;
        }

        await RequestRenameVirtualPortAsync(target);
    }

    internal async Task RequestAddEndpointToRouteAsync(string routeId)
    {
        var cfg = _engine.GetRouteConfig(routeId);
        if (cfg is null) return;

        if (cfg.Mode == SerialRouteMode.Bridge)
        {
            var choice = await ShowConflictDialogAsync(
                "桥接模式仅支持 2 个端点",
                $"路由“{cfg.Name}”当前是 1 ↔ 1 桥接模式。要为其添加第 3 个及以上端点，需要先转为「总线 (N ↔ N)」模式。",
                "转为总线后，您可在编辑窗口直接追加更多串口、模拟器或网络端口。",
                "转为总线并添加端点",
                "新建一条分流路由");
            if (choice == ConflictChoice.Secondary)
                OpenNewRouteModal(SerialRouteMode.Splitter);
            else if (choice == ConflictChoice.Primary)
                OpenEditRouteModal(routeId, appendNewEndpoint: true, upgradeMode: SerialRouteMode.Bus);
            return;
        }

        OpenEditRouteModal(routeId, appendNewEndpoint: true);
    }

    internal void OpenRouteInSerialAssistantMonitor(string routeId)
    {
        if (string.IsNullOrWhiteSpace(routeId)) return;
        if (_openBridgeMonitor is not null)
        {
            _openBridgeMonitor(routeId);
            return;
        }
        ShowCanvasBanner("独立测试窗口模式下未绑定主窗口「调试助手」，可附加只读监控分支（虚拟 COM / TCP）进行旁路抓包。", isError: false);
    }

    private void BackupMenu_Click(object sender, RoutedEventArgs e)
    {
        BackupContextMenu.PlacementTarget = BackupMenuButton;
        BackupContextMenu.IsOpen = true;
    }

    private void ExportBackup_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "导出串口拓扑配置备份",
            Filter = "JSON 配置文件|*.json",
            FileName = $"serial-topology-{DateTime.Now:yyyyMMdd}.json"
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dlg.FileName, _engine.ExportBackupJson(), Encoding.UTF8);
            ShowCanvasBanner("已成功导出串口拓扑配置备份。", isError: false);
        }
        catch (Exception ex) { ShowCanvasBanner($"导出失败：{ex.Message}"); }
    }

    private async void ImportBackup_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "导入串口拓扑配置备份",
            Filter = "JSON 配置文件|*.json|所有文件|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var json = File.ReadAllText(dlg.FileName, Encoding.UTF8);
            var count = await _engine.ImportBackupJsonAsync(json);
            _selectedRouteId = _engine.SnapshotConfigs().FirstOrDefault()?.Id;
            RebuildAllViews();
            ShowCanvasBanner($"已导入 {count} 条串口路由配置（请手动启动）。", isError: false);
        }
        catch (Exception ex) { ShowCanvasBanner($"导入失败：{ex.Message}"); }
    }

    private void ShowCanvasBanner(string message, bool isError = true)
    {
        CanvasBannerText.Text = message;
        CanvasBanner.Background = isError
            ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2A1D20"))
            : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#182B28"));
        CanvasBanner.BorderBrush = isError ? ErrorBrush : RunningBrush;
        CanvasBannerText.Foreground = isError
            ? new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFB8BE"))
            : RunningBrush;
        CanvasBanner.Visibility = Visibility.Visible;
    }

    private void DismissBanner_Click(object sender, RoutedEventArgs e) => CanvasBanner.Visibility = Visibility.Collapsed;

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (!_cleaned)
        {
            e.Cancel = true;
            base.OnClosing(e);
            if (_shutdown is not null) return;
            if (_engine.RunningRouteCount > 0 && !_ownsEngine)
            {
                Hide();
                return;
            }
            await ShutdownAsync();
            _ = Dispatcher.BeginInvoke(new Action(Close));
            return;
        }
        base.OnClosing(e);
    }

    public Task ShutdownAsync() => _shutdown ??= ShutdownCoreAsync();
    public ValueTask DisposeAsync() => new(ShutdownAsync());

    private async Task ShutdownCoreAsync()
    {
        IsEnabled = false;
        _refreshTimer.Stop();
        _engine.StateChanged -= OnEngineStateChanged;
        _engine.TrafficObserved -= OnEngineTrafficObserved;
        try { FlowCanvasBrowser.Dispose(); } catch { }
        if (_ownsEngine) await _engine.DisposeAsync();
        _cleaned = true;
    }

    private static Brush ModeBrush(SerialRouteMode mode) => mode switch
    {
        SerialRouteMode.Splitter => SplitterBrush,
        SerialRouteMode.Merger => MergerBrush,
        SerialRouteMode.Bridge => BridgeBrush,
        SerialRouteMode.Bus => BusBrush,
        _ => RunningBrush
    };

    private static string ModeLabel(SerialRouteMode mode) => mode switch
    {
        SerialRouteMode.Splitter => "分流",
        SerialRouteMode.Merger => "合并",
        SerialRouteMode.Bridge => "桥接",
        SerialRouteMode.Bus => "总线",
        _ => "路由"
    };

    private static string ModeGlyph(SerialRouteMode mode) => mode switch
    {
        SerialRouteMode.Splitter => "\uE839",
        SerialRouteMode.Merger => "\uE8AB",
        SerialRouteMode.Bridge => "\uE8CB",
        SerialRouteMode.Bus => "\uE968",
        _ => "\uE8CB"
    };

    private static string FormatBytes(long bytes)
    {
        double val = bytes;
        string[] units = ["B", "KB", "MB", "GB"];
        var idx = 0;
        while (val >= 1024 && idx < units.Length - 1) { val /= 1024; idx++; }
        return val.ToString(idx == 0 ? "0" : "0.1", CultureInfo.InvariantCulture) + " " + units[idx];
    }

    private static string FormatRate(double bps)
    {
        if (bps < 0.5) return "0 B/s";
        string[] units = ["B/s", "KB/s", "MB/s", "GB/s"];
        var idx = 0;
        while (bps >= 1024 && idx < units.Length - 1) { bps /= 1024; idx++; }
        return bps.ToString(idx == 0 ? "0" : "0.1", CultureInfo.InvariantCulture) + " " + units[idx];
    }

    private sealed record PortOverviewRow(string PortName, string TypeLabel, string StatusLabel, string Detail);
}
