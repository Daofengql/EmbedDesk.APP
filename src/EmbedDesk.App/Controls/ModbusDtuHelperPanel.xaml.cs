using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Infrastructure.Diagnostics;

namespace EmbedDesk.App.Controls;

public partial class ModbusDtuHelperPanel : UserControl
{
    private static readonly Brush AccentFg = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4CC9B0"));
    private static readonly Brush DangerFg = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFB4A5"));
    private static readonly Brush MutedFg = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9AA5AF"));

    private readonly ModbusSlaveSimulator _slave = new();
    private readonly ObservableCollection<SlaveMemoryRow> _slaveRows = [];
    private IProtocolHelperHost? _host;
    private ModbusBuiltFrame? _lastBuilt;
    private CancellationTokenSource? _slaveReplyCts;
    private ushort _txCounter = 1;
    private ushort? _lastStartAddress;
    private bool _initialized;

    public ModbusDtuHelperPanel()
    {
        InitializeComponent();
        DtuTemplateBox.ItemsSource = DtuFrameHelper.BuiltinTemplates;
        DtuTemplateBox.SelectedIndex = 0;
        TransportBox.SelectedIndex = 0;
        SlaveTransportBox.SelectedIndex = 0;
        SlaveMemoryGrid.ItemsSource = _slaveRows;
        _initialized = true;

        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => AttachHost(DataContext as IProtocolHelperHost);
        Unloaded += (_, _) => DetachHost();
        UpdateFunctionVisibility();
        RebuildPreview();
        RefreshSlaveGrid();
        UpdateSlaveStatusVisuals();
    }

