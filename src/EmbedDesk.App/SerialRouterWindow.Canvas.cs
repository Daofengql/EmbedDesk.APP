using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using EmbedDesk.Infrastructure.SerialRouting;

namespace EmbedDesk.App;

public partial class SerialRouterWindow
{
    private const double EndpointNodeWidth = 222;
    private const double EndpointNodeHeight = 82;
    private const double HubNodeWidth = 232;
    private const double HubNodeHeight = 86;
    private const double LayoutLeftX = 36;
    private const double LayoutHubX = 312;
    private const double LayoutRightX = 598;
    private const double LayoutVerticalGap = 104;
    private const double LayoutRowGap = 72;

    private readonly Dictionary<string, Border> _hubCards = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Border> _endpointCards = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (TextBlock TxText, TextBlock RxText, TextBlock SubText, Ellipse Dot)> _endpointMetricRefs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (TextBlock StatusText, TextBlock RateText, Button ToggleButton, Border Card, Ellipse Dot)> _hubMetricRefs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (TextBlock TxTotal, TextBlock TxRate, TextBlock RxTotal, TextBlock RxRate, TextBlock Dropped, TextBlock FormatText, Ellipse Dot)> _inspectorMetricRefs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Point> _nodePositions = new(StringComparer.OrdinalIgnoreCase);

    private bool _panningCanvas;
    private bool _userAdjustedViewport;
    private Point _panStartScreen;
    private Matrix _panStartMatrix;
    private string? _draggingNodeKey;
    private string? _draggingRouteId;
    private Point _dragStartCanvas;
    private Point _dragNodeOrigin;
    private bool _draggingMoved;
    private Point? _paletteDragStart;
    private string? _paletteDragToken;
    private bool _updatingInspector;

    // ==================== Left Palette ====================

    private void RebuildPalette()
    {
        BuiltinSourcesPanel.Children.Clear();
        BuiltinSourcesPanel.Children.Add(BuildPaletteCard("FileSource", "\uE8A5", "文件", "原始字节 / 按行 / .edbgtrace", "#9CC5D4", null));
        BuiltinSourcesPanel.Children.Add(BuildPaletteCard("Nmea0183", "\uE707", "NMEA 0183 模拟器", "GPS / 航向 / 速度 / 噪声", "#38BDF8", null));
        BuiltinSourcesPanel.Children.Add(BuildPaletteCard("Nmea2000", "\uE968", "NMEA 2000 模拟器", "PGN Actisense / SeaSmart", "#A78BFA", null));
        BuiltinSourcesPanel.Children.Add(BuildPaletteCard("TcpServer", "\uE774", "TCP / UDP 网络", "桥接或分流至网络套接字", "#4CC9B0", null));

        PaletteVirtualPortsPanel.Children.Clear();
        var managed = _engine.VirtualHub.GetManagedPorts();
        if (managed.Count == 0)
        {
            PaletteVirtualPortsPanel.Children.Add(new TextBlock
            {
                Text = "暂无虚拟串口",
                Foreground = (Brush)FindResource("MutedBrush"),
                FontSize = 11,
                Margin = new Thickness(4, 2, 4, 4)
            });
        }
        else
        {
            foreach (var vp in managed)
            {
                var sub = string.IsNullOrEmpty(vp.InUseByRouteName) ? "空闲 · 虚拟" : $"使用中：{vp.InUseByRouteName}";
                PaletteVirtualPortsPanel.Children.Add(BuildPaletteCard($"Virtual:{vp.PortId}", "\uE8CE", vp.ComPortName, sub, "#A78BFA", "虚拟"));
            }
        }

        PalettePhysicalPortsPanel.Children.Clear();
        var managedNames = new HashSet<string>(managed.Select(m => m.ComPortName), StringComparer.OrdinalIgnoreCase);
        var reals = _physicalPorts.Where(p => !managedNames.Contains(p.PortName)).ToArray();
        if (reals.Length == 0)
        {
            PalettePhysicalPortsPanel.Children.Add(new TextBlock
            {
                Text = "未扫描到物理串口",
                Foreground = (Brush)FindResource("MutedBrush"),
                FontSize = 11,
                Margin = new Thickness(4, 2, 4, 4)
            });
        }
        else
        {
            foreach (var p in reals)
            {
                var desc = string.IsNullOrWhiteSpace(p.Description) ? "本机串口" : p.Description;
                PalettePhysicalPortsPanel.Children.Add(BuildPaletteCard($"Physical:{p.PortName}", "\uE839", p.PortName, desc, "#4CC9B0", "物理"));
            }
        }
    }

