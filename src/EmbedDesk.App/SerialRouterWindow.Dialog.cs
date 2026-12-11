using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using EmbedDesk.Infrastructure.SerialRouting;
using Microsoft.Win32;

namespace EmbedDesk.App;

public partial class SerialRouterWindow
{
    private SerialRouteMode _modalMode = SerialRouteMode.Splitter;
    private readonly List<EndpointDraft> _modalEndpoints = [];
    private string? _editingRouteId;
    private SerialRouteConfig? _editingOriginalRoute;
    private bool _modalNameManuallyEdited;
    private bool _loadingModalUi;
    private bool _previewResizeHooked;

    private void OpenNewRoute_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<SerialRouteMode>(tag, out var mode))
            OpenNewRouteModal(mode);
    }

    internal void OpenNewRouteModal(SerialRouteMode mode, EndpointDraft? presetSource = null)
    {
        EnsurePreviewResizeHooked();
        _editingRouteId = null;
        _editingOriginalRoute = null;
        _modalMode = mode;
        _modalNameManuallyEdited = false;
        _modalEndpoints.Clear();

        var defaultSource = presetSource ?? new EndpointDraft { SelectorType = "Nmea0183", Role = SerialEndpointRole.Primary };
        switch (mode)
        {
            case SerialRouteMode.Splitter:
                _modalEndpoints.Add(defaultSource with { Role = SerialEndpointRole.Primary });
                _modalEndpoints.Add(new EndpointDraft { SelectorType = "NewVirtualCom", Role = SerialEndpointRole.Peer, PreferredCom = "COM#" });
                _modalEndpoints.Add(new EndpointDraft { SelectorType = "NewVirtualCom", Role = SerialEndpointRole.Peer, PreferredCom = "COM#" });
                break;
            case SerialRouteMode.Merger:
                _modalEndpoints.Add(new EndpointDraft { SelectorType = "NewVirtualCom", Role = SerialEndpointRole.Primary, PreferredCom = "COM#" });
                _modalEndpoints.Add(presetSource is not null ? presetSource with { Role = SerialEndpointRole.Peer } : new EndpointDraft { SelectorType = "FileSource", Role = SerialEndpointRole.Peer });
                _modalEndpoints.Add(new EndpointDraft { SelectorType = "PhysicalCom", Role = SerialEndpointRole.Peer, PhysicalPort = _physicalPorts.FirstOrDefault()?.PortName ?? "" });
                break;
            case SerialRouteMode.Bridge:
                _modalEndpoints.Add(presetSource is not null ? presetSource with { Role = SerialEndpointRole.Primary } : new EndpointDraft { SelectorType = "NewVirtualCom", Role = SerialEndpointRole.Primary, PreferredCom = "COM#" });
                _modalEndpoints.Add(new EndpointDraft { SelectorType = "TcpServer", Role = SerialEndpointRole.Peer, Host = "127.0.0.1", Port = 9000 });
                break;
            case SerialRouteMode.Bus:
                _modalEndpoints.Add(presetSource is not null ? presetSource with { Role = SerialEndpointRole.Peer } : new EndpointDraft { SelectorType = "FileSource", Role = SerialEndpointRole.Peer });
                _modalEndpoints.Add(new EndpointDraft { SelectorType = "NewVirtualCom", Role = SerialEndpointRole.Peer, PreferredCom = "COM#" });
                _modalEndpoints.Add(new EndpointDraft { SelectorType = "NewVirtualCom", Role = SerialEndpointRole.Peer, PreferredCom = "COM#" });
                break;
        }

        ModalHeadingText.Text = "新建连接";
        ModalErrorText.Visibility = Visibility.Collapsed;
        ModalStartNowBox.IsChecked = true;
        ModalAutoStartBox.IsChecked = false;
        RefreshModalUi();
        NewRouteModalLayer.Visibility = Visibility.Visible;
        NewRouteScroll.ScrollToTop();
    }

    internal void OpenEditRouteModal(string routeId, bool appendNewEndpoint = false, SerialRouteMode? upgradeMode = null, bool appendMonitorBranch = false)
    {
        var cfg = _engine.GetRouteConfig(routeId);
        if (cfg is null) return;

        EnsurePreviewResizeHooked();
        _editingRouteId = cfg.Id;
        _editingOriginalRoute = cfg;
        _modalMode = upgradeMode ?? cfg.Mode;
        _modalNameManuallyEdited = true;
        _modalEndpoints.Clear();

        foreach (var ep in cfg.Endpoints)
            _modalEndpoints.Add(DraftFromEndpointConfig(ep));

        NormalizeRolesForMode(_modalMode);
        if (appendNewEndpoint && _modalMode != SerialRouteMode.Bridge)
        {
            _modalEndpoints.Add(new EndpointDraft
            {
                SelectorType = _modalMode == SerialRouteMode.Merger ? "PhysicalCom" : "NewVirtualCom",
                Role = SerialEndpointRole.Peer,
                PreferredCom = "COM#",
                PhysicalPort = _physicalPorts.FirstOrDefault()?.PortName ?? string.Empty
            });
        }
        if (appendMonitorBranch)
        {
            _modalEndpoints.Add(new EndpointDraft
            {
                SelectorType = "NewVirtualCom",
                Role = SerialEndpointRole.Monitor,
                PreferredCom = "COM#"
            });
        }

        ModalHeadingText.Text = appendMonitorBranch
            ? "添加只读监控分支并更新路由"
            : appendNewEndpoint ? "添加端点并更新路由" : "编辑路由拓扑与参数";
        ModalRouteNameBox.Text = cfg.Name;
        var running = _engine.SnapshotRuntimes().FirstOrDefault(r => r.RouteId == cfg.Id)?.IsRunning == true;
        ModalStartNowBox.IsChecked = running;
        ModalAutoStartBox.IsChecked = cfg.AutoStart;
        ModalErrorText.Visibility = Visibility.Collapsed;
        RefreshModalUi();
        NewRouteModalLayer.Visibility = Visibility.Visible;
        if (appendNewEndpoint || appendMonitorBranch) NewRouteScroll.ScrollToEnd();
        else NewRouteScroll.ScrollToTop();
    }

    internal void OpenDuplicateRouteModal(string routeId)
    {
        var cfg = _engine.GetRouteConfig(routeId);
        if (cfg is null) return;

        EnsurePreviewResizeHooked();
        _editingRouteId = null;
        _editingOriginalRoute = null;
        _modalMode = cfg.Mode;
        _modalNameManuallyEdited = true;
        _modalEndpoints.Clear();

        foreach (var ep in cfg.Endpoints)
        {
            var draft = DraftFromEndpointConfig(ep) with
            {
                OriginalEndpointId = null,
                OriginalCanvasX = double.NaN,
                OriginalCanvasY = double.NaN
            };
            // Avoid cloning the exact same virtual COM port ID by switching duplicated virtual COMs to auto-new
            if (draft.SelectorType == "ExistingVirtualCom")
            {
                draft.SelectorType = "NewVirtualCom";
                draft.ExistingVirtualPortId = string.Empty;
                draft.PreferredCom = "COM#";
            }
            _modalEndpoints.Add(draft);
        }

        ModalHeadingText.Text = "复制创建新路由";
        ModalRouteNameBox.Text = $"{cfg.Name} (副本)";
        ModalStartNowBox.IsChecked = false;
        ModalAutoStartBox.IsChecked = cfg.AutoStart;
        ModalErrorText.Visibility = Visibility.Collapsed;
        RefreshModalUi();
        NewRouteModalLayer.Visibility = Visibility.Visible;
        NewRouteScroll.ScrollToTop();
    }

    private void EnsurePreviewResizeHooked()
    {
        if (_previewResizeHooked) return;
        _previewResizeHooked = true;
        PreviewDiagramCanvas.SizeChanged += (_, _) =>
        {
            if (NewRouteModalLayer.Visibility == Visibility.Visible) UpdateModalPreviewDiagram();
        };
    }

    private EndpointDraft DraftFromEndpointConfig(SerialEndpointConfig ep) => ep.Kind switch
    {
        SerialEndpointKind.VirtualCom => !string.IsNullOrWhiteSpace(ep.VirtualPortId) && _engine.VirtualHub.TryGetPort(ep.VirtualPortId, out _)
            ? new EndpointDraft
            {
                OriginalEndpointId = ep.Id,
                OriginalCanvasX = ep.CanvasX,
                OriginalCanvasY = ep.CanvasY,
                Role = ep.Role,
                SelectorType = "ExistingVirtualCom",
                ExistingVirtualPortId = ep.VirtualPortId
            }
            : new EndpointDraft
            {
                OriginalEndpointId = ep.Id,
                OriginalCanvasX = ep.CanvasX,
                OriginalCanvasY = ep.CanvasY,
                Role = ep.Role,
                SelectorType = "NewVirtualCom",
                PreferredCom = string.IsNullOrWhiteSpace(ep.PreferredComPort) ? "COM#" : ep.PreferredComPort,
                OriginalVirtualSerial = ep.VirtualSerialNumber
            },
        SerialEndpointKind.PhysicalCom => new EndpointDraft
        {
            OriginalEndpointId = ep.Id,
            OriginalCanvasX = ep.CanvasX,
            OriginalCanvasY = ep.CanvasY,
            Role = ep.Role,
            SelectorType = "PhysicalCom",
            PhysicalPort = ep.PhysicalPortName,
            BaudRate = ep.BaudRate,
            DataBits = ep.DataBits,
            Parity = ep.Parity,
            StopBits = ep.StopBits,
            Handshake = ep.Handshake
        },
        SerialEndpointKind.TcpClient => new EndpointDraft
        {
            OriginalEndpointId = ep.Id,
            OriginalCanvasX = ep.CanvasX,
            OriginalCanvasY = ep.CanvasY,
            Role = ep.Role,
            SelectorType = "TcpClient",
            Host = ep.Host,
            Port = ep.Port
        },
        SerialEndpointKind.TcpServer => new EndpointDraft
        {
            OriginalEndpointId = ep.Id,
            OriginalCanvasX = ep.CanvasX,
            OriginalCanvasY = ep.CanvasY,
            Role = ep.Role,
            SelectorType = "TcpServer",
            Host = ep.Host,
            Port = ep.Port
        },
        SerialEndpointKind.Udp => new EndpointDraft
        {
            OriginalEndpointId = ep.Id,
            OriginalCanvasX = ep.CanvasX,
            OriginalCanvasY = ep.CanvasY,
            Role = ep.Role,
            SelectorType = "Udp",
            Host = ep.Host,
            Port = ep.Port,
            LocalPort = ep.LocalPort
        },
        SerialEndpointKind.FileSource => new EndpointDraft
        {
            OriginalEndpointId = ep.Id,
            OriginalCanvasX = ep.CanvasX,
            OriginalCanvasY = ep.CanvasY,
            Role = ep.Role,
            SelectorType = "FileSource",
            FilePath = ep.FilePath,
            FileFormat = ep.FileFormat,
            LoopPlayback = ep.LoopPlayback,
            BytesPerSecond = ep.BytesPerSecond
        },
        SerialEndpointKind.Nmea0183Simulator => new EndpointDraft
        {
            OriginalEndpointId = ep.Id,
            OriginalCanvasX = ep.CanvasX,
            OriginalCanvasY = ep.CanvasY,
            Role = ep.Role,
            SelectorType = "Nmea0183",
            Nmea0183 = ep.Nmea0183
        },
        SerialEndpointKind.Nmea2000Simulator => new EndpointDraft
        {
            OriginalEndpointId = ep.Id,
            OriginalCanvasX = ep.CanvasX,
            OriginalCanvasY = ep.CanvasY,
            Role = ep.Role,
            SelectorType = "Nmea2000",
            Nmea2000 = ep.Nmea2000
        },
        _ => new EndpointDraft { Role = ep.Role }
    };

    private void NormalizeRolesForMode(SerialRouteMode mode)
    {
        var active = _modalEndpoints.Where(d => d.Role != SerialEndpointRole.Monitor).ToList();
        if (mode == SerialRouteMode.Bus)
        {
            foreach (var d in active) d.Role = SerialEndpointRole.Peer;
            return;
        }
        for (var i = 0; i < active.Count; i++)
            active[i].Role = i == 0 ? SerialEndpointRole.Primary : SerialEndpointRole.Peer;
    }

    private void OpenNewRouteWithPresetSource(string token, SerialRouteMode? forcedMode = null)
    {
        var draft = DraftFromPaletteToken(token);
        OpenNewRouteModal(forcedMode ?? SerialRouteMode.Splitter, draft);
    }

    private EndpointDraft DraftFromPaletteToken(string token)
    {
        if (token == "FileSource") return new EndpointDraft { SelectorType = "FileSource" };
        if (token == "Nmea0183") return new EndpointDraft { SelectorType = "Nmea0183" };
        if (token == "Nmea2000") return new EndpointDraft { SelectorType = "Nmea2000" };
        if (token == "TcpServer") return new EndpointDraft { SelectorType = "TcpServer", Host = "127.0.0.1", Port = 9000 };
        if (token.StartsWith("Virtual:", StringComparison.Ordinal))
        {
            var id = token["Virtual:".Length..];
            return new EndpointDraft { SelectorType = "ExistingVirtualCom", ExistingVirtualPortId = id };
        }
        if (token.StartsWith("Physical:", StringComparison.Ordinal))
        {
            var port = token["Physical:".Length..];
            return new EndpointDraft { SelectorType = "PhysicalCom", PhysicalPort = port };
        }
        return new EndpointDraft { SelectorType = "NewVirtualCom", PreferredCom = "COM#" };
    }

    private SerialEndpointConfig CreateEndpointFromPaletteToken(string token) =>
        BuildConfigFromDraft(DraftFromPaletteToken(token));

    private void ModalModeCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !Enum.TryParse<SerialRouteMode>(tag, out var mode) || mode == _modalMode) return;
        if (_editingRouteId is not null)
        {
            if (mode == SerialRouteMode.Bridge && _modalEndpoints.Count(d => d.Role != SerialEndpointRole.Monitor) > 2)
            {
                ModalErrorText.Text = "当前路由包含超过 2 个通信端点，切换为「桥接」前请先将非监控端点减至 2 个。";
                ModalErrorText.Visibility = Visibility.Visible;
                return;
            }
            ModalErrorText.Visibility = Visibility.Collapsed;
            _modalMode = mode;
            NormalizeRolesForMode(mode);
            RefreshModalUi();
            return;
        }
        OpenNewRouteModal(mode);
    }

    private void ModalRouteName_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loadingModalUi) _modalNameManuallyEdited = true;
    }

    private void CloseNewRouteModal_Click(object sender, RoutedEventArgs e)
    {
        _editingRouteId = null;
        _editingOriginalRoute = null;
        NewRouteModalLayer.Visibility = Visibility.Collapsed;
    }

    private void ModalAddEndpoint_Click(object sender, RoutedEventArgs e)
    {
        if (_modalMode == SerialRouteMode.Bridge) return;
        var insertAt = _modalEndpoints.FindIndex(d => d.Role == SerialEndpointRole.Monitor);
        var draft = new EndpointDraft
        {
            SelectorType = _modalMode == SerialRouteMode.Merger ? "PhysicalCom" : "NewVirtualCom",
            Role = SerialEndpointRole.Peer,
            PreferredCom = "COM#",
            PhysicalPort = _physicalPorts.FirstOrDefault()?.PortName ?? ""
        };
        if (insertAt >= 0) _modalEndpoints.Insert(insertAt, draft);
        else _modalEndpoints.Add(draft);
        RefreshModalUi();
    }

    private void ModalAddMonitor_Click(object sender, RoutedEventArgs e)
    {
        _modalEndpoints.Add(new EndpointDraft
        {
            SelectorType = "NewVirtualCom",
            Role = SerialEndpointRole.Monitor,
            PreferredCom = "COM#"
        });
        RefreshModalUi();
        NewRouteScroll.ScrollToEnd();
    }

    private void RefreshModalUi()
    {
        _loadingModalUi = true;
        try
        {
            HighlightModeCard(ModeCardSplitter, _modalMode == SerialRouteMode.Splitter, SplitterBrush);
            HighlightModeCard(ModeCardMerger, _modalMode == SerialRouteMode.Merger, MergerBrush);
            HighlightModeCard(ModeCardBridge, _modalMode == SerialRouteMode.Bridge, BridgeBrush);
            HighlightModeCard(ModeCardBus, _modalMode == SerialRouteMode.Bus, BusBrush);

            ModalAddEndpointButton.Visibility = _modalMode == SerialRouteMode.Bridge ? Visibility.Collapsed : Visibility.Visible;
            ModalAddEndpointButton.Content = _modalMode switch
            {
                SerialRouteMode.Splitter => "+ 添加输出",
                SerialRouteMode.Merger => "+ 添加输入",
                SerialRouteMode.Bus => "+ 添加节点",
                _ => "+ 添加端点"
            };
            ModalCreateButton.Content = _editingRouteId is not null ? "保存更改" : $"创建{ModeLabel(_modalMode)}";

            if (!_modalNameManuallyEdited)
                ModalRouteNameBox.Text = SuggestRouteName();

            ModalEndpointsPanel.Children.Clear();
            for (var i = 0; i < _modalEndpoints.Count; i++)
            {
                ModalEndpointsPanel.Children.Add(BuildEndpointDraftCard(i, _modalEndpoints[i]));
            }

            UpdateModalPreviewDiagram();
            UpdateModalVirtualCountHint();
        }
        finally
        {
            _loadingModalUi = false;
        }
    }

    private void HighlightModeCard(Button card, bool active, Brush accent)
    {
        card.BorderBrush = active ? accent : (Brush)FindResource("LineBrush");
        card.BorderThickness = new Thickness(active ? 1.8 : 1.0);
        card.Background = active ? (Brush)FindResource("SelectedBrush") : (Brush)FindResource("PanelBrush");
    }

    private string SuggestRouteName()
    {
        var primary = _modalEndpoints.FirstOrDefault();
        var subject = primary is null ? "串口" : DescribeDraftShort(primary);
        return $"{ModeLabel(_modalMode)} {subject}";
    }

    private void UpdateModalVirtualCountHint()
    {
        var newVirtuals = _modalEndpoints.Count(d => d.SelectorType == "NewVirtualCom");
        ModalVirtualHintText.Text = newVirtuals > 0
            ? $"将创建 {newVirtuals} 个虚拟串口（需已安装 usbip-win2 驱动）。"
            : "仅使用现有端口、网络或内置数据源，无需创建新的虚拟串口。";
    }

    private void UpdateModalPreviewDiagram()
    {
        PreviewDiagramCanvas.Children.Clear();
        var width = PreviewDiagramCanvas.ActualWidth > 100 ? PreviewDiagramCanvas.ActualWidth : 610;
        var height = 76.0;
        var accent = ModeBrush(_modalMode);
        var centerX = width / 2.0;
        var centerY = height / 2.0;

        var leftItems = new List<(string Label, bool IsMonitor)>();
        var rightItems = new List<(string Label, bool IsMonitor)>();
        var active = _modalEndpoints.Where(d => d.Role != SerialEndpointRole.Monitor).ToArray();
        var monitors = _modalEndpoints.Where(d => d.Role == SerialEndpointRole.Monitor).ToArray();
        if (_modalMode == SerialRouteMode.Splitter)
        {
            leftItems.AddRange(active.Where(d => d.Role == SerialEndpointRole.Primary).Select(d => (DescribeDraftShort(d), false)));
            rightItems.AddRange(active.Where(d => d.Role != SerialEndpointRole.Primary).Select(d => (DescribeDraftShort(d), false)));
        }
        else if (_modalMode == SerialRouteMode.Merger)
        {
            leftItems.AddRange(active.Where(d => d.Role != SerialEndpointRole.Primary).Select(d => (DescribeDraftShort(d), false)));
            rightItems.AddRange(active.Where(d => d.Role == SerialEndpointRole.Primary).Select(d => (DescribeDraftShort(d), false)));
        }
        else if (_modalMode == SerialRouteMode.Bridge && active.Length >= 2)
        {
            leftItems.Add((DescribeDraftShort(active[0]), false));
            rightItems.Add((DescribeDraftShort(active[1]), false));
        }
        else
        {
            var half = Math.Max(1, active.Length / 2);
            for (var i = 0; i < active.Length; i++)
                (i < half ? leftItems : rightItems).Add((DescribeDraftShort(active[i]), false));
        }
        rightItems.AddRange(monitors.Select(d => (DescribeDraftShort(d) + " [监控]", true)));

        DrawPreviewSide(leftItems, isLeft: true, width, height, centerX, centerY, accent);
        DrawPreviewSide(rightItems, isLeft: false, width, height, centerX, centerY, accent);

        var hubCircle = new Ellipse
        {
            Width = 22,
            Height = 22,
            Stroke = accent,
            StrokeThickness = 1.8,
            Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#151C24"))
        };
        Canvas.SetLeft(hubCircle, centerX - 11);
        Canvas.SetTop(hubCircle, centerY - 11);
        PreviewDiagramCanvas.Children.Add(hubCircle);
    }

    private void DrawPreviewSide(List<(string Label, bool IsMonitor)> labels, bool isLeft, double width, double height, double centerX, double centerY, Brush accent)
    {
        if (labels.Count == 0) return;
        const double pillW = 160;
        const double pillH = 22;
        var x = isLeft ? 24 : width - 24 - pillW;
        var spacing = labels.Count == 1 ? 0 : Math.Min(28, (height - 14 - pillH) / Math.Max(1, labels.Count - 1));
        var startY = centerY - ((labels.Count - 1) * spacing + pillH) / 2.0;

        for (var i = 0; i < labels.Count; i++)
        {
            var (label, isMonitor) = labels[i];
            var y = startY + i * spacing;
            var p1 = isLeft ? new Point(x + pillW, y + pillH / 2.0) : new Point(centerX + 11, centerY);
            var p2 = isLeft ? new Point(centerX - 11, centerY) : new Point(x, y + pillH / 2.0);
            var dx = Math.Abs(p2.X - p1.X) * 0.45;
            var fig = new PathFigure { StartPoint = p1 };
            fig.Segments.Add(new BezierSegment(new Point(p1.X + dx, p1.Y), new Point(p2.X - dx, p2.Y), p2, true));
            var geo = new PathGeometry();
            geo.Figures.Add(fig);
            var linePath = new System.Windows.Shapes.Path { Data = geo, Stroke = isMonitor ? WarningBrush : accent, StrokeThickness = 1.5, Opacity = 0.85 };
            if (isMonitor) linePath.StrokeDashArray = new DoubleCollection { 4, 3 };
            PreviewDiagramCanvas.Children.Add(linePath);

            var pill = new Border
            {
                Width = pillW,
                Height = pillH,
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#171E27")),
                BorderBrush = isMonitor ? WarningBrush : (Brush)FindResource("LineBrush"),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(8, 0, 8, 0),
                Child = new TextBlock { Text = label, FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis }
            };
            Canvas.SetLeft(pill, x);
            Canvas.SetTop(pill, y);
            PreviewDiagramCanvas.Children.Add(pill);
        }
    }

    private Border BuildEndpointDraftCard(int index, EndpointDraft draft)
    {
        var isMonitor = draft.Role == SerialEndpointRole.Monitor;
        var activeCount = _modalEndpoints.Count(d => d.Role != SerialEndpointRole.Monitor);
        var activePos = isMonitor ? -1 : _modalEndpoints.Take(index + 1).Count(d => d.Role != SerialEndpointRole.Monitor) - 1;
        var roleTitle = isMonitor
            ? "监控分支"
            : _modalMode switch
            {
                SerialRouteMode.Splitter => activePos == 0 ? "源端口" : $"输出 {activePos}",
                SerialRouteMode.Merger => activePos == 0 ? "合并端口" : $"输入 {activePos}",
                SerialRouteMode.Bridge => activePos == 0 ? "端点 A" : "端点 B",
                _ => $"节点 {activePos + 1}"
            };

        var outer = new StackPanel();
        var header = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        header.Children.Add(new TextBlock
        {
            Text = roleTitle,
            Foreground = isMonitor ? WarningBrush : (Brush)FindResource("MutedBrush"),
            FontWeight = isMonitor ? FontWeights.SemiBold : FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 11.5
        });

        var typeCombo = new ComboBox { Style = (Style)FindResource("CompactFieldCombo") };
        var typeOptions = BuildTypeOptions();
        foreach (var (key, label) in typeOptions)
            typeCombo.Items.Add(new ComboBoxItem { Tag = key, Content = label });
        SelectTag(typeCombo, draft.SelectorType);
        typeCombo.SelectionChanged += (_, _) =>
        {
            if (_loadingModalUi || typeCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
            draft.SelectorType = tag;
            RefreshModalUi();
        };
        Grid.SetColumn(typeCombo, 1);
        header.Children.Add(typeCombo);

        var canRemove = isMonitor || (_modalMode != SerialRouteMode.Bridge && activeCount > 2 && !(activePos == 0 && _modalMode is SerialRouteMode.Splitter or SerialRouteMode.Merger));
        if (canRemove)
        {
            var delBtn = new Button { Content = "×", MinHeight = 24, Width = 26, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(0), Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFB4A5")) };
            delBtn.Click += (_, _) => { _modalEndpoints.RemoveAt(index); RefreshModalUi(); };
            Grid.SetColumn(delBtn, 2);
            header.Children.Add(delBtn);
        }
        outer.Children.Add(header);

        // Dynamic details panel per endpoint type
        switch (draft.SelectorType)
        {
            case "NewVirtualCom":
                outer.Children.Add(BuildNewVirtualComFields(draft));
                break;
            case "ExistingVirtualCom":
                outer.Children.Add(BuildExistingVirtualComFields(draft));
                break;
            case "PhysicalCom":
                outer.Children.Add(BuildPhysicalComFields(draft));
                break;
            case "TcpClient":
            case "TcpServer":
            case "Udp":
                outer.Children.Add(BuildNetworkFields(draft));
                break;
            case "FileSource":
                outer.Children.Add(BuildFileSourceFields(draft));
                break;
            case "Nmea0183":
                outer.Children.Add(BuildNmea0183Fields(draft));
                break;
            case "Nmea2000":
                outer.Children.Add(BuildNmea2000Fields(draft));
                break;
        }

        return new Border
        {
            Margin = new Thickness(0, 0, 0, 8),
            Padding = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#131820")),
            BorderBrush = (Brush)FindResource("LineBrush"),
            BorderThickness = new Thickness(1),
            Child = outer
        };
    }

    private List<(string Key, string Label)> BuildTypeOptions()
    {
        var list = new List<(string, string)>
        {
            ("NewVirtualCom", "新建虚拟串口 (usbip-win2)"),
            ("ExistingVirtualCom", "已有虚拟串口"),
            ("PhysicalCom", "真实串口"),
            ("TcpServer", "TCP 服务端"),
            ("TcpClient", "TCP 客户端"),
            ("Udp", "UDP 端点"),
            ("FileSource", "文件"),
            ("Nmea0183", "NMEA 0183 模拟器"),
            ("Nmea2000", "NMEA 2000 模拟器")
        };
        return list;
    }

    private UIElement BuildNewVirtualComFields(EndpointDraft draft)
    {
        var stack = new StackPanel();
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(new TextBlock { Text = "端口编号", Foreground = (Brush)FindResource("MutedBrush"), VerticalAlignment = VerticalAlignment.Center, FontSize = 11 });
        var comBox = new TextBox { Style = (Style)FindResource("CompactFieldBox"), Text = string.IsNullOrWhiteSpace(draft.PreferredCom) ? "COM#" : draft.PreferredCom };
        comBox.TextChanged += (_, _) => { draft.PreferredCom = comBox.Text.Trim(); UpdateModalPreviewDiagram(); };
        Grid.SetColumn(comBox, 1);
        row.Children.Add(comBox);
        stack.Children.Add(row);
        stack.Children.Add(new TextBlock { Text = "填 COM# 或留空自动分配；外部软件打开后可任意选择波特率，实时同步显示。", Foreground = (Brush)FindResource("MutedBrush"), FontSize = 10.5, Margin = new Thickness(68, 4, 0, 0), TextWrapping = TextWrapping.Wrap });
        return stack;
    }

    private UIElement BuildExistingVirtualComFields(EndpointDraft draft)
    {
        var managed = _engine.VirtualHub.GetManagedPorts();
        var combo = new ComboBox { Style = (Style)FindResource("CompactFieldCombo") };
        foreach (var vp in managed)
            combo.Items.Add(new ComboBoxItem { Tag = vp.PortId, Content = $"{vp.ComPortName} ({(string.IsNullOrEmpty(vp.InUseByRouteName) ? "空闲" : "使用中：" + vp.InUseByRouteName)})" });
        if (combo.Items.Count == 0)
            combo.Items.Add(new ComboBoxItem { Tag = "", Content = "当前无已挂载虚拟串口，请选择「新建虚拟串口」" });
        SelectTag(combo, draft.ExistingVirtualPortId);
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is ComboBoxItem { Tag: string id }) { draft.ExistingVirtualPortId = id; UpdateModalPreviewDiagram(); }
        };
        return combo;
    }

    private UIElement BuildPhysicalComFields(EndpointDraft draft)
    {
        var stack = new StackPanel();
        var portCombo = new ComboBox { Style = (Style)FindResource("CompactFieldCombo"), IsEditable = true, Margin = new Thickness(0, 0, 0, 6) };
        foreach (var p in _physicalPorts) portCombo.Items.Add(p.PortName);
        portCombo.Text = draft.PhysicalPort;
        portCombo.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => { draft.PhysicalPort = portCombo.Text.Trim(); UpdateModalPreviewDiagram(); }));
        portCombo.SelectionChanged += (_, _) => { if (portCombo.SelectedItem is string s) { draft.PhysicalPort = s; UpdateModalPreviewDiagram(); } };
        stack.Children.Add(portCombo);

        var grid = new Grid();
        for (var i = 0; i < 5; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var baudBox = new ComboBox { Style = (Style)FindResource("CompactFieldCombo"), IsEditable = true, Margin = new Thickness(0, 0, 4, 0) };
        foreach (var b in new[] { 9600, 19200, 38400, 57600, 115200, 230400, 460800, 921600 }) baudBox.Items.Add(b.ToString(CultureInfo.InvariantCulture));
        baudBox.Text = draft.BaudRate.ToString(CultureInfo.InvariantCulture);
        baudBox.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => { if (int.TryParse(baudBox.Text.Trim(), out var v)) draft.BaudRate = v; }));

        var bitsBox = new ComboBox { Style = (Style)FindResource("CompactFieldCombo"), Margin = new Thickness(0, 0, 4, 0) };
        foreach (var bits in new[] { 8, 7, 6, 5 }) bitsBox.Items.Add(new ComboBoxItem { Tag = bits, Content = $"{bits} 位" });
        bitsBox.SelectedIndex = draft.DataBits switch { 7 => 1, 6 => 2, 5 => 3, _ => 0 };
        bitsBox.SelectionChanged += (_, _) => { if (bitsBox.SelectedItem is ComboBoxItem { Tag: int v }) draft.DataBits = v; };
        Grid.SetColumn(bitsBox, 1);

        var parityBox = new ComboBox { Style = (Style)FindResource("CompactFieldCombo"), Margin = new Thickness(0, 0, 4, 0) };
        parityBox.Items.Add(new ComboBoxItem { Tag = Parity.None, Content = "无校验" });
        parityBox.Items.Add(new ComboBoxItem { Tag = Parity.Odd, Content = "奇校验" });
        parityBox.Items.Add(new ComboBoxItem { Tag = Parity.Even, Content = "偶校验" });
        parityBox.SelectedIndex = draft.Parity switch { Parity.Odd => 1, Parity.Even => 2, _ => 0 };
        parityBox.SelectionChanged += (_, _) => { if (parityBox.SelectedItem is ComboBoxItem { Tag: Parity v }) draft.Parity = v; };
        Grid.SetColumn(parityBox, 2);

        var stopBox = new ComboBox { Style = (Style)FindResource("CompactFieldCombo"), Margin = new Thickness(0, 0, 4, 0) };
        stopBox.Items.Add(new ComboBoxItem { Tag = StopBits.One, Content = "1 停止位" });
        stopBox.Items.Add(new ComboBoxItem { Tag = StopBits.OnePointFive, Content = "1.5 停止位" });
        stopBox.Items.Add(new ComboBoxItem { Tag = StopBits.Two, Content = "2 停止位" });
        stopBox.SelectedIndex = draft.StopBits switch { StopBits.OnePointFive => 1, StopBits.Two => 2, _ => 0 };
        stopBox.SelectionChanged += (_, _) => { if (stopBox.SelectedItem is ComboBoxItem { Tag: StopBits v }) draft.StopBits = v; };
        Grid.SetColumn(stopBox, 3);

        var flowBox = new ComboBox { Style = (Style)FindResource("CompactFieldCombo") };
        flowBox.Items.Add(new ComboBoxItem { Tag = Handshake.None, Content = "无流控" });
        flowBox.Items.Add(new ComboBoxItem { Tag = Handshake.RequestToSend, Content = "RTS/CTS" });
        flowBox.Items.Add(new ComboBoxItem { Tag = Handshake.XOnXOff, Content = "XON/XOFF" });
        flowBox.SelectedIndex = draft.Handshake switch { Handshake.RequestToSend => 1, Handshake.XOnXOff => 2, _ => 0 };
        flowBox.SelectionChanged += (_, _) => { if (flowBox.SelectedItem is ComboBoxItem { Tag: Handshake v }) draft.Handshake = v; };
        Grid.SetColumn(flowBox, 4);

        grid.Children.Add(baudBox);
        grid.Children.Add(bitsBox);
        grid.Children.Add(parityBox);
        grid.Children.Add(stopBox);
        grid.Children.Add(flowBox);
        stack.Children.Add(grid);
        return stack;
    }

    private UIElement BuildNetworkFields(EndpointDraft draft)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
        if (draft.SelectorType == "Udp")
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
        }

        grid.Children.Add(new TextBlock { Text = draft.SelectorType == "TcpServer" ? "监听 IP" : "目标地址", Foreground = (Brush)FindResource("MutedBrush"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), FontSize = 11 });
        var hostBox = new TextBox { Style = (Style)FindResource("CompactFieldBox"), Text = draft.Host, Margin = new Thickness(0, 0, 8, 0) };
        hostBox.TextChanged += (_, _) => { draft.Host = hostBox.Text.Trim(); UpdateModalPreviewDiagram(); };
        Grid.SetColumn(hostBox, 1);

        var portLabel = new TextBlock { Text = "端口", Foreground = (Brush)FindResource("MutedBrush"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), FontSize = 11 };
        Grid.SetColumn(portLabel, 2);
        var portBox = new TextBox { Style = (Style)FindResource("CompactFieldBox"), Text = draft.Port.ToString(CultureInfo.InvariantCulture) };
        portBox.TextChanged += (_, _) => { if (int.TryParse(portBox.Text.Trim(), out var v)) { draft.Port = v; UpdateModalPreviewDiagram(); } };
        Grid.SetColumn(portBox, 3);

        grid.Children.Add(hostBox);
        grid.Children.Add(portLabel);
        grid.Children.Add(portBox);

        if (draft.SelectorType == "Udp")
        {
            var localLabel = new TextBlock { Text = "本机端口", Foreground = (Brush)FindResource("MutedBrush"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 6, 0), FontSize = 11 };
            Grid.SetColumn(localLabel, 4);
            var localBox = new TextBox { Style = (Style)FindResource("CompactFieldBox"), Text = draft.LocalPort.ToString(CultureInfo.InvariantCulture) };
            localBox.TextChanged += (_, _) => { if (int.TryParse(localBox.Text.Trim(), out var v)) draft.LocalPort = v; };
            Grid.SetColumn(localBox, 5);
            grid.Children.Add(localLabel);
            grid.Children.Add(localBox);
        }
        return grid;
    }

    private UIElement BuildFileSourceFields(EndpointDraft draft)
    {
        var stack = new StackPanel();

        var fmtRow = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        fmtRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
        fmtRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
        fmtRow.Children.Add(new TextBlock { Text = "文件格式", Foreground = (Brush)FindResource("MutedBrush"), VerticalAlignment = VerticalAlignment.Center, FontSize = 11 });
        var fmtBox = new ComboBox { Style = (Style)FindResource("CompactFieldCombo") };
        fmtBox.Items.Add(new ComboBoxItem { Tag = FileReplayFormat.RawBytes, Content = "原始字节" });
        fmtBox.Items.Add(new ComboBoxItem { Tag = FileReplayFormat.Lines, Content = "按行文本 (CRLF)" });
        fmtBox.Items.Add(new ComboBoxItem { Tag = FileReplayFormat.EdbgTrace, Content = "EmbedDesk .edbgtrace" });
        fmtBox.SelectedIndex = (int)draft.FileFormat;
        fmtBox.SelectionChanged += (_, _) => { if (fmtBox.SelectedItem is ComboBoxItem { Tag: FileReplayFormat f }) draft.FileFormat = f; };
        Grid.SetColumn(fmtBox, 1);
        fmtRow.Children.Add(fmtBox);
        stack.Children.Add(fmtRow);

        var pathRow = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var pathBox = new TextBox { Style = (Style)FindResource("CompactFieldBox"), Text = draft.FilePath, ToolTip = "文件绝对路径" };
        pathBox.TextChanged += (_, _) => { draft.FilePath = pathBox.Text.Trim(); UpdateModalPreviewDiagram(); };
        var browseBtn = new Button { Content = "浏览", MinHeight = 26, Padding = new Thickness(12, 2, 12, 2), Margin = new Thickness(6, 0, 0, 0) };
        browseBtn.Click += (_, _) =>
        {
            var dlg = new OpenFileDialog { Title = "选择回放源文件", Filter = "所有文件|*.*|NMEA / 文本|*.txt;*.nmea;*.log;*.csv|EmbedDesk 录制|*.edbgtrace" };
            if (dlg.ShowDialog(this) == true) pathBox.Text = dlg.FileName;
        };
        Grid.SetColumn(browseBtn, 1);
        pathRow.Children.Add(pathBox);
        pathRow.Children.Add(browseBtn);
        stack.Children.Add(pathRow);

        var paceRow = new StackPanel { Orientation = Orientation.Horizontal };
        var loopBox = new CheckBox { Content = "循环回放", IsChecked = draft.LoopPlayback, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
        loopBox.Checked += (_, _) => draft.LoopPlayback = true;
        loopBox.Unchecked += (_, _) => draft.LoopPlayback = false;
        var rateLabel = new TextBlock { Text = "每秒字节数", Foreground = (Brush)FindResource("MutedBrush"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), FontSize = 11 };
        var rateBox = new TextBox { Style = (Style)FindResource("CompactFieldBox"), Width = 84, Text = draft.BytesPerSecond.ToString(CultureInfo.InvariantCulture) };
        rateBox.TextChanged += (_, _) => { if (int.TryParse(rateBox.Text.Trim(), out var v)) draft.BytesPerSecond = v; };
        paceRow.Children.Add(loopBox);
        paceRow.Children.Add(rateLabel);
        paceRow.Children.Add(rateBox);
        stack.Children.Add(paceRow);

        return stack;
    }

    private UIElement BuildNmea0183Fields(EndpointDraft draft)
    {
        var c = draft.Nmea0183;
        var stack = new StackPanel();

        // Position & Motion
        stack.Children.Add(new TextBlock { Text = "位置与运动", Foreground = (Brush)FindResource("MutedBrush"), FontSize = 10.5, Margin = new Thickness(0, 2, 0, 4) });
        var row1 = BuildLabeledRow(
            ("起始纬度 (°)", c.StartLatitude.ToString("0.####", CultureInfo.InvariantCulture), s => { if (double.TryParse(s, CultureInfo.InvariantCulture, out var v)) draft.Nmea0183 = draft.Nmea0183 with { StartLatitude = v }; }),
            ("起始经度 (°)", c.StartLongitude.ToString("0.####", CultureInfo.InvariantCulture), s => { if (double.TryParse(s, CultureInfo.InvariantCulture, out var v)) draft.Nmea0183 = draft.Nmea0183 with { StartLongitude = v }; }),
            ("真航向 (°)", c.TrueHeadingDeg.ToString("0.#", CultureInfo.InvariantCulture), s => { if (double.TryParse(s, CultureInfo.InvariantCulture, out var v)) draft.Nmea0183 = draft.Nmea0183 with { TrueHeadingDeg = v }; }),
            ("速度 (节)", c.SpeedKnots.ToString("0.#", CultureInfo.InvariantCulture), s => { if (double.TryParse(s, CultureInfo.InvariantCulture, out var v)) draft.Nmea0183 = draft.Nmea0183 with { SpeedKnots = v }; }));
        stack.Children.Add(row1);

        var row2 = new Grid { Margin = new Thickness(0, 5, 0, 5) };
        for (var i = 0; i < 4; i++) row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var motionBox = new ComboBox { Style = (Style)FindResource("CompactFieldCombo"), Margin = new Thickness(0, 0, 5, 0) };
        motionBox.Items.Add(new ComboBoxItem { Tag = NmeaMotionMode.Static, Content = "静止" });
        motionBox.Items.Add(new ComboBoxItem { Tag = NmeaMotionMode.AlongHeading, Content = "沿航向移动" });
        motionBox.Items.Add(new ComboBoxItem { Tag = NmeaMotionMode.Circle, Content = "环形航行" });
        motionBox.SelectedIndex = (int)c.MotionMode;
        motionBox.SelectionChanged += (_, _) => { if (motionBox.SelectedItem is ComboBoxItem { Tag: NmeaMotionMode m }) draft.Nmea0183 = draft.Nmea0183 with { MotionMode = m }; };
        var motionWrap = WrapField("运动模式", motionBox);
        row2.Children.Add(motionWrap);

        var fixBox = new ComboBox { Style = (Style)FindResource("CompactFieldCombo"), Margin = new Thickness(0, 0, 5, 0) };
        fixBox.Items.Add(new ComboBoxItem { Tag = NmeaFixQuality.Gps, Content = "GPS" });
        fixBox.Items.Add(new ComboBoxItem { Tag = NmeaFixQuality.Dgps, Content = "DGPS" });
        fixBox.Items.Add(new ComboBoxItem { Tag = NmeaFixQuality.RtkFixed, Content = "RTK 固定解" });
        fixBox.Items.Add(new ComboBoxItem { Tag = NmeaFixQuality.RtkFloat, Content = "RTK 浮点解" });
        fixBox.Items.Add(new ComboBoxItem { Tag = NmeaFixQuality.None, Content = "无定位" });
        SelectTag(fixBox, c.FixQuality);
        fixBox.SelectionChanged += (_, _) => { if (fixBox.SelectedItem is ComboBoxItem { Tag: NmeaFixQuality q }) draft.Nmea0183 = draft.Nmea0183 with { FixQuality = q }; };
        var fixWrap = WrapField("定位质量", fixBox);
        Grid.SetColumn(fixWrap, 1);
        row2.Children.Add(fixWrap);

        var noiseWrap = WrapField("位置噪声 (米)", CreateBoundTextBox(c.PositionNoiseMeters.ToString("0.#", CultureInfo.InvariantCulture), s => { if (double.TryParse(s, CultureInfo.InvariantCulture, out var v)) draft.Nmea0183 = draft.Nmea0183 with { PositionNoiseMeters = v }; }, 5));
        Grid.SetColumn(noiseWrap, 2);
        row2.Children.Add(noiseWrap);

        var satsWrap = WrapField("卫星数", CreateBoundTextBox(c.Satellites.ToString(CultureInfo.InvariantCulture), s => { if (int.TryParse(s, out var v)) draft.Nmea0183 = draft.Nmea0183 with { Satellites = v }; }, 0));
        Grid.SetColumn(satsWrap, 3);
        row2.Children.Add(satsWrap);
        stack.Children.Add(row2);

        // DOP & Altitude
        var row3 = BuildLabeledRow(
            ("HDOP", c.Hdop.ToString("0.0", CultureInfo.InvariantCulture), s => { if (double.TryParse(s, CultureInfo.InvariantCulture, out var v)) draft.Nmea0183 = draft.Nmea0183 with { Hdop = v }; }),
            ("VDOP", c.Vdop.ToString("0.0", CultureInfo.InvariantCulture), s => { if (double.TryParse(s, CultureInfo.InvariantCulture, out var v)) draft.Nmea0183 = draft.Nmea0183 with { Vdop = v }; }),
            ("PDOP", c.Pdop.ToString("0.0", CultureInfo.InvariantCulture), s => { if (double.TryParse(s, CultureInfo.InvariantCulture, out var v)) draft.Nmea0183 = draft.Nmea0183 with { Pdop = v }; }),
            ("海拔 (米)", c.AltitudeMeters.ToString("0.#", CultureInfo.InvariantCulture), s => { if (double.TryParse(s, CultureInfo.InvariantCulture, out var v)) draft.Nmea0183 = draft.Nmea0183 with { AltitudeMeters = v }; }));
        stack.Children.Add(row3);

        // Output sentences & Talker / Interval
        stack.Children.Add(new TextBlock { Text = "输出语句与周期", Foreground = (Brush)FindResource("MutedBrush"), FontSize = 10.5, Margin = new Thickness(0, 6, 0, 4) });
        var sentenceBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 5) };
        var talkerBox = new ComboBox { Style = (Style)FindResource("CompactFieldCombo"), Width = 64, Margin = new Thickness(0, 0, 10, 3) };
        foreach (var t in new[] { "GP", "GN", "GB", "GL", "GA" }) talkerBox.Items.Add(t);
        talkerBox.SelectedItem = c.TalkerId;
        talkerBox.SelectionChanged += (_, _) => { if (talkerBox.SelectedItem is string t) draft.Nmea0183 = draft.Nmea0183 with { TalkerId = t }; };
        sentenceBar.Children.Add(talkerBox);

        AddSentenceToggle(sentenceBar, "RMC", c.EnableRmc, b => draft.Nmea0183 = draft.Nmea0183 with { EnableRmc = b });
        AddSentenceToggle(sentenceBar, "GGA", c.EnableGga, b => draft.Nmea0183 = draft.Nmea0183 with { EnableGga = b });
        AddSentenceToggle(sentenceBar, "GLL", c.EnableGll, b => draft.Nmea0183 = draft.Nmea0183 with { EnableGll = b });
        AddSentenceToggle(sentenceBar, "GSA", c.EnableGsa, b => draft.Nmea0183 = draft.Nmea0183 with { EnableGsa = b });
        AddSentenceToggle(sentenceBar, "GSV", c.EnableGsv, b => draft.Nmea0183 = draft.Nmea0183 with { EnableGsv = b });
        AddSentenceToggle(sentenceBar, "VTG", c.EnableVtg, b => draft.Nmea0183 = draft.Nmea0183 with { EnableVtg = b });
        AddSentenceToggle(sentenceBar, "ZDA", c.EnableZda, b => draft.Nmea0183 = draft.Nmea0183 with { EnableZda = b });
        AddSentenceToggle(sentenceBar, "HDT", c.EnableHdt, b => draft.Nmea0183 = draft.Nmea0183 with { EnableHdt = b });
        stack.Children.Add(sentenceBar);

        var intervalRow = new StackPanel { Orientation = Orientation.Horizontal };
        intervalRow.Children.Add(new TextBlock { Text = "发送间隔 (毫秒)", Foreground = (Brush)FindResource("MutedBrush"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), FontSize = 11 });
        intervalRow.Children.Add(CreateBoundTextBox(c.IntervalMs.ToString(CultureInfo.InvariantCulture), s => { if (int.TryParse(s, out var v)) draft.Nmea0183 = draft.Nmea0183 with { IntervalMs = v }; }, 0, width: 84));
        stack.Children.Add(intervalRow);

        return stack;
    }

    private UIElement BuildNmea2000Fields(EndpointDraft draft)
    {
        var c = draft.Nmea2000;
        var stack = new StackPanel();

        var fmtRow = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        fmtRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
        fmtRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        fmtRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        fmtRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
        fmtRow.Children.Add(new TextBlock { Text = "串口网关格式", Foreground = (Brush)FindResource("MutedBrush"), VerticalAlignment = VerticalAlignment.Center, FontSize = 11 });
        var fmtBox = new ComboBox { Style = (Style)FindResource("CompactFieldCombo"), Margin = new Thickness(0, 0, 8, 0) };
        fmtBox.Items.Add(new ComboBoxItem { Tag = Nmea2000WireFormat.ActisenseAscii, Content = "Actisense NGT-1 ASCII" });
        fmtBox.Items.Add(new ComboBoxItem { Tag = Nmea2000WireFormat.SeaSmartPcdin, Content = "SeaSmart $PCDIN" });
        fmtBox.SelectedIndex = (int)c.Format;
        fmtBox.SelectionChanged += (_, _) => { if (fmtBox.SelectedItem is ComboBoxItem { Tag: Nmea2000WireFormat f }) draft.Nmea2000 = draft.Nmea2000 with { Format = f }; };
        Grid.SetColumn(fmtBox, 1);
        var intLabel = new TextBlock { Text = "间隔 (ms)", Foreground = (Brush)FindResource("MutedBrush"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), FontSize = 11 };
        Grid.SetColumn(intLabel, 2);
        var intBox = CreateBoundTextBox(c.IntervalMs.ToString(CultureInfo.InvariantCulture), s => { if (int.TryParse(s, out var v)) draft.Nmea2000 = draft.Nmea2000 with { IntervalMs = v }; }, 0);
        Grid.SetColumn(intBox, 3);
        fmtRow.Children.Add(fmtBox);
        fmtRow.Children.Add(intLabel);
        fmtRow.Children.Add(intBox);
        stack.Children.Add(fmtRow);

        stack.Children.Add(BuildLabeledRow(
            ("纬度 (°)", c.StartLatitude.ToString("0.####", CultureInfo.InvariantCulture), s => { if (double.TryParse(s, CultureInfo.InvariantCulture, out var v)) draft.Nmea2000 = draft.Nmea2000 with { StartLatitude = v }; }),
            ("经度 (°)", c.StartLongitude.ToString("0.####", CultureInfo.InvariantCulture), s => { if (double.TryParse(s, CultureInfo.InvariantCulture, out var v)) draft.Nmea2000 = draft.Nmea2000 with { StartLongitude = v }; }),
            ("航速 (节)", c.SpeedKnots.ToString("0.#", CultureInfo.InvariantCulture), s => { if (double.TryParse(s, CultureInfo.InvariantCulture, out var v)) draft.Nmea2000 = draft.Nmea2000 with { SpeedKnots = v }; }),
            ("水深 (米)", c.WaterDepthMeters.ToString("0.#", CultureInfo.InvariantCulture), s => { if (double.TryParse(s, CultureInfo.InvariantCulture, out var v)) draft.Nmea2000 = draft.Nmea2000 with { WaterDepthMeters = v }; })));

        var pgnBar = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        AddSentenceToggle(pgnBar, "PGN 129025 位置", c.EnablePosition, b => draft.Nmea2000 = draft.Nmea2000 with { EnablePosition = b });
        AddSentenceToggle(pgnBar, "PGN 129026 航速航向", c.EnableCogSog, b => draft.Nmea2000 = draft.Nmea2000 with { EnableCogSog = b });
        AddSentenceToggle(pgnBar, "PGN 127250 艏向", c.EnableHeading, b => draft.Nmea2000 = draft.Nmea2000 with { EnableHeading = b });
        AddSentenceToggle(pgnBar, "PGN 128267 水深", c.EnableDepth, b => draft.Nmea2000 = draft.Nmea2000 with { EnableDepth = b });
        AddSentenceToggle(pgnBar, "PGN 130306 风速风向", c.EnableWind, b => draft.Nmea2000 = draft.Nmea2000 with { EnableWind = b });
        stack.Children.Add(pgnBar);
        return stack;
    }

    private Grid BuildLabeledRow(params (string Label, string Value, Action<string> OnChanged)[] items)
    {
        var grid = new Grid();
        for (var i = 0; i < items.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var box = CreateBoundTextBox(items[i].Value, items[i].OnChanged, i < items.Length - 1 ? 5 : 0);
            var cell = WrapField(items[i].Label, box);
            Grid.SetColumn(cell, i);
            grid.Children.Add(cell);
        }
        return grid;
    }

    private StackPanel WrapField(string label, UIElement control)
    {
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = label, Foreground = (Brush)FindResource("MutedBrush"), FontSize = 10.5, Margin = new Thickness(0, 0, 0, 2) });
        sp.Children.Add(control);
        return sp;
    }

    private TextBox CreateBoundTextBox(string initial, Action<string> onChanged, double rightMargin, double width = double.NaN)
    {
        var box = new TextBox
        {
            Style = (Style)FindResource("CompactFieldBox"),
            Text = initial,
            Margin = new Thickness(0, 0, rightMargin, 0)
        };
        if (!double.IsNaN(width)) box.Width = width;
        box.TextChanged += (_, _) => onChanged(box.Text.Trim());
        return box;
    }

    private static void AddSentenceToggle(WrapPanel panel, string text, bool initial, Action<bool> setter)
    {
        var cb = new CheckBox { Content = text, IsChecked = initial, Margin = new Thickness(0, 0, 10, 3), VerticalAlignment = VerticalAlignment.Center };
        cb.Checked += (_, _) => setter(true);
        cb.Unchecked += (_, _) => setter(false);
        panel.Children.Add(cb);
    }

    private async void ModalCreate_Click(object sender, RoutedEventArgs e)
    {
        ModalCreateButton.IsEnabled = false;
        ModalErrorText.Visibility = Visibility.Collapsed;
        try
        {
            var endpoints = _modalEndpoints.Select(BuildConfigFromDraft).ToArray();
            var name = string.IsNullOrWhiteSpace(ModalRouteNameBox.Text) ? SuggestRouteName() : ModalRouteNameBox.Text.Trim();

            if (ModalStartNowBox.IsChecked == true)
            {
                foreach (var ep in endpoints)
                {
                    if (ep.Kind == SerialEndpointKind.PhysicalCom && !string.IsNullOrWhiteSpace(ep.PhysicalPortName))
                    {
                        var busyIn = _engine.FindRunningRoutesUsingPhysicalPort(ep.PhysicalPortName, _editingRouteId);
                        if (busyIn.Count > 0)
                            throw new InvalidOperationException($"串口占用冲突：{ep.PhysicalPortName} 当前正被运行中的路由“{busyIn[0].Name}”使用，请先停止该路由或取消「立即启动」。");
                    }
                }
            }

            if (_editingRouteId is not null && _editingOriginalRoute is not null)
            {
                var updated = _editingOriginalRoute with
                {
                    Name = name,
                    Mode = _modalMode,
                    AutoStart = ModalAutoStartBox.IsChecked == true,
                    Endpoints = endpoints
                };
                // Reset canvas positions to NaN if endpoint count changed so layout stays neat, or keep existing Hub/Endpoint coords when matching
                if (updated.Endpoints.Count != _editingOriginalRoute.Endpoints.Count)
                {
                    updated = updated with
                    {
                        HubX = double.NaN,
                        HubY = double.NaN,
                        Endpoints = updated.Endpoints.Select(x => x with { CanvasX = double.NaN, CanvasY = double.NaN }).ToArray()
                    };
                }
                await _engine.UpdateRouteAsync(updated);
                if (ModalStartNowBox.IsChecked == true)
                    await _engine.StartRouteAsync(updated.Id);
                else
                    await _engine.StopRouteAsync(updated.Id);

                _selectedRouteId = updated.Id;
                _editingRouteId = null;
                _editingOriginalRoute = null;
                NewRouteModalLayer.Visibility = Visibility.Collapsed;
                SelectPage("Topology");
                RebuildAllViews();
                RequestFlowWebViewFit();
                return;
            }

            var route = new SerialRouteConfig
            {
                Name = name,
                Mode = _modalMode,
                AutoStart = ModalAutoStartBox.IsChecked == true,
                MergeFraming = MergeFramingMode.LineDelimited,
                Endpoints = endpoints
            };

            var created = await _engine.AddRouteAsync(route, startImmediately: ModalStartNowBox.IsChecked == true);
            AssignNextFreeRouteLayout(created.Id);
            _selectedRouteId = created.Id;
            NewRouteModalLayer.Visibility = Visibility.Collapsed;
            SelectPage("Topology");
            RebuildAllViews();
            ZoomFit_Click(this, new RoutedEventArgs());
            RequestFlowWebViewFit();
        }
        catch (Exception ex)
        {
            ModalErrorText.Text = ex.Message;
            ModalErrorText.Visibility = Visibility.Visible;
        }
        finally
        {
            ModalCreateButton.IsEnabled = true;
        }
    }

    private SerialEndpointConfig BuildConfigFromDraft(EndpointDraft d)
    {
        var epId = string.IsNullOrWhiteSpace(d.OriginalEndpointId) ? Guid.NewGuid().ToString("N")[..10] : d.OriginalEndpointId;
        SerialEndpointConfig cfg = d.SelectorType switch
        {
            "NewVirtualCom" => new SerialEndpointConfig
            {
                Id = epId,
                Kind = SerialEndpointKind.VirtualCom,
                Role = d.Role,
                PreferredComPort = d.PreferredCom is "COM#" ? string.Empty : d.PreferredCom,
                VirtualSerialNumber = d.OriginalVirtualSerial ?? string.Empty
            },
            "ExistingVirtualCom" => string.IsNullOrWhiteSpace(d.ExistingVirtualPortId)
                ? throw new ArgumentException("请选择一个已存在的虚拟串口，或改为「新建虚拟串口」。")
                : new SerialEndpointConfig
                {
                    Id = epId,
                    Kind = SerialEndpointKind.VirtualCom,
                    Role = d.Role,
                    VirtualPortId = d.ExistingVirtualPortId
                },
            "PhysicalCom" => string.IsNullOrWhiteSpace(d.PhysicalPort)
                ? throw new ArgumentException("请为真实串口端点选择或填写 COM 端口号。")
                : new SerialEndpointConfig
                {
                    Id = epId,
                    Kind = SerialEndpointKind.PhysicalCom,
                    Role = d.Role,
                    PhysicalPortName = d.PhysicalPort,
                    BaudRate = d.BaudRate,
                    DataBits = d.DataBits,
                    Parity = d.Parity,
                    StopBits = d.StopBits,
                    Handshake = d.Handshake
                },
            "TcpClient" => new SerialEndpointConfig { Id = epId, Kind = SerialEndpointKind.TcpClient, Role = d.Role, Host = d.Host, Port = d.Port },
            "TcpServer" => new SerialEndpointConfig { Id = epId, Kind = SerialEndpointKind.TcpServer, Role = d.Role, Host = d.Host, Port = d.Port },
            "Udp" => new SerialEndpointConfig { Id = epId, Kind = SerialEndpointKind.Udp, Role = d.Role, Host = d.Host, Port = d.Port, LocalPort = d.LocalPort },
            "FileSource" => string.IsNullOrWhiteSpace(d.FilePath)
                ? throw new ArgumentException("请为文件源选择要回放的文件路径。")
                : new SerialEndpointConfig
                {
                    Id = epId,
                    Kind = SerialEndpointKind.FileSource,
                    Role = d.Role,
                    FilePath = d.FilePath,
                    FileFormat = d.FileFormat,
                    LoopPlayback = d.LoopPlayback,
                    BytesPerSecond = d.BytesPerSecond
                },
            "Nmea0183" => new SerialEndpointConfig { Id = epId, Kind = SerialEndpointKind.Nmea0183Simulator, Role = d.Role, Nmea0183 = d.Nmea0183 },
            "Nmea2000" => new SerialEndpointConfig { Id = epId, Kind = SerialEndpointKind.Nmea2000Simulator, Role = d.Role, Nmea2000 = d.Nmea2000 },
            _ => throw new ArgumentException($"未知端点类型：{d.SelectorType}")
        };
        return cfg with { CanvasX = d.OriginalCanvasX, CanvasY = d.OriginalCanvasY };
    }

    private string DescribeDraftShort(EndpointDraft d) => d.SelectorType switch
    {
        "NewVirtualCom" => string.IsNullOrWhiteSpace(d.PreferredCom) || d.PreferredCom == "COM#" ? "COM (自动) (新)" : $"{d.PreferredCom} (新)",
        "ExistingVirtualCom" => _engine.VirtualHub.TryGetPort(d.ExistingVirtualPortId, out var vp) ? vp!.ComPortName : "虚拟串口",
        "PhysicalCom" => string.IsNullOrWhiteSpace(d.PhysicalPort) ? "真实串口" : d.PhysicalPort,
        "TcpServer" => $"TCP :{d.Port}",
        "TcpClient" => $"TCP {d.Host}:{d.Port}",
        "Udp" => $"UDP :{d.Port}",
        "FileSource" => string.IsNullOrWhiteSpace(d.FilePath) ? "文件" : System.IO.Path.GetFileName(d.FilePath),
        "Nmea0183" => "NMEA 0183 模拟器",
        "Nmea2000" => "NMEA 2000 模拟器",
        _ => "端点"
    };

    private static void SelectTag(ComboBox box, object? tag)
    {
        foreach (var item in box.Items.OfType<ComboBoxItem>())
        {
            if (Equals(item.Tag, tag)) { box.SelectedItem = item; return; }
        }
        if (box.Items.Count > 0) box.SelectedIndex = 0;
    }

    internal sealed record EndpointDraft
    {
        public string? OriginalEndpointId { get; set; }
        public double OriginalCanvasX { get; set; } = double.NaN;
        public double OriginalCanvasY { get; set; } = double.NaN;
        public string? OriginalVirtualSerial { get; set; }
        public string SelectorType { get; set; } = "NewVirtualCom";
        public SerialEndpointRole Role { get; set; } = SerialEndpointRole.Peer;
        public string PreferredCom { get; set; } = "COM#";
        public string ExistingVirtualPortId { get; set; } = string.Empty;
        public string PhysicalPort { get; set; } = string.Empty;
        public int BaudRate { get; set; } = 115200;
        public int DataBits { get; set; } = 8;
        public Parity Parity { get; set; } = Parity.None;
        public StopBits StopBits { get; set; } = StopBits.One;
        public Handshake Handshake { get; set; } = Handshake.None;
        public string Host { get; set; } = "127.0.0.1";
        public int Port { get; set; } = 9000;
        public int LocalPort { get; set; }
        public string FilePath { get; set; } = string.Empty;
        public FileReplayFormat FileFormat { get; set; } = FileReplayFormat.RawBytes;
        public bool LoopPlayback { get; set; } = true;
        public int BytesPerSecond { get; set; } = 480;
        public Nmea0183Config Nmea0183 { get; set; } = new();
        public Nmea2000Config Nmea2000 { get; set; } = new();
    }
}