    internal ModbusSlaveSimulator SlaveSimulator => _slave;

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        AttachHost(e.NewValue as IProtocolHelperHost);
    }

    private void AttachHost(IProtocolHelperHost? host)
    {
        if (ReferenceEquals(_host, host)) return;
        DetachHost();
        _host = host;
        if (_host is not null)
        {
            _host.FrameReceived += OnHostFrameReceived;
            var netIdx = _host.IsNetworkDefault ? 1 : 0;
            TransportBox.SelectedIndex = netIdx;
            SlaveTransportBox.SelectedIndex = netIdx;
            RebuildPreview();
        }
    }

    private void DetachHost()
    {
        CancelPendingSlaveReplies();
        if (_host is not null)
        {
            _host.FrameReceived -= OnHostFrameReceived;
            _host = null;
        }
    }

    private void CancelPendingSlaveReplies()
    {
        var cts = Interlocked.Exchange(ref _slaveReplyCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private void RoleMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        var isSlave = SlaveModeRadio.IsChecked == true;
        MasterModePanel.Visibility = isSlave ? Visibility.Collapsed : Visibility.Visible;
        SlaveModePanel.Visibility = isSlave ? Visibility.Visible : Visibility.Collapsed;
        if (isSlave) RefreshSlaveGrid();
    }

    // ==================== Master Mode ====================

    private void Function_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) return;
        UpdateFunctionVisibility();
        RebuildPreview();
    }

    private void Field_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        RebuildPreview();
    }

    private void UpdateFunctionVisibility()
    {
        var fc = SelectedFunctionCode();
        var isRead = fc is ModbusFunctionCode.ReadCoils or ModbusFunctionCode.ReadDiscreteInputs
            or ModbusFunctionCode.ReadHoldingRegisters or ModbusFunctionCode.ReadInputRegisters;
        var isRegisterWrite = fc is ModbusFunctionCode.WriteSingleRegister or ModbusFunctionCode.WriteMultipleRegisters;

        QuantityPanel.Visibility = isRead ? Visibility.Visible : Visibility.Collapsed;
        QtyColumn.Width = isRead ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        WriteAreaPanel.Visibility = isRead ? Visibility.Collapsed : Visibility.Visible;
        DataTypePanel.Visibility = isRegisterWrite ? Visibility.Visible : Visibility.Collapsed;

        WriteValuesLabel.Text = fc switch
        {
            ModbusFunctionCode.WriteSingleCoil => "目标状态（ON / OFF / 1 / 0）",
            ModbusFunctionCode.WriteMultipleCoils => "线圈位序列（如 1,0,1,1）",
            ModbusFunctionCode.WriteSingleRegister => "寄存器数值（支持 0x 十六进制）",
            ModbusFunctionCode.WriteMultipleRegisters => "多个数值（逗号或空格分隔）",
            _ => "写入数值"
        };
    }

    private static ModbusTransportMode ParseTransport(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag?.ToString() switch
    {
        "Tcp" => ModbusTransportMode.Tcp,
        "Ascii" => ModbusTransportMode.Ascii,
        _ => ModbusTransportMode.Rtu
    };

    private ModbusFunctionCode SelectedFunctionCode() => (FunctionBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() switch
    {
        "01" => ModbusFunctionCode.ReadCoils,
        "02" => ModbusFunctionCode.ReadDiscreteInputs,
        "04" => ModbusFunctionCode.ReadInputRegisters,
        "05" => ModbusFunctionCode.WriteSingleCoil,
        "06" => ModbusFunctionCode.WriteSingleRegister,
        "0F" => ModbusFunctionCode.WriteMultipleCoils,
        "10" => ModbusFunctionCode.WriteMultipleRegisters,
        _ => ModbusFunctionCode.ReadHoldingRegisters
    };

    private ModbusRegisterDataType SelectedDataType() => (DataTypeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() switch
    {
        "Int16" => ModbusRegisterDataType.Int16,
        "Hex16" => ModbusRegisterDataType.Hex16,
        "UInt32Abcd" => ModbusRegisterDataType.UInt32Abcd,
        "UInt32Cdab" => ModbusRegisterDataType.UInt32Cdab,
        "Float32Abcd" => ModbusRegisterDataType.Float32Abcd,
        "Float32Cdab" => ModbusRegisterDataType.Float32Cdab,
        _ => ModbusRegisterDataType.UInt16
    };

    private ModbusRequestOptions BuildOptions(ushort txId)
    {
        if (!byte.TryParse(SlaveIdBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var slaveId))
            throw new FormatException("从站 ID 需为 0–255 整数。");
        var startAddr = ModbusFrameCodec.ParseUInt16Flexible(StartAddressBox.Text, "起始地址");
        ushort qty = 1;
        if (QuantityPanel.Visibility == Visibility.Visible)
            qty = ModbusFrameCodec.ParseUInt16Flexible(QuantityBox.Text, "读取数量");

        return new ModbusRequestOptions
        {
            Transport = ParseTransport(TransportBox),
            SlaveId = slaveId,
            FunctionCode = SelectedFunctionCode(),
            StartAddress = startAddr,
            Quantity = qty,
            WriteValuesText = WriteValuesBox.Text,
            RegisterDataType = SelectedDataType(),
            TransactionId = txId,
            WrapWithDtu = WrapDtuCheckBox.IsChecked == true,
            DtuPrefix = DtuPrefixBox.Text,
            DtuPrefixHex = DtuPrefixHexBox.IsChecked == true,
            DtuSuffix = DtuSuffixBox.Text,
            DtuSuffixHex = DtuSuffixHexBox.IsChecked == true
        };
    }

    private void RebuildPreview()
    {
        try
        {
            var opts = BuildOptions(_txCounter);
            _lastBuilt = ModbusFrameCodec.BuildRequest(opts);
            FrameSummaryText.Text = _lastBuilt.Summary;
            FrameSummaryText.Foreground = AccentFg;
            FramePreviewBox.Text = _lastBuilt.TextDisplay;
        }
        catch (Exception ex)
        {
            _lastBuilt = null;
            FrameSummaryText.Text = ex.Message;
            FrameSummaryText.Foreground = DangerFg;
            FramePreviewBox.Text = string.Empty;
        }
    }

    private async void DirectSend_Click(object sender, RoutedEventArgs e)
    {
        RebuildPreview();
        if (_lastBuilt is null || _host is null) return;
        try
        {
            var opts = BuildOptions(_txCounter);
            _lastStartAddress = opts.StartAddress;
            var frame = ModbusFrameCodec.BuildRequest(opts);
            await _host.DirectSendRawAsync(frame.Bytes, $"已发送 {frame.Summary}");
            if (opts.Transport == ModbusTransportMode.Tcp)
            {
                _txCounter = _txCounter == ushort.MaxValue ? (ushort)1 : (ushort)(_txCounter + 1);
                RebuildPreview();
            }
        }
        catch (Exception ex)
        {
            DecodeSummaryText.Text = $"发送失败：{ex.Message}";
            DecodeSummaryText.Foreground = DangerFg;
        }
    }

    private void FillSend_Click(object sender, RoutedEventArgs e)
    {
        RebuildPreview();
        if (_lastBuilt is null || _host is null) return;
        _lastStartAddress = ModbusFrameCodec.ParseUInt16Flexible(StartAddressBox.Text, "起始地址");
        _host.FillSendBuffer(_lastBuilt.TextDisplay, asHex: !_lastBuilt.IsAsciiWire, appendCrLf: false, clearChecksum: true);
    }

    private void EnqueueFrame_Click(object sender, RoutedEventArgs e)
    {
        RebuildPreview();
        if (_lastBuilt is null || _host is null) return;
        _host.FillSendBuffer(_lastBuilt.TextDisplay, asHex: !_lastBuilt.IsAsciiWire, appendCrLf: false, clearChecksum: true);
        _host.EnqueuePayload(_lastBuilt.TextDisplay);
        DecodeSummaryText.Text = $"已加入发送队列：{_lastBuilt.Summary}";
        DecodeSummaryText.Foreground = AccentFg;
    }

    private async void SendDtuTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (DtuTemplateBox.SelectedItem is not DtuQuickTemplate tpl || _host is null) return;
        try
        {
            var bytes = SendPayload.Encode(tpl.Payload, tpl.IsHex, tpl.AppendCrLf);
            await _host.DirectSendRawAsync(bytes, $"已发送 DTU：{tpl.Name}");
        }
        catch (Exception ex)
        {
            DecodeSummaryText.Text = $"发送失败：{ex.Message}";
            DecodeSummaryText.Foreground = DangerFg;
        }
    }

    private void FillDtuTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (DtuTemplateBox.SelectedItem is not DtuQuickTemplate tpl || _host is null) return;
        _host.FillSendBuffer(tpl.Payload, tpl.IsHex, tpl.AppendCrLf, clearChecksum: true);
    }

    private void EnqueueDtuTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (DtuTemplateBox.SelectedItem is not DtuQuickTemplate tpl || _host is null) return;
        _host.FillSendBuffer(tpl.Payload, tpl.IsHex, tpl.AppendCrLf, clearChecksum: true);
        _host.EnqueuePayload(tpl.Payload);
        DecodeSummaryText.Text = $"已加入队列：{tpl.Name}";
        DecodeSummaryText.Foreground = AccentFg;
    }

    private void ClearDecode_Click(object sender, RoutedEventArgs e)
    {
        DecodeSummaryText.Text = "等待下一帧 Modbus 响应...";
        DecodeSummaryText.Foreground = MutedFg;
        DecodeDetailBox.Text = string.Empty;
    }

    // ==================== Slave Simulator Mode ====================

    private ModbusRegisterArea SelectedSlaveArea() => (SlaveAreaBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() switch
    {
        "Input" => ModbusRegisterArea.InputRegisters,
        "Coils" => ModbusRegisterArea.Coils,
        "Discrete" => ModbusRegisterArea.DiscreteInputs,
        _ => ModbusRegisterArea.HoldingRegisters
    };

    private ModbusSlaveOptions BuildSlaveOptions(out int delayMs)
    {
        var listenText = SlaveListenIdBox.Text.Trim();
        if (!byte.TryParse(listenText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var slaveId))
            slaveId = 1;

        if (!int.TryParse(SlaveDelayBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out delayMs))
            delayMs = 0;
        delayMs = Math.Clamp(delayMs, 0, 5000);

        byte? forcedEx = null;
        var exTag = (SlaveExceptionBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        if (!string.IsNullOrEmpty(exTag) && byte.TryParse(exTag, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var exByte))
            forcedEx = exByte;

        return new ModbusSlaveOptions
        {
            Transport = ParseTransport(SlaveTransportBox),
            SlaveId = slaveId,
            RespondToAnySlaveId = slaveId == 0,
            ForcedExceptionCode = forcedEx,
            WrapWithDtu = SlaveUseDtuWrapCheckBox.IsChecked == true,
            DtuPrefix = DtuPrefixBox.Text,
            DtuPrefixHex = DtuPrefixHexBox.IsChecked == true,
            DtuSuffix = DtuSuffixBox.Text,
            DtuSuffixHex = DtuSuffixHexBox.IsChecked == true
        };
    }

    private void SlaveSetting_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        if (SlaveEnabledBox.IsChecked != true)
        {
            CancelPendingSlaveReplies();
            _slave.ClearRxBuffer();
        }
        UpdateSlaveStatusVisuals();
    }

    private void UpdateSlaveStatusVisuals()
    {
        var enabled = SlaveEnabledBox.IsChecked == true;
        SlaveStatusDot.Fill = enabled ? AccentFg : MutedFg;
        if (enabled)
        {
            var opts = BuildSlaveOptions(out _);
            var idLabel = opts.RespondToAnySlaveId ? "任意站号" : $"站号 {opts.SlaveId}";
            SlaveStatusText.Text = $"从机运行中（{opts.Transport.ToString().ToUpperInvariant()} · {idLabel}），等待主机请求...";
            SlaveStatusText.Foreground = AccentFg;
        }
        else
        {
            SlaveStatusText.Text = "勾选「启用从机自动应答」后，收到主机请求将自动更新内存并返回应答。";
            SlaveStatusText.Foreground = MutedFg;
        }
    }

    private void SlaveArea_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) return;
        RefreshSlaveGrid();
    }

    private void SlaveViewStart_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_initialized) return;
        RefreshSlaveGrid();
    }

    private void SlaveGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SlaveMemoryGrid.SelectedItem is not SlaveMemoryRow row) return;
        SlaveEditAddrBox.Text = row.Address.ToString(CultureInfo.InvariantCulture);
        SlaveEditValBox.Text = row.EditSeed;
    }

    private void RefreshSlaveGrid()
    {
        if (!_initialized) return;
        ushort startAddr = 0;
        try { startAddr = ModbusFrameCodec.ParseUInt16Flexible(SlaveViewStartBox.Text, "视图起始地址"); }
        catch { return; }

        var area = SelectedSlaveArea();
        _slaveRows.Clear();
        const int rowCount = 16;

        if (area is ModbusRegisterArea.Coils or ModbusRegisterArea.DiscreteInputs)
        {
            var bits = _slave.SnapshotBits(area, startAddr, rowCount);
            for (var i = 0; i < bits.Length; i++)
            {
                var addr = unchecked((ushort)(startAddr + i));
                var on = bits[i];
                _slaveRows.Add(new SlaveMemoryRow(
                    addr,
                    $"{addr} (0x{addr:X4})",
                    on ? "ON (1)" : "OFF (0)",
                    on ? "1" : "0",
                    on ? "1" : "0"));
            }
        }
        else
        {
            var regs = _slave.SnapshotRegisters(area, startAddr, rowCount);
            for (var i = 0; i < regs.Length; i++)
            {
                var addr = unchecked((ushort)(startAddr + i));
                var raw = regs[i];
                _slaveRows.Add(new SlaveMemoryRow(
                    addr,
                    $"{addr} (0x{addr:X4})",
                    $"0x{raw:X4}",
                    raw.ToString(CultureInfo.InvariantCulture),
                    raw.ToString(CultureInfo.InvariantCulture)));
            }
        }
    }

    private void SlaveSetValue_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var addr = ModbusFrameCodec.ParseUInt16Flexible(SlaveEditAddrBox.Text, "目标地址");
            var rawText = (SlaveEditValBox.Text ?? string.Empty).Trim();
            var area = SelectedSlaveArea();

            if (area is ModbusRegisterArea.Coils or ModbusRegisterArea.DiscreteInputs)
            {
                var upper = rawText.ToUpperInvariant();
                var bit = upper switch
                {
                    "1" or "ON" or "TRUE" => true,
                    "0" or "OFF" or "FALSE" or "" => false,
                    _ => throw new FormatException("线圈/离散状态支持 1/ON/true 或 0/OFF/false。")
                };
                if (area == ModbusRegisterArea.Coils) _slave.SetCoil(addr, bit);
                else _slave.SetDiscreteInput(addr, bit);
                SlaveStatusText.Text = $"已更新 [{addr}] = {(bit ? "ON" : "OFF")}";
                SlaveStatusText.Foreground = AccentFg;
            }
            else
            {
                ushort val;
                if (rawText.StartsWith('-'))
                {
                    if (!short.TryParse(rawText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s16))
                        throw new FormatException("有符号整数范围为 -32768 至 32767。");
                    val = unchecked((ushort)s16);
                }
                else
                {
                    val = ModbusFrameCodec.ParseUInt16Flexible(rawText, "寄存器数值");
                }
                if (area == ModbusRegisterArea.HoldingRegisters) _slave.SetHoldingRegister(addr, val);
                else _slave.SetInputRegister(addr, val);
                SlaveStatusText.Text = $"已更新 [{addr}] = {val} (0x{val:X4})";
                SlaveStatusText.Foreground = AccentFg;
            }

            RefreshSlaveGrid();
        }
        catch (Exception ex)
        {
            SlaveStatusText.Text = $"写入失败：{ex.Message}";
            SlaveStatusText.Foreground = DangerFg;
        }
    }

    private void SlaveFillDemo_Click(object sender, RoutedEventArgs e)
    {
        ushort startAddr = 0;
        try { startAddr = ModbusFrameCodec.ParseUInt16Flexible(SlaveViewStartBox.Text, "视图起始地址"); }
        catch { }
        _slave.PopulateDemoData(startAddr);
        RefreshSlaveGrid();
        SlaveStatusText.Text = $"已从地址 {startAddr} 填充测试数据（含 Float32=23.5 示例）";
        SlaveStatusText.Foreground = AccentFg;
    }

    private void SlaveResetAll_Click(object sender, RoutedEventArgs e)
    {
        _slave.ResetAll();
        _slave.ClearRxBuffer();
        RefreshSlaveGrid();
        SlaveStatusText.Text = "已清零全部分区存储区数据";
        SlaveStatusText.Foreground = MutedFg;
    }

    private void ClearSlaveLog_Click(object sender, RoutedEventArgs e)
    {
        SlaveLogBox.Text = string.Empty;
        UpdateSlaveStatusVisuals();
    }

    // ==================== Shared Incoming Frame Handling ====================

    private async void OnHostFrameReceived(object? sender, byte[] frame)
    {
        if (frame.Length == 0) return;

        // Priority 1: Slave auto-responder when enabled
        if (SlaveEnabledBox.IsChecked == true)
        {
            var slaveOpts = BuildSlaveOptions(out var delayMs);
            var processed = _slave.ProcessIncomingChunk(frame, slaveOpts);
            if (processed.Count > 0)
            {
                foreach (var res in processed)
                {
                    RefreshSlaveGrid();
                    if (!res.Matched)
                    {
                        SlaveStatusText.Text = res.Summary;
                        SlaveStatusText.Foreground = MutedFg;
                        SlaveLogBox.Text = res.DetailText;
                        continue;
                    }

                    SlaveStatusText.Text = res.Summary;
                    SlaveStatusText.Foreground = res.IsException ? DangerFg : AccentFg;
                    SlaveLogBox.Text = res.DetailText;

                    if (!res.IsBroadcastNoReply && res.ResponseBytes.Length > 0 && _host is not null)
                    {
                        if (delayMs > 0)
                        {
                            CancelPendingSlaveReplies();
                            var cts = new CancellationTokenSource();
                            _slaveReplyCts = cts;
                            try { await Task.Delay(delayMs, cts.Token); }
                            catch (OperationCanceledException) { return; }
                        }

                        if (_host is null || SlaveEnabledBox.IsChecked != true) return;
                        try
                        {
                            await _host.DirectSendRawAsync(res.ResponseBytes, $"从机自动应答：{res.Summary}");
                        }
                        catch (Exception ex)
                        {
                            SlaveStatusText.Text = $"自动应答发送失败：{ex.Message}";
                            SlaveStatusText.Foreground = DangerFg;
                        }
                    }
                }
                return;
            }
        }

        // Priority 2: Master response decoder
        if (AutoDecodeCheckBox.IsChecked != true || frame.Length < 4) return;
        var mode = ParseTransport(TransportBox);
        if (ModbusFrameCodec.TryParseResponse(frame, mode, _lastStartAddress, out var parsed))
        {
            DecodeSummaryText.Text = parsed.Summary;
            DecodeSummaryText.Foreground = parsed.IsException ? DangerFg : AccentFg;
            DecodeDetailBox.Text = parsed.DetailText;
        }
    }

    internal sealed record SlaveMemoryRow(ushort Address, string AddressText, string HexOrState, string DecimalText, string EditSeed);
}