    private Border BuildPaletteCard(string token, string glyph, string title, string subtitle, string accentHex, string? badgeText)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new TextBlock
        {
            Text = glyph,
            Style = (Style)FindResource("Icon"),
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(accentHex)),
            FontSize = 14,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        textStack.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis });
        textStack.Children.Add(new TextBlock { Text = subtitle, Foreground = (Brush)FindResource("MutedBrush"), FontSize = 10, TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(textStack, 1);
        grid.Children.Add(icon);
        grid.Children.Add(textStack);

        if (!string.IsNullOrEmpty(badgeText))
        {
            var badge = new Border
            {
                Padding = new Thickness(5, 1, 5, 1),
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(Color.FromArgb(35, 167, 139, 250)),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = badgeText, FontSize = 9.5, Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(accentHex)) }
            };
            Grid.SetColumn(badge, 2);
            grid.Children.Add(badge);
        }

        var border = new Border
        {
            Margin = new Thickness(0, 0, 0, 5),
            Padding = new Thickness(8, 6, 8, 6),
            CornerRadius = new CornerRadius(5),
            Background = (Brush)FindResource("SurfaceBrush"),
            BorderBrush = (Brush)FindResource("LineBrush"),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Tag = token,
            Child = grid
        };

        border.PreviewMouseLeftButtonDown += (_, e) =>
        {
            _paletteDragStart = e.GetPosition(this);
            _paletteDragToken = token;
        };
        border.PreviewMouseMove += (_, e) =>
        {
            if (_paletteDragStart is not { } start || _paletteDragToken != token || e.LeftButton != MouseButtonState.Pressed) return;
            var delta = e.GetPosition(this) - start;
            if (Math.Abs(delta.X) < 6 && Math.Abs(delta.Y) < 6) return;
            _paletteDragStart = null;
            _paletteDragging = true;
            SyncFlowWebViewVisibility();
            try
            {
                DragDrop.DoDragDrop(border, new DataObject("EmbedDeskSerialSource", token), DragDropEffects.Copy);
            }
            finally
            {
                _paletteDragging = false;
                SyncFlowWebViewVisibility();
            }
        };
        border.MouseLeftButtonUp += (_, _) =>
        {
            if (_paletteDragToken == token && _paletteDragStart is not null)
            {
                _paletteDragStart = null;
                _paletteDragToken = null;
                OpenNewRouteWithPresetSource(token);
            }
        };
        border.ContextMenu = BuildPaletteContextMenu(token, title);
        return border;
    }

    private ContextMenu BuildPaletteContextMenu(string token, string title)
    {
        var menu = new ContextMenu();
        AddMenuItem(menu, $"以此创建分流 (1 → N) · {title}", () => OpenNewRouteWithPresetSource(token, SerialRouteMode.Splitter));
        AddMenuItem(menu, $"以此创建合并 (N → 1) · {title}", () => OpenNewRouteWithPresetSource(token, SerialRouteMode.Merger));
        AddMenuItem(menu, $"以此创建桥接 (1 ↔ 1) · {title}", () => OpenNewRouteWithPresetSource(token, SerialRouteMode.Bridge));
        AddMenuItem(menu, $"以此创建总线 (N ↔ N) · {title}", () => OpenNewRouteWithPresetSource(token, SerialRouteMode.Bus));

        if (!string.IsNullOrEmpty(_selectedRouteId) && _engine.GetRouteConfig(_selectedRouteId) is { } selectedCfg)
        {
            menu.Items.Add(new Separator());
            AddMenuItem(menu, $"加入到当前路由“{selectedCfg.Name}”", async () => await HandleDropOntoHubAsync(selectedCfg.Id, token));
        }

        if (token.StartsWith("Virtual:", StringComparison.Ordinal))
        {
            var portId = token["Virtual:".Length..];
            menu.Items.Add(new Separator());
            AddMenuItem(menu, "# 更改虚拟 COM 编号...", async () =>
            {
                var snap = _engine.VirtualHub.GetManagedPorts().FirstOrDefault(p => p.PortId == portId);
                if (snap is not null) await RequestRenameVirtualPortAsync(snap);
            });
            AddMenuItem(menu, "复制 COM 名称", () => CopyToClipboard(title));
            AddMenuItem(menu, "卸载删除此虚拟串口...", async () =>
            {
                var snap = _engine.VirtualHub.GetManagedPorts().FirstOrDefault(p => p.PortId == portId);
                if (snap is not null) await RequestDeleteVirtualPortAsync(snap);
            });
        }
        else if (token.StartsWith("Physical:", StringComparison.Ordinal))
        {
            menu.Items.Add(new Separator());
            AddMenuItem(menu, "复制 COM 名称", () => CopyToClipboard(title));
            AddMenuItem(menu, "刷新串口列表", () => RefreshPorts_Click(this, new RoutedEventArgs()));
        }

        return menu;
    }

    private static void AddMenuItem(ContextMenu menu, string header, Action onClick)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => onClick();
        menu.Items.Add(item);
    }

    private void CopyToClipboard(string text)
    {
        try
        {
            Clipboard.SetText(text);
            ShowCanvasBanner($"已复制到剪贴板：{text}", isError: false);
        }
        catch (Exception ex)
        {
            ShowCanvasBanner($"复制失败：{ex.Message}");
        }
    }

    // ==================== Topology Canvas Rendering ====================

    private void RebuildTopologyCanvas()
    {
        WireLayer.Children.Clear();
        NodeLayer.Children.Clear();
        _hubCards.Clear();
        _endpointCards.Clear();
        _endpointMetricRefs.Clear();
        _hubMetricRefs.Clear();

        var configs = _engine.SnapshotConfigs();
        var snapshots = _engine.SnapshotRuntimes().ToDictionary(s => s.RouteId, StringComparer.OrdinalIgnoreCase);

        foreach (var staleKey in _nodePositions.Keys.Where(k =>
        {
            var sep = k.IndexOf(':', 2);
            var rid = k.StartsWith("H:", StringComparison.Ordinal)
                ? k[2..]
                : (k.StartsWith("E:", StringComparison.Ordinal) && sep > 2 ? k[2..sep] : string.Empty);
            return !string.IsNullOrEmpty(rid) && !snapshots.ContainsKey(rid);
        }).ToArray())
        {
            _nodePositions.Remove(staleKey);
        }

        EmptyCanvasHint.Visibility = configs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (configs.Count == 0)
        {
            _selectedRouteId = null;
            _lastRenderedTrafficSeq = 0;
            RenderMinimap();
            PushFlowGraphToWebView();
            return;
        }

        if (_selectedRouteId is null || !snapshots.ContainsKey(_selectedRouteId))
            _selectedRouteId = configs[0].Id;

        double manualMaxY = 0;
        var resolvedLayouts = new Dictionary<string, (Point Hub, Dictionary<string, Point> Eps)>(StringComparer.OrdinalIgnoreCase);
        foreach (var cfg in configs)
        {
            var hasManual = !double.IsNaN(cfg.HubX) && !double.IsNaN(cfg.HubY)
                && cfg.Endpoints.All(e => !double.IsNaN(e.CanvasX) && !double.IsNaN(e.CanvasY));
            if (!hasManual) continue;

            var hubPos = new Point(cfg.HubX, cfg.HubY);
            manualMaxY = Math.Max(manualMaxY, hubPos.Y + HubNodeHeight);
            var epPositions = new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase);
            foreach (var ep in cfg.Endpoints)
            {
                var pt = new Point(ep.CanvasX, ep.CanvasY);
                epPositions[ep.Id] = pt;
                manualMaxY = Math.Max(manualMaxY, pt.Y + EndpointNodeHeight);
            }
            resolvedLayouts[cfg.Id] = (hubPos, epPositions);
        }

        double autoRowY = manualMaxY > 0 ? manualMaxY + LayoutRowGap : 70;
        foreach (var cfg in configs)
        {
            if (!resolvedLayouts.TryGetValue(cfg.Id, out var layout))
            {
                ComputeDefaultRouteLayout(cfg, autoRowY, out var hubPos, out var epPositions, out var usedHeight);
                autoRowY += usedHeight + LayoutRowGap;
                layout = (hubPos, epPositions);
            }

            var snap = snapshots[cfg.Id];
            _nodePositions[HubKey(cfg.Id)] = layout.Hub;
            foreach (var kv in layout.Eps) _nodePositions[EndpointKey(cfg.Id, kv.Key)] = kv.Value;

            var hubCard = CreateHubCard(cfg, snap);
            Canvas.SetLeft(hubCard, layout.Hub.X);
            Canvas.SetTop(hubCard, layout.Hub.Y);
            NodeLayer.Children.Add(hubCard);
            _hubCards[cfg.Id] = hubCard;

            foreach (var epCfg in cfg.Endpoints)
            {
                var epSnap = snap.Endpoints.FirstOrDefault(e => e.EndpointId == epCfg.Id)
                    ?? SerialRouterEngine.BuildStoppedEndpointSnapshot(epCfg, _engine.VirtualHub);
                var epCard = CreateEndpointCard(cfg, epCfg, epSnap);
                var p = layout.Eps[epCfg.Id];
                Canvas.SetLeft(epCard, p.X);
                Canvas.SetTop(epCard, p.Y);
                NodeLayer.Children.Add(epCard);
                _endpointCards[EndpointKey(cfg.Id, epCfg.Id)] = epCard;
            }
        }

        RedrawAllWires();
        RenderMinimap();
        if (!_userAdjustedViewport && CanvasViewport.ActualWidth > 20)
            ZoomFit_Click(this, new RoutedEventArgs());
        PushFlowGraphToWebView();
    }

    private static void ComputeDefaultRouteLayout(
        SerialRouteConfig cfg,
        double startY,
        out Point hubPos,
        out Dictionary<string, Point> epPositions,
        out double usedHeight)
    {
        epPositions = new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase);
        var leftEps = new List<SerialEndpointConfig>();
        var rightEps = new List<SerialEndpointConfig>();
        var active = cfg.Endpoints.Where(e => e.Role != SerialEndpointRole.Monitor).ToArray();
        var monitors = cfg.Endpoints.Where(e => e.Role == SerialEndpointRole.Monitor).ToArray();

        if (cfg.Mode == SerialRouteMode.Splitter)
        {
            leftEps.AddRange(active.Where(e => e.Role == SerialEndpointRole.Primary));
            rightEps.AddRange(active.Where(e => e.Role != SerialEndpointRole.Primary));
        }
        else if (cfg.Mode == SerialRouteMode.Merger)
        {
            leftEps.AddRange(active.Where(e => e.Role != SerialEndpointRole.Primary));
            rightEps.AddRange(active.Where(e => e.Role == SerialEndpointRole.Primary));
        }
        else if (cfg.Mode == SerialRouteMode.Bridge && active.Length >= 2)
        {
            leftEps.Add(active[0]);
            rightEps.Add(active[1]);
        }
        else
        {
            var half = (active.Length + 1) / 2;
            for (var i = 0; i < active.Length; i++)
                (i < half ? leftEps : rightEps).Add(active[i]);
        }
        rightEps.AddRange(monitors);

        var maxCount = Math.Max(1, Math.Max(leftEps.Count, rightEps.Count));
        usedHeight = Math.Max(HubNodeHeight, (maxCount - 1) * LayoutVerticalGap + EndpointNodeHeight);
        var centerY = startY + usedHeight / 2.0;

        hubPos = new Point(LayoutHubX, Math.Round(centerY - HubNodeHeight / 2.0));
        PlaceColumn(leftEps, LayoutLeftX, centerY, LayoutVerticalGap, epPositions);
        PlaceColumn(rightEps, LayoutRightX, centerY, LayoutVerticalGap, epPositions);
    }

    private static void PlaceColumn(List<SerialEndpointConfig> eps, double x, double centerY, double vSpacing, Dictionary<string, Point> outMap)
    {
        if (eps.Count == 0) return;
        var total = (eps.Count - 1) * vSpacing;
        var y0 = centerY - total / 2.0 - EndpointNodeHeight / 2.0;
        for (var i = 0; i < eps.Count; i++)
            outMap[eps[i].Id] = new Point(x, Math.Round(y0 + i * vSpacing));
    }

    private Border CreateHubCard(SerialRouteConfig cfg, SerialRouteRuntimeSnapshot snap)
    {
        var accent = ModeBrush(cfg.Mode);
        var selected = string.Equals(_selectedRouteId, cfg.Id, StringComparison.OrdinalIgnoreCase);

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var topRow = new Grid();
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconBox = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(5),
            Background = new SolidColorBrush(Color.FromArgb(40, ((SolidColorBrush)accent).Color.R, ((SolidColorBrush)accent).Color.G, ((SolidColorBrush)accent).Color.B)),
            Margin = new Thickness(0, 0, 8, 0),
            Child = new TextBlock { Text = ModeGlyph(cfg.Mode), Style = (Style)FindResource("Icon"), Foreground = accent, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock { Text = cfg.Name, FontWeight = FontWeights.SemiBold, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
        titleStack.Children.Add(new TextBlock { Text = $"{ModeLabel(cfg.Mode)} · {cfg.Endpoints.Count} 个端点", Foreground = accent, FontSize = 10.5 });
        Grid.SetColumn(titleStack, 1);

        var toggleBtn = new Button
        {
            Content = snap.IsRunning ? "■" : "▶",
            Width = 24,
            Height = 24,
            MinHeight = 24,
            Padding = new Thickness(0),
            FontSize = 10,
            Foreground = snap.IsRunning ? ErrorBrush : RunningBrush,
            ToolTip = snap.IsRunning ? "停止路由" : "启动路由"
        };
        toggleBtn.Click += async (_, e) =>
        {
            e.Handled = true;
            await ToggleRouteRunAsync(cfg.Id);
        };
        Grid.SetColumn(toggleBtn, 2);

        topRow.Children.Add(iconBox);
        topRow.Children.Add(titleStack);
        topRow.Children.Add(toggleBtn);

        var bottomRow = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        var statusPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var dot = new Ellipse { Width = 6, Height = 6, Fill = snap.IsRunning ? RunningBrush : IdleBrush, Margin = new Thickness(0, 0, 5, 0) };
        var statusText = new TextBlock { Text = snap.IsRunning ? "运行中" : "已停止", FontSize = 10.5, Foreground = snap.IsRunning ? RunningBrush : (Brush)FindResource("MutedBrush") };
        statusPanel.Children.Add(dot);
        statusPanel.Children.Add(statusText);

        var rateText = new TextBlock { Text = FormatRate(snap.TotalBytesPerSecond), FontSize = 10.5, FontFamily = new FontFamily("Consolas"), Foreground = (Brush)FindResource("MutedBrush"), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        bottomRow.Children.Add(statusPanel);
        bottomRow.Children.Add(rateText);
        Grid.SetRow(bottomRow, 1);

        grid.Children.Add(topRow);
        grid.Children.Add(bottomRow);

        var card = new Border
        {
            Width = HubNodeWidth,
            Height = HubNodeHeight,
            Padding = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#151C24")),
            BorderBrush = snap.IsRunning || selected ? accent : (Brush)FindResource("LineBrush"),
            BorderThickness = new Thickness(selected ? 1.8 : 1.2),
            AllowDrop = true,
            Cursor = Cursors.Hand,
            Child = grid
        };
        if (snap.IsRunning)
        {
            card.Effect = new DropShadowEffect { Color = ((SolidColorBrush)accent).Color, BlurRadius = 14, ShadowDepth = 0, Opacity = 0.35 };
        }

        var key = HubKey(cfg.Id);
        AttachNodeDragHandlers(card, key, cfg.Id);
        card.DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent("EmbedDeskSerialSource") ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        card.Drop += async (_, e) =>
        {
            e.Handled = true;
            if (e.Data.GetData("EmbedDeskSerialSource") is string token)
                await HandleDropOntoHubAsync(cfg.Id, token);
        };
        card.ContextMenu = BuildHubContextMenu(cfg, snap);

        _hubMetricRefs[cfg.Id] = (statusText, rateText, toggleBtn, card, dot);
        return card;
    }

    private ContextMenu BuildHubContextMenu(SerialRouteConfig cfg, SerialRouteRuntimeSnapshot snap)
    {
        var menu = new ContextMenu();
        AddMenuItem(menu, snap.IsRunning ? "■ 停止路由" : "▶ 启动路由", async () => await ToggleRouteRunAsync(cfg.Id));
        AddMenuItem(menu, "在串口助手中双向监控", () => OpenRouteInSerialAssistantMonitor(cfg.Id));
        AddMenuItem(menu, "+ 添加只读监控分支...", () => OpenEditRouteModal(cfg.Id, appendMonitorBranch: true));
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "编辑拓扑与参数...", () => OpenEditRouteModal(cfg.Id));
        AddMenuItem(menu, "重命名路由...", () => OpenRenameRouteModal(cfg));
        AddMenuItem(menu, cfg.Mode == SerialRouteMode.Bridge ? "转为总线并添加端点..." : "+ 添加端点...", async () => await RequestAddEndpointToRouteAsync(cfg.Id));
        AddMenuItem(menu, "复制路由副本...", () => OpenDuplicateRouteModal(cfg.Id));
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "删除路由...", async () => await RequestDeleteRouteAsync(cfg.Id));
        return menu;
    }

    private Border CreateEndpointCard(SerialRouteConfig route, SerialEndpointConfig ep, SerialEndpointRuntimeSnapshot snap)
    {
        var isPrimary = ep.Role == SerialEndpointRole.Primary && route.Mode != SerialRouteMode.Bus;
        var isMonitor = ep.Role == SerialEndpointRole.Monitor;

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var glyph = ep.Kind switch
        {
            SerialEndpointKind.VirtualCom => "\uE8CE",
            SerialEndpointKind.PhysicalCom => "\uE839",
            SerialEndpointKind.FileSource => "\uE8A5",
            SerialEndpointKind.Nmea0183Simulator => "\uE707",
            SerialEndpointKind.Nmea2000Simulator => "\uE968",
            _ => "\uE774"
        };
        var icon = new TextBlock { Text = glyph, Style = (Style)FindResource("Icon"), Foreground = ModeBrush(route.Mode), FontSize = 14, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new TextBlock { Text = snap.DisplayName, FontWeight = FontWeights.SemiBold, FontSize = 12, MaxWidth = 112, TextTrimming = TextTrimming.CharacterEllipsis });
        if (isPrimary)
        {
            titleRow.Children.Add(new Border
            {
                Margin = new Thickness(5, 0, 0, 0),
                Padding = new Thickness(4, 0, 4, 0),
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(Color.FromArgb(45, 255, 255, 255)),
                Child = new TextBlock { Text = "主", FontSize = 9.5, Foreground = (Brush)FindResource("TextBrush") }
            });
        }
        else if (isMonitor)
        {
            titleRow.Children.Add(new Border
            {
                Margin = new Thickness(5, 0, 0, 0),
                Padding = new Thickness(4, 0, 4, 0),
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(Color.FromArgb(42, 224, 177, 90)),
                Child = new TextBlock { Text = "监控", FontSize = 9.5, Foreground = WarningBrush }
            });
        }

        var subText = new TextBlock { Text = $"{snap.Subtitle} · {snap.FormatSummary}", FontSize = 10, Foreground = (Brush)FindResource("MutedBrush"), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) };
        var centerStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        centerStack.Children.Add(titleRow);
        centerStack.Children.Add(subText);
        Grid.SetColumn(centerStack, 1);

        var dot = new Ellipse { Width = 7, Height = 7, Fill = snap.IsActive ? RunningBrush : IdleBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        Grid.SetColumn(dot, 2);

        top.Children.Add(icon);
        top.Children.Add(centerStack);
        top.Children.Add(dot);

        var bottom = new Grid { Margin = new Thickness(0, 7, 0, 0) };
        var txText = new TextBlock { Text = $"▲ {FormatRate(snap.SendBytesPerSecond)}", FontSize = 10, FontFamily = new FontFamily("Consolas"), Foreground = (Brush)FindResource("MutedBrush"), HorizontalAlignment = HorizontalAlignment.Left };
        var rxText = new TextBlock { Text = $"▼ {FormatRate(snap.ReceiveBytesPerSecond)}", FontSize = 10, FontFamily = new FontFamily("Consolas"), Foreground = (Brush)FindResource("MutedBrush"), HorizontalAlignment = HorizontalAlignment.Right };
        bottom.Children.Add(txText);
        bottom.Children.Add(rxText);
        Grid.SetRow(bottom, 1);

        grid.Children.Add(top);
        grid.Children.Add(bottom);

        var card = new Border
        {
            Width = EndpointNodeWidth,
            Height = EndpointNodeHeight,
            Padding = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#171E27")),
            BorderBrush = (Brush)FindResource("LineBrush"),
            BorderThickness = new Thickness(1),
            AllowDrop = true,
            Cursor = Cursors.Hand,
            Child = grid
        };

        var key = EndpointKey(route.Id, ep.Id);
        AttachNodeDragHandlers(card, key, route.Id);
        card.DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent("EmbedDeskSerialSource") ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        card.Drop += (_, e) =>
        {
            e.Handled = true;
            if (e.Data.GetData("EmbedDeskSerialSource") is string token)
                OpenNewRouteWithPresetSource(token, SerialRouteMode.Splitter);
        };
        card.ContextMenu = BuildEndpointContextMenu(route, ep, snap);

        _endpointMetricRefs[key] = (txText, rxText, subText, dot);
        return card;
    }

    private ContextMenu BuildEndpointContextMenu(SerialRouteConfig route, SerialEndpointConfig ep, SerialEndpointRuntimeSnapshot snap)
    {
        var menu = new ContextMenu();
        var running = _engine.SnapshotRuntimes().FirstOrDefault(r => r.RouteId == route.Id)?.IsRunning == true;
        AddMenuItem(menu, running ? "■ 停止所属路由" : "▶ 启动所属路由", async () => await ToggleRouteRunAsync(route.Id));
        AddMenuItem(menu, "编辑所属路由与参数...", () => OpenEditRouteModal(route.Id));
        if (ep.Kind == SerialEndpointKind.VirtualCom)
        {
            AddMenuItem(menu, "# 更改虚拟 COM 编号...", async () => await RequestRenameVirtualPortByEndpointAsync(route.Id, ep.Id));
        }
        AddMenuItem(menu, $"复制标识 ({snap.DisplayName})", () => CopyToClipboard(snap.DisplayName));
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "从路由中移除此端点...", async () => await RequestRemoveEndpointAsync(route.Id, ep.Id));
        return menu;
    }

    private void AttachNodeDragHandlers(Border card, string nodeKey, string routeId)
    {
        card.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is Button) return;
            e.Handled = true;
            SelectRoute(routeId);
            _draggingNodeKey = nodeKey;
            _draggingRouteId = routeId;
            _dragStartCanvas = ScreenToCanvas(e.GetPosition(CanvasViewport));
            _dragNodeOrigin = _nodePositions.GetValueOrDefault(nodeKey);
            _draggingMoved = false;
            card.CaptureMouse();
        };
        card.MouseMove += (_, e) =>
        {
            if (_draggingNodeKey != nodeKey || e.LeftButton != MouseButtonState.Pressed) return;
            var current = ScreenToCanvas(e.GetPosition(CanvasViewport));
            var delta = current - _dragStartCanvas;
            if (Math.Abs(delta.X) > 2 || Math.Abs(delta.Y) > 2) _draggingMoved = true;
            var next = new Point(_dragNodeOrigin.X + delta.X, _dragNodeOrigin.Y + delta.Y);
            _nodePositions[nodeKey] = next;
            Canvas.SetLeft(card, next.X);
            Canvas.SetTop(card, next.Y);
            RedrawAllWires();
            RenderMinimap();
        };
        card.MouseLeftButtonUp += (_, e) =>
        {
            if (_draggingNodeKey != nodeKey) return;
            card.ReleaseMouseCapture();
            if (_draggingMoved && _draggingRouteId is { } rid)
                PersistCanvasPositionsForRoute(rid);
            _draggingNodeKey = null;
            _draggingRouteId = null;
        };
    }

    private void RedrawAllWires()
    {
        WireLayer.Children.Clear();
        var configs = _engine.SnapshotConfigs();
        var snaps = _engine.SnapshotRuntimes().ToDictionary(s => s.RouteId, StringComparer.OrdinalIgnoreCase);

        foreach (var cfg in configs)
        {
            if (!_nodePositions.TryGetValue(HubKey(cfg.Id), out var hubPos)) continue;
            var running = snaps.TryGetValue(cfg.Id, out var s) && s.IsRunning;
            var brush = running ? ModeBrush(cfg.Mode) : (Brush)FindResource("LineBrush");
            var hubCenterX = hubPos.X + HubNodeWidth / 2.0;
            var hubCenterY = hubPos.Y + HubNodeHeight / 2.0;

            foreach (var ep in cfg.Endpoints)
            {
                if (!_nodePositions.TryGetValue(EndpointKey(cfg.Id, ep.Id), out var epPos)) continue;
                var epCenterX = epPos.X + EndpointNodeWidth / 2.0;
                var epCenterY = epPos.Y + EndpointNodeHeight / 2.0;

                Point p1, p2;
                if (epCenterX <= hubCenterX)
                {
                    p1 = new Point(epPos.X + EndpointNodeWidth, epCenterY);
                    p2 = new Point(hubPos.X, hubCenterY);
                }
                else
                {
                    p1 = new Point(hubPos.X + HubNodeWidth, hubCenterY);
                    p2 = new Point(epPos.X, epCenterY);
                }

                var dx = Math.Max(40, Math.Abs(p2.X - p1.X) * 0.45);
                var c1 = new Point(p1.X + (p2.X >= p1.X ? dx : -dx), p1.Y);
                var c2 = new Point(p2.X - (p2.X >= p1.X ? dx : -dx), p2.Y);

                var figure = new PathFigure { StartPoint = p1 };
                figure.Segments.Add(new BezierSegment(c1, c2, p2, true));
                var geometry = new PathGeometry();
                geometry.Figures.Add(figure);

                var isMonitor = ep.Role == SerialEndpointRole.Monitor;
                var wirePath = new System.Windows.Shapes.Path
                {
                    Data = geometry,
                    Stroke = isMonitor ? (running ? WarningBrush : (Brush)FindResource("LineBrush")) : brush,
                    StrokeThickness = running ? 2.0 : 1.4,
                    Opacity = running ? 0.85 : 0.6
                };
                if (isMonitor)
                    wirePath.StrokeDashArray = new DoubleCollection { 4, 3 };
                WireLayer.Children.Add(wirePath);
            }
        }
    }

    private void RenderMinimap()
    {
        MinimapCanvas.Children.Clear();
        if (_nodePositions.Count == 0) return;

        var minX = double.MaxValue;
        var minY = double.MaxValue;
        var maxX = double.MinValue;
        var maxY = double.MinValue;
        foreach (var kv in _nodePositions)
        {
            var isHub = kv.Key.StartsWith("H:", StringComparison.Ordinal);
            var w = isHub ? HubNodeWidth : EndpointNodeWidth;
            var h = isHub ? HubNodeHeight : EndpointNodeHeight;
            minX = Math.Min(minX, kv.Value.X);
            minY = Math.Min(minY, kv.Value.Y);
            maxX = Math.Max(maxX, kv.Value.X + w);
            maxY = Math.Max(maxY, kv.Value.Y + h);
        }

        var worldW = Math.Max(1, maxX - minX + 120);
        var worldH = Math.Max(1, maxY - minY + 120);
        var scale = Math.Min((MinimapBorder.Width - 16) / worldW, (MinimapBorder.Height - 16) / worldH);
        var offsetX = (MinimapBorder.Width - (maxX - minX) * scale) / 2.0 - minX * scale;
        var offsetY = (MinimapBorder.Height - (maxY - minY) * scale) / 2.0 - minY * scale;

        foreach (var kv in _nodePositions)
        {
            var isHub = kv.Key.StartsWith("H:", StringComparison.Ordinal);
            var w = (isHub ? HubNodeWidth : EndpointNodeWidth) * scale;
            var h = (isHub ? HubNodeHeight : EndpointNodeHeight) * scale;
            var rect = new Rectangle
            {
                Width = Math.Max(6, w),
                Height = Math.Max(4, h),
                RadiusX = 2,
                RadiusY = 2,
                Fill = isHub ? RunningBrush : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4F6A7E"))
            };
            Canvas.SetLeft(rect, kv.Value.X * scale + offsetX);
            Canvas.SetTop(rect, kv.Value.Y * scale + offsetY);
            MinimapCanvas.Children.Add(rect);
        }
    }

    private void UpdateCanvasLiveMetrics()
    {
        var snaps = _engine.SnapshotRuntimes();
        foreach (var snap in snaps)
        {
            if (_hubMetricRefs.TryGetValue(snap.RouteId, out var hub))
            {
                hub.StatusText.Text = snap.IsRunning ? "运行中" : "已停止";
                hub.StatusText.Foreground = snap.IsRunning ? RunningBrush : (Brush)FindResource("MutedBrush");
                hub.Dot.Fill = snap.IsRunning ? RunningBrush : IdleBrush;
                hub.RateText.Text = FormatRate(snap.TotalBytesPerSecond);
                hub.ToggleButton.Content = snap.IsRunning ? "■" : "▶";
                hub.ToggleButton.Foreground = snap.IsRunning ? ErrorBrush : RunningBrush;
            }
            foreach (var ep in snap.Endpoints)
            {
                if (_endpointMetricRefs.TryGetValue(EndpointKey(snap.RouteId, ep.EndpointId), out var m))
                {
                    m.TxText.Text = $"▲ {FormatRate(ep.SendBytesPerSecond)}";
                    m.RxText.Text = $"▼ {FormatRate(ep.ReceiveBytesPerSecond)}";
                    m.SubText.Text = $"{ep.Subtitle} · {ep.FormatSummary}";
                    m.Dot.Fill = ep.IsActive ? RunningBrush : IdleBrush;
                }
            }
        }
    }

    private void PersistCanvasPositionsForRoute(string routeId)
    {
        var cfg = _engine.GetRouteConfig(routeId);
        if (cfg is null) return;
        if (!_nodePositions.TryGetValue(HubKey(routeId), out var hub)) return;
        var map = new Dictionary<string, (double X, double Y)>(StringComparer.OrdinalIgnoreCase);
        foreach (var ep in cfg.Endpoints)
        {
            if (_nodePositions.TryGetValue(EndpointKey(routeId, ep.Id), out var p))
                map[ep.Id] = (p.X, p.Y);
        }
        _engine.UpdateCanvasLayout(routeId, hub.X, hub.Y, map);
    }

    // ==================== Pan, Zoom & AutoLayout ====================

    private void CanvasViewport_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_userAdjustedViewport && _nodePositions.Count > 0 && CanvasViewport.ActualWidth > 20)
            ZoomFit_Click(this, new RoutedEventArgs());
    }

    private void CanvasViewport_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is Border b && ReferenceEquals(b, CanvasViewport))
        {
            _panningCanvas = true;
            _userAdjustedViewport = true;
            _panStartScreen = e.GetPosition(CanvasViewport);
            _panStartMatrix = CanvasTransform.Matrix;
            CanvasViewport.CaptureMouse();
        }
    }

    private void CanvasViewport_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_panningCanvas || e.LeftButton != MouseButtonState.Pressed) return;
        var cur = e.GetPosition(CanvasViewport);
        var m = _panStartMatrix;
        m.Translate(cur.X - _panStartScreen.X, cur.Y - _panStartScreen.Y);
        CanvasTransform.Matrix = m;
    }

    private void CanvasViewport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_panningCanvas) return;
        _panningCanvas = false;
        CanvasViewport.ReleaseMouseCapture();
    }

    private void CanvasViewport_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        _userAdjustedViewport = true;
        var factor = e.Delta > 0 ? 1.12 : 1.0 / 1.12;
        var pos = e.GetPosition(CanvasViewport);
        ApplyZoom(factor, pos);
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e)
    {
        _userAdjustedViewport = true;
        ApplyZoom(1.18, new Point(CanvasViewport.ActualWidth / 2, CanvasViewport.ActualHeight / 2));
    }

    private void ZoomOut_Click(object sender, RoutedEventArgs e)
    {
        _userAdjustedViewport = true;
        ApplyZoom(1.0 / 1.18, new Point(CanvasViewport.ActualWidth / 2, CanvasViewport.ActualHeight / 2));
    }

    private void ZoomFit_Click(object sender, RoutedEventArgs e)
    {
        _userAdjustedViewport = false;
        if (_nodePositions.Count == 0 || CanvasViewport.ActualWidth <= 20)
        {
            CanvasTransform.Matrix = Matrix.Identity;
            return;
        }
        var minX = _nodePositions.Min(kv => kv.Value.X);
        var minY = _nodePositions.Min(kv => kv.Value.Y);
        var maxX = _nodePositions.Max(kv => kv.Value.X + (kv.Key.StartsWith("H:", StringComparison.Ordinal) ? HubNodeWidth : EndpointNodeWidth));
        var maxY = _nodePositions.Max(kv => kv.Value.Y + (kv.Key.StartsWith("H:", StringComparison.Ordinal) ? HubNodeHeight : EndpointNodeHeight));
        var w = Math.Max(1, maxX - minX + 80);
        var h = Math.Max(1, maxY - minY + 80);
        var scale = Math.Clamp(Math.Min(CanvasViewport.ActualWidth / w, CanvasViewport.ActualHeight / h), 0.45, 1.15);
        var m = Matrix.Identity;
        m.Scale(scale, scale);
        m.Translate((CanvasViewport.ActualWidth - (maxX - minX) * scale) / 2.0 - minX * scale,
                    (CanvasViewport.ActualHeight - (maxY - minY) * scale) / 2.0 - minY * scale);
        CanvasTransform.Matrix = m;
    }

    private void AutoLayout_Click(object sender, RoutedEventArgs e) => AutoLayoutAllRoutes();

    private void AutoLayoutAllRoutes()
    {
        var configs = _engine.SnapshotConfigs();
        double rowY = 70;
        foreach (var cfg in configs)
        {
            ComputeDefaultRouteLayout(cfg, rowY, out var hub, out var epMap, out var usedHeight);
            rowY += usedHeight + LayoutRowGap;
            _engine.UpdateCanvasLayout(cfg.Id, hub.X, hub.Y, epMap.ToDictionary(k => k.Key, k => (k.Value.X, k.Value.Y)));
        }
        RebuildTopologyCanvas();
        ZoomFit_Click(this, new RoutedEventArgs());
        RequestFlowWebViewFit();
    }

    private void AssignNextFreeRouteLayout(string routeId)
    {
        var target = _engine.GetRouteConfig(routeId);
        if (target is null) return;
        double maxY = 0;
        foreach (var cfg in _engine.SnapshotConfigs())
        {
            if (string.Equals(cfg.Id, routeId, StringComparison.OrdinalIgnoreCase)) continue;
            if (_nodePositions.TryGetValue(HubKey(cfg.Id), out var hp))
                maxY = Math.Max(maxY, hp.Y + HubNodeHeight);
            foreach (var ep in cfg.Endpoints)
            {
                if (_nodePositions.TryGetValue(EndpointKey(cfg.Id, ep.Id), out var pp))
                    maxY = Math.Max(maxY, pp.Y + EndpointNodeHeight);
            }
        }

        var startY = maxY > 0 ? maxY + LayoutRowGap : 70;
        ComputeDefaultRouteLayout(target, startY, out var hub, out var epMap, out _);
        _engine.UpdateCanvasLayout(routeId, hub.X, hub.Y, epMap.ToDictionary(k => k.Key, k => (k.Value.X, k.Value.Y)));
    }

    private void ApplyZoom(double factor, Point center)
    {
        var m = CanvasTransform.Matrix;
        var nextScale = m.M11 * factor;
        if (nextScale is < 0.35 or > 2.2) return;
        m.ScaleAt(factor, factor, center.X, center.Y);
        CanvasTransform.Matrix = m;
    }

    private Point ScreenToCanvas(Point screenPoint)
    {
        var inv = CanvasTransform.Matrix;
        if (inv.HasInverse) inv.Invert();
        return inv.Transform(screenPoint);
    }

    private void CanvasViewport_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent("EmbedDeskSerialSource") ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void CanvasViewport_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData("EmbedDeskSerialSource") is string token)
            OpenNewRouteWithPresetSource(token);
    }

    private async Task HandleDropOntoHubAsync(string routeId, string token)
    {
        try
        {
            var current = _engine.GetRouteConfig(routeId);
            if (current is null) return;

            var draft = DraftFromPaletteToken(token);
            var ep = BuildConfigFromDraft(draft);

            if (ep.Kind == SerialEndpointKind.PhysicalCom && !string.IsNullOrWhiteSpace(ep.PhysicalPortName))
            {
                var runningConflicts = _engine.FindRunningRoutesUsingPhysicalPort(ep.PhysicalPortName, routeId);
                if (runningConflicts.Count > 0)
                {
                    await ShowConflictDialogAsync(
                        "物理串口占用冲突",
                        $"无法加入 {ep.PhysicalPortName}：该串口正在被运行中的路由使用。",
                        $"占用路由：{string.Join("、", runningConflicts.Select(r => $"“{r.Name}”"))}",
                        "知道了", null);
                    return;
                }
            }

            if (current.Mode == SerialRouteMode.Bridge && current.Endpoints.Count >= 2)
            {
                var choice = await ShowConflictDialogAsync(
                    "桥接模式端点数量限制",
                    $"路由“{current.Name}”是 1 ↔ 1 桥接模式，无法直接容纳第 3 个端点。是否将其转为「总线 (N ↔ N)」后加入？",
                    "转为总线后，路由内的所有端点将实现双向多点广播互通。",
                    "转为总线并加入",
                    "以此源新建分流");
                if (choice == ConflictChoice.Secondary)
                {
                    OpenNewRouteWithPresetSource(token, SerialRouteMode.Splitter);
                    return;
                }
                if (choice != ConflictChoice.Primary) return;

                current = current with { Mode = SerialRouteMode.Bus };
                await _engine.UpdateRouteAsync(current with { Endpoints = [.. current.Endpoints, ep] });
                RebuildAllViews();
                return;
            }

            await _engine.AddEndpointToRouteAsync(routeId, ep);
            RebuildAllViews();
        }
        catch (Exception ex)
        {
            await ShowConflictDialogAsync("添加端点失败", ex.Message, null, "知道了", null, isDanger: true);
        }
    }

    // ==================== Right Inspector & Traffic Monitor ====================

    internal void SelectRoute(string routeId)
    {
        _selectedRouteId = routeId;
        _lastRenderedTrafficSeq = 0;
        if (InspectorColumn.Width.Value < 256)
            InspectorColumn.Width = new GridLength(296);
        RebuildInspectorStructure();
        RedrawAllWires();
        PushFlowGraphToWebView();
        RefreshTrafficMonitor(forceFull: true);
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        _selectedRouteId = null;
        InspectorControlsPanel.Visibility = Visibility.Collapsed;
        InspectorEndpointsPanel.Children.Clear();
        InspectorTitleText.Text = "未选择路由";
        InspectorSubtitleText.Text = "点击画布中的路由节点查看实况与流量";
        TrafficMonitorBox.Text = "选择一个运行中的路由后，这里将实时展示各端点的往来帧数据。";
    }

    private void RebuildInspectorStructure()
    {
        _inspectorMetricRefs.Clear();
        InspectorEndpointsPanel.Children.Clear();

        var cfg = _selectedRouteId is null ? null : _engine.GetRouteConfig(_selectedRouteId);
        var snap = _selectedRouteId is null ? null : _engine.SnapshotRuntimes().FirstOrDefault(s => s.RouteId == _selectedRouteId);
        if (cfg is null || snap is null)
        {
            InspectorControlsPanel.Visibility = Visibility.Collapsed;
            InspectorTitleText.Text = "未选择路由";
            InspectorSubtitleText.Text = "点击画布中的路由节点查看实况与流量";
            InspectorSubtitleText.Foreground = (Brush)FindResource("MutedBrush");
            _lastRenderedTrafficSeq = 0;
            TrafficMonitorBox.Text = "选择一个运行中的路由后，这里将实时展示各端点的往来帧数据。";
            return;
        }

        _updatingInspector = true;
        try
        {
            var accent = ModeBrush(cfg.Mode);
            InspectorModeIcon.Text = ModeGlyph(cfg.Mode);
            InspectorModeIcon.Foreground = accent;
            InspectorModeBadge.Background = new SolidColorBrush(Color.FromArgb(40, ((SolidColorBrush)accent).Color.R, ((SolidColorBrush)accent).Color.G, ((SolidColorBrush)accent).Color.B));
            InspectorTitleText.Text = cfg.Name;
            InspectorSubtitleText.Text = $"{ModeLabel(cfg.Mode)} · {snap.StatusText}";
            InspectorSubtitleText.Foreground = snap.IsRunning ? RunningBrush : (!string.IsNullOrEmpty(snap.LastError) ? ErrorBrush : (Brush)FindResource("MutedBrush"));

            InspectorControlsPanel.Visibility = Visibility.Visible;
            InspectorStartStopButton.Content = snap.IsRunning ? "■ 停止" : "▶ 启动";
            InspectorAutoStartBox.IsChecked = cfg.AutoStart;
            InspectorReverseWriteBox.Visibility = cfg.Mode is SerialRouteMode.Splitter or SerialRouteMode.Merger ? Visibility.Visible : Visibility.Collapsed;
            InspectorReverseWriteBox.IsChecked = cfg.AllowReverseWrite;
            InspectorFramingPanel.Visibility = cfg.Mode == SerialRouteMode.Merger ? Visibility.Visible : Visibility.Collapsed;
            InspectorFramingBox.SelectedIndex = cfg.MergeFraming == MergeFramingMode.Raw ? 1 : 0;

            foreach (var ep in snap.Endpoints)
            {
                InspectorEndpointsPanel.Children.Add(BuildInspectorEndpointCard(cfg, ep));
            }
        }
        finally
        {
            _updatingInspector = false;
        }
    }

    private Border BuildInspectorEndpointCard(SerialRouteConfig cfg, SerialEndpointRuntimeSnapshot ep)
    {
        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var dot = new Ellipse { Width = 7, Height = 7, Fill = ep.IsActive ? RunningBrush : IdleBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        var title = new TextBlock { Text = ep.DisplayName, FontWeight = FontWeights.SemiBold, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(title, 1);
        var roleTagCol = 2;
        if (ep.Role == SerialEndpointRole.Monitor)
        {
            var badge = new Border
            {
                Margin = new Thickness(6, 0, 6, 0),
                Padding = new Thickness(5, 0, 5, 0),
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(Color.FromArgb(40, 224, 177, 90)),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "只读监控", FontSize = 9.5, Foreground = WarningBrush }
            };
            Grid.SetColumn(badge, roleTagCol);
            top.Children.Add(badge);
        }
        var formatText = new TextBlock { Text = ep.FormatSummary, FontSize = 10.5, FontFamily = new FontFamily("Consolas"), Foreground = (Brush)FindResource("MutedBrush"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(formatText, 3);

        top.Children.Add(dot);
        top.Children.Add(title);
        top.Children.Add(formatText);

        var stats = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        stats.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        stats.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        stats.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var txTotal = new TextBlock { Text = $"▲ {FormatBytes(ep.SentBytes)}", FontSize = 10.5, FontFamily = new FontFamily("Consolas") };
        var txRate = new TextBlock { Text = FormatRate(ep.SendBytesPerSecond), FontSize = 9.5, FontFamily = new FontFamily("Consolas"), Foreground = (Brush)FindResource("MutedBrush") };
        var txStack = new StackPanel(); txStack.Children.Add(txTotal); txStack.Children.Add(txRate);

        var rxTotal = new TextBlock { Text = $"▼ {FormatBytes(ep.ReceivedBytes)}", FontSize = 10.5, FontFamily = new FontFamily("Consolas") };
        var rxRate = new TextBlock { Text = FormatRate(ep.ReceiveBytesPerSecond), FontSize = 9.5, FontFamily = new FontFamily("Consolas"), Foreground = (Brush)FindResource("MutedBrush") };
        var rxStack = new StackPanel(); rxStack.Children.Add(rxTotal); rxStack.Children.Add(rxRate);
        Grid.SetColumn(rxStack, 1);

        var dropped = new TextBlock { Text = $"× {FormatBytes(ep.DroppedBytes)}", FontSize = 10.5, FontFamily = new FontFamily("Consolas"), Foreground = ep.DroppedBytes > 0 ? WarningBrush : (Brush)FindResource("MutedBrush") };
        var dropLabel = new TextBlock { Text = "丢弃", FontSize = 9.5, Foreground = (Brush)FindResource("MutedBrush") };
        var dropStack = new StackPanel(); dropStack.Children.Add(dropped); dropStack.Children.Add(dropLabel);
        Grid.SetColumn(dropStack, 2);

        stats.Children.Add(txStack);
        stats.Children.Add(rxStack);
        stats.Children.Add(dropStack);

        var body = new StackPanel();
        body.Children.Add(top);
        body.Children.Add(stats);

        if (ep.Role == SerialEndpointRole.Monitor || cfg.Endpoints.Count(x => x.Role != SerialEndpointRole.Monitor) > 2)
        {
            var removeBtn = new Button
            {
                Content = ep.Role == SerialEndpointRole.Monitor ? "移除监控分支" : "移除此端点",
                HorizontalAlignment = HorizontalAlignment.Right,
                MinHeight = 20,
                Height = 20,
                Padding = new Thickness(6, 0, 6, 0),
                FontSize = 10,
                Margin = new Thickness(0, 5, 0, 0),
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFB4A5"))
            };
            removeBtn.Click += async (_, _) => await RequestRemoveEndpointAsync(cfg.Id, ep.EndpointId);
            body.Children.Add(removeBtn);
        }

        _inspectorMetricRefs[ep.EndpointId] = (txTotal, txRate, rxTotal, rxRate, dropped, formatText, dot);

        var border = new Border
        {
            Margin = new Thickness(0, 0, 0, 6),
            Padding = new Thickness(9, 7, 9, 7),
            CornerRadius = new CornerRadius(5),
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#131820")),
            BorderBrush = (Brush)FindResource("LineBrush"),
            BorderThickness = new Thickness(1),
            Child = body
        };
        if (cfg.Endpoints.FirstOrDefault(x => x.Id == ep.EndpointId) is { } epCfg)
            border.ContextMenu = BuildEndpointContextMenu(cfg, epCfg, ep);
        return border;
    }

    private void UpdateInspectorLiveMetrics()
    {
        if (string.IsNullOrEmpty(_selectedRouteId)) return;
        var snap = _engine.SnapshotRuntimes().FirstOrDefault(s => s.RouteId == _selectedRouteId);
        if (snap is null) return;

        InspectorSubtitleText.Text = $"{ModeLabel(snap.Mode)} · {snap.StatusText}";
        InspectorStartStopButton.Content = snap.IsRunning ? "■ 停止" : "▶ 启动";

        foreach (var ep in snap.Endpoints)
        {
            if (_inspectorMetricRefs.TryGetValue(ep.EndpointId, out var m))
            {
                m.TxTotal.Text = $"▲ {FormatBytes(ep.SentBytes)}";
                m.TxRate.Text = FormatRate(ep.SendBytesPerSecond);
                m.RxTotal.Text = $"▼ {FormatBytes(ep.ReceivedBytes)}";
                m.RxRate.Text = FormatRate(ep.ReceiveBytesPerSecond);
                m.Dropped.Text = $"× {FormatBytes(ep.DroppedBytes)}";
                m.Dropped.Foreground = ep.DroppedBytes > 0 ? WarningBrush : (Brush)FindResource("MutedBrush");
                m.FormatText.Text = ep.FormatSummary;
                m.Dot.Fill = ep.IsActive ? RunningBrush : IdleBrush;
            }
        }
    }

    private void RefreshTrafficMonitor(bool forceFull = false)
    {
        if (string.IsNullOrEmpty(_selectedRouteId)) return;
        var entries = _engine.SnapshotTraffic(_selectedRouteId);
        if (entries.Count == 0)
        {
            if (forceFull)
            {
                _lastRenderedTrafficSeq = 0;
                TrafficMonitorBox.Text = "暂无流量记录。启动路由并收发数据后将实时显示。";
            }
            return;
        }

        var latestSeq = entries[^1].Sequence;
        if (!forceFull && latestSeq == _lastRenderedTrafficSeq) return;
        _lastRenderedTrafficSeq = latestSeq;

        var slice = entries.Count > 120 ? entries.Skip(entries.Count - 120) : entries;
        var sb = new StringBuilder(4096);
        foreach (var e in slice)
        {
            sb.Append(e.Timestamp.ToString("HH:mm:ss", CultureInfo.InvariantCulture))
              .Append(' ')
              .Append(e.SourceLabel.PadRight(8))
              .Append(' ')
              .AppendLine(_trafficHexMode ? FormatHexInline(e.Data) : FormatAsciiInline(e.Data));
        }
        TrafficMonitorBox.Text = sb.ToString().TrimEnd();
        TrafficMonitorBox.ScrollToEnd();
    }

    private static string FormatAsciiInline(byte[] data)
    {
        var take = Math.Min(data.Length, 160);
        var sb = new StringBuilder(take + 8);
        for (var i = 0; i < take; i++)
        {
            var b = data[i];
            sb.Append(b is >= 0x20 and <= 0x7E ? (char)b : '·');
        }
        if (data.Length > take) sb.Append(" …");
        return sb.ToString();
    }

    private static string FormatHexInline(byte[] data)
    {
        var take = Math.Min(data.Length, 48);
        var sb = new StringBuilder(take * 3 + 8);
        for (var i = 0; i < take; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(data[i].ToString("X2", CultureInfo.InvariantCulture));
        }
        if (data.Length > take) sb.Append(" …");
        return sb.ToString();
    }

    private async Task ToggleRouteRunAsync(string routeId)
    {
        var snap = _engine.SnapshotRuntimes().FirstOrDefault(s => s.RouteId == routeId);
        try
        {
            if (snap is { IsRunning: true }) await _engine.StopRouteAsync(routeId);
            else await _engine.StartRouteAsync(routeId);
            RebuildAllViews();
        }
        catch (Exception ex)
        {
            var diag = _engine.VirtualHub.ProbeDiagnostics();
            var choice = await ShowConflictDialogAsync(
                "路由启停失败",
                ex.Message,
                !diag.UsbIpVhciAvailable
                    ? "未检测到 usbip-win2 虚拟串口驱动，请先下载安装后再启动该路由。"
                    : "请检查对应串口是否已被其他程序占用，或确认 usbip-win2 驱动状态。",
                "知道了",
                !diag.UsbIpVhciAvailable ? "自动下载安装驱动" : null,
                isDanger: true);
            if (choice == ConflictChoice.Secondary && !diag.UsbIpVhciAvailable)
                RunAutoInstallUsbIp(this, new RoutedEventArgs());
        }
    }

    private async void InspectorStartStop_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_selectedRouteId)) return;
        InspectorStartStopButton.IsEnabled = false;
        try { await ToggleRouteRunAsync(_selectedRouteId); }
        finally { InspectorStartStopButton.IsEnabled = true; }
    }

    private void InspectorEdit_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_selectedRouteId))
            OpenEditRouteModal(_selectedRouteId);
    }

    private void InspectorMonitor_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_selectedRouteId))
            OpenRouteInSerialAssistantMonitor(_selectedRouteId);
    }

    private void InspectorAddMonitor_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_selectedRouteId))
            OpenEditRouteModal(_selectedRouteId, appendMonitorBranch: true);
    }

    private async void InspectorDelete_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_selectedRouteId))
            await RequestDeleteRouteAsync(_selectedRouteId);
    }

    private void InspectorOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_updatingInspector || string.IsNullOrEmpty(_selectedRouteId)) return;
        _engine.UpdateRouteMetadata(
            _selectedRouteId,
            autoStart: InspectorAutoStartBox.IsChecked == true,
            allowReverseWrite: InspectorReverseWriteBox.IsChecked == true);
    }

    private void InspectorFraming_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingInspector || string.IsNullOrEmpty(_selectedRouteId)) return;
        var mode = InspectorFramingBox.SelectedIndex == 1 ? MergeFramingMode.Raw : MergeFramingMode.LineDelimited;
        _engine.UpdateRouteMetadata(_selectedRouteId, mergeFraming: mode);
    }

    private void TrafficMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string mode }) return;
        _trafficHexMode = string.Equals(mode, "HEX", StringComparison.OrdinalIgnoreCase);
        UpdateTrafficModeButtons();
        RefreshTrafficMonitor(forceFull: true);
    }

    private void UpdateTrafficModeButtons()
    {
        TrafficAsciiButton.Background = !_trafficHexMode ? (Brush)FindResource("SelectedBrush") : Brushes.Transparent;
        TrafficHexButton.Background = _trafficHexMode ? (Brush)FindResource("SelectedBrush") : Brushes.Transparent;
    }

    private void TrafficPause_Click(object sender, RoutedEventArgs e)
    {
        _trafficPaused = !_trafficPaused;
        TrafficPauseButton.Content = _trafficPaused ? "继续" : "暂停";
        if (!_trafficPaused) RefreshTrafficMonitor(forceFull: true);
    }

    private void TrafficClear_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_selectedRouteId)) return;
        _engine.ClearTraffic(_selectedRouteId);
        RefreshTrafficMonitor(forceFull: true);
    }

    private static string HubKey(string routeId) => "H:" + routeId;
    private static string EndpointKey(string routeId, string endpointId) => $"E:{routeId}:{endpointId}";
}
