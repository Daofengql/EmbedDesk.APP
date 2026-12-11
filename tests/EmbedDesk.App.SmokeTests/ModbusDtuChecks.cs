using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using EmbedDesk.App.Controls;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Diagnostics;

namespace EmbedDesk.App.SmokeTests;

internal static class ModbusDtuChecks
{
    internal static async Task RunAsync(MainWindowViewModel mainVm)
    {
        // 1. Test SerialWorkspace Auto-CRC + Modbus/DTU tab + live Modbus RTU response decode
        var fakeChannel = new LoopbackModbusChannel();
        var serialSvc = new SingleChannelSerialService(fakeChannel);
        var tempDir = Path.Combine(Path.GetTempPath(), "EmbedDesk-ModbusSmoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            await using var vm = new MainWindowViewModel(
                new FakeTransportService(),
                serialSvc,
                new FakeBridgeService(),
                new FakeRemoteClient(),
                remoteSettingsDirectory: tempDir);
            await vm.ScanSerialPortsCommand.ExecuteAsync(null);
            var s = vm.AddSerialSession();
            s.SelectedSerialPort = s.SerialPorts.First();
            await s.OpenSelectedSerialCommand.ExecuteAsync(null);

            // Auto-CRC verification on manual Send
            s.SerialSendAsHex = true;
            s.ChecksumMode = PayloadChecksumMode.ModbusCrc16LoHi;
            s.SerialSendText = "01 03 00 00 00 02";
            Require(s.ChecksumPreview == "+ C4 0B", $"Serial Auto-CRC preview computes + C4 0B (got '{s.ChecksumPreview}')");
            await s.SendSelectedSerialCommand.ExecuteAsync(null);
            Require(fakeChannel.LastSent.SequenceEqual(new byte[] { 0x01, 0x03, 0x00, 0x00, 0x00, 0x02, 0xC4, 0x0B }),
                "Serial Send automatically appends Modbus CRC16 (Lo-Hi)");

            // Render SerialWorkspace with Modbus/DTU sidebar tab open & simulate slave response
            var workspace = new SerialWorkspace { DataContext = s };
            var hostWin = new Window
            {
                Title = "Serial Modbus/DTU Smoke",
                Width = 1200,
                Height = 760,
                Content = workspace,
                Background = (System.Windows.Media.Brush)Application.Current.FindResource("PanelBrush")
            };
            hostWin.Show();
            try
            {
                await Task.Delay(150);
                var modbusTab = (RadioButton)workspace.FindName("ModbusDtuToolTab");
                modbusTab.IsChecked = true;
                hostWin.UpdateLayout();
                await Task.Delay(100);

                var panel = (ModbusDtuHelperPanel)workspace.FindName("ModbusDtuPane");
                var transportBox = (ComboBox)panel.FindName("TransportBox");
                var slaveIdBox = (TextBox)panel.FindName("SlaveIdBox");
                var slaveEditValBox = (TextBox)panel.FindName("SlaveEditValBox");
                Require(transportBox.MinHeight == 28 && slaveIdBox.MinHeight == 28 && slaveEditValBox.MinHeight == 28,
                    "Modbus/DTU inputs and selectors use unified MinHeight=28 control sizing");

                var directSend = (Button)panel.FindName("DirectSendButton");
                directSend.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(150);

                // Verify loopback simulated Modbus slave reply decoded in UI
                var decodeSummary = ((TextBlock)panel.FindName("DecodeSummaryText")).Text;
                var decodeDetail = ((TextBox)panel.FindName("DecodeDetailBox")).Text;
                Require(decodeSummary.Contains("读保持寄存器成功", StringComparison.Ordinal) && decodeDetail.Contains("23.5", StringComparison.Ordinal),
                    $"Modbus RTU direct send + live slave response decoded in UI ({decodeSummary})");

                await FileWorkspaceChecks.CaptureAsync(hostWin, "embeddesk-serial-modbus-dtu.png");

                // Switch to Slave Simulator mode and verify memory table edits + auto-reply
                fakeChannel.EchoReadReply = false;
                var slaveRadio = (RadioButton)panel.FindName("SlaveModeRadio");
                var masterRadio = (RadioButton)panel.FindName("MasterModeRadio");
                var slavePanel = (StackPanel)panel.FindName("SlaveModePanel");
                var masterPanel = (StackPanel)panel.FindName("MasterModePanel");
                slaveRadio.IsChecked = true;
                hostWin.UpdateLayout();
                Require(slavePanel.Visibility == Visibility.Visible && masterPanel.Visibility == Visibility.Collapsed,
                    "Role switcher toggles between Master and Slave simulator panels");

                var slaveMemoryGrid = (DataGrid)panel.FindName("SlaveMemoryGrid");
                ((Button)panel.FindName("SlaveFillDemoButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                ((TextBox)panel.FindName("SlaveEditAddrBox")).Text = "2";
                slaveEditValBox.Text = "1234";
                ((Button)panel.FindName("SlaveSetValueButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Require(panel.SlaveSimulator.GetHoldingRegister(2) == 1234 && slaveMemoryGrid.Items.Count > 0,
                    "Modbus Slave memory grid updates and reflects inline value edits");

                ((CheckBox)panel.FindName("SlaveEnabledBox")).IsChecked = true;

                // Inject Master FC 03 request (read 3 holding registers from 0) -> Slave auto-replies
                var masterReadReq = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
                {
                    Transport = ModbusTransportMode.Rtu,
                    SlaveId = 1,
                    FunctionCode = ModbusFunctionCode.ReadHoldingRegisters,
                    StartAddress = 0,
                    Quantity = 3
                }).Bytes;
                fakeChannel.InjectRx(masterReadReq);
                await Task.Delay(150);
                Require(ModbusFrameCodec.TryParseResponse(fakeChannel.LastSent, ModbusTransportMode.Rtu, 0, out var slaveReadReply)
                        && !slaveReadReply.IsException
                        && slaveReadReply.Registers.Count == 3
                        && slaveReadReply.Registers[2].RawUInt16 == 1234,
                    "Modbus RTU Slave auto-replies with updated holding register values");

                // Inject Master FC 06 write request -> mutates Slave memory + echoes confirmation
                var masterWriteReq = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
                {
                    Transport = ModbusTransportMode.Rtu,
                    SlaveId = 1,
                    FunctionCode = ModbusFunctionCode.WriteSingleRegister,
                    StartAddress = 4,
                    WriteValuesText = "5678"
                }).Bytes;
                fakeChannel.InjectRx(masterWriteReq);
                await Task.Delay(150);
                var slaveStatus = ((TextBlock)panel.FindName("SlaveStatusText")).Text;
                var slaveLog = ((TextBox)panel.FindName("SlaveLogBox")).Text;
                Require(panel.SlaveSimulator.GetHoldingRegister(4) == 5678
                        && fakeChannel.LastSent.SequenceEqual(masterWriteReq)
                        && slaveStatus.Contains("写单寄存器", StringComparison.Ordinal)
                        && slaveLog.Contains("4x 保持寄存器", StringComparison.Ordinal),
                    "Modbus RTU Slave executes FC 06 write, echoes reply, and logs transaction");

                hostWin.UpdateLayout();
                await FileWorkspaceChecks.CaptureAsync(hostWin, "embeddesk-serial-modbus-slave.png");

                masterRadio.IsChecked = true;
                hostWin.UpdateLayout();
                Require(masterPanel.Visibility == Visibility.Visible, "Master view restores cleanly from Slave mode");
            }
            finally
            {
                hostWin.Close();
            }

            // 2. Test NetworkSessionViewModel Auto-CRC + NetworkWorkspace Modbus/DTU sidebar + TCP Slave auto-reply
            var netSession = new FakeModbusTcpTransportSession();
            var netVm = new NetworkSessionViewModel(netSession, (_, _, _) => { });
            netVm.SendAsHex = true;
            netVm.ChecksumMode = PayloadChecksumMode.ModbusCrc16LoHi;
            netVm.SendText = "01 03 00 00 00 02";
            Require(netVm.ChecksumPreview == "+ C4 0B", "Network Auto-CRC preview computes + C4 0B");

            var netView = new NetworkWorkspace(netVm);
            var netWin = new Window
            {
                Title = "Network Modbus/DTU Smoke",
                Width = 1120,
                Height = 720,
                Content = netView,
                Background = (System.Windows.Media.Brush)Application.Current.FindResource("PanelBrush")
            };
            netWin.Show();
            try
            {
                await Task.Delay(150);
                var netModbusTab = (RadioButton)netView.FindName("NetModbusDtuTab");
                netModbusTab.IsChecked = true;
                netWin.UpdateLayout();
                await Task.Delay(100);
                await FileWorkspaceChecks.CaptureAsync(netWin, "embeddesk-network-modbus-dtu.png");

                var netPanel = (ModbusDtuHelperPanel)netView.FindName("NetModbusDtuPane");
                ((RadioButton)netPanel.FindName("SlaveModeRadio")).IsChecked = true;
                ((ComboBox)netPanel.FindName("SlaveTransportBox")).SelectedIndex = 1; // TCP MBAP
                netPanel.SlaveSimulator.SetHoldingRegister(10, 4242);
                ((CheckBox)netPanel.FindName("SlaveEnabledBox")).IsChecked = true;

                var tcpReq = ModbusFrameCodec.BuildRequest(new ModbusRequestOptions
                {
                    Transport = ModbusTransportMode.Tcp,
                    SlaveId = 1,
                    FunctionCode = ModbusFunctionCode.ReadHoldingRegisters,
                    StartAddress = 10,
                    Quantity = 1,
                    TransactionId = 42
                }).Bytes;
                netSession.InjectRx(tcpReq);
                await Task.Delay(150);
                Require(ModbusFrameCodec.TryParseResponse(netSession.LastSent, ModbusTransportMode.Tcp, 10, out var tcpReply)
                        && !tcpReply.IsException
                        && tcpReply.Registers.Count == 1
                        && tcpReply.Registers[0].RawUInt16 == 4242,
                    "Network Modbus TCP Slave auto-replies with valid MBAP response");
            }
            finally
            {
                netWin.Close();
                await netVm.DisposeAsync();
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + message);
        Console.WriteLine("PASS " + message);
    }

    private sealed class SingleChannelSerialService(LoopbackModbusChannel ch) : ISerialPortService
    {
        public Task<IReadOnlyList<SerialPortDescriptor>> ScanAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SerialPortDescriptor>>([new("COM9", "COM9", "Modbus RTU Slave (模拟)", "EmbedDesk")]);
        public ISerialPortChannel CreateChannel(SerialPortSettings settings) => ch;
    }

    private sealed class LoopbackModbusChannel : ISerialPortChannel
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public SerialPortSettings Settings { get; } = new() { PortName = "COM9" };
        public bool IsOpen { get; private set; }
        public bool EchoReadReply { get; set; } = true;
        public byte[] LastSent { get; private set; } = [];
        public event EventHandler<ReadOnlyMemory<byte>>? DataReceived;

        public Task OpenAsync(CancellationToken cancellationToken = default) { IsOpen = true; return Task.CompletedTask; }
        public Task CloseAsync(CancellationToken cancellationToken = default) { IsOpen = false; return Task.CompletedTask; }
        public void InjectRx(byte[] data) => DataReceived?.Invoke(this, data);
        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            LastSent = data.ToArray();
            // Simulate Modbus RTU slave replying with 2 registers representing Float32 ABCD = 23.5f (0x41BC, 0x0000)
            if (EchoReadReply && LastSent.Length >= 8 && LastSent[1] == 0x03)
            {
                var reply = PayloadChecksumCodec.AppendChecksum([LastSent[0], 0x03, 0x04, 0x41, 0xBC, 0x00, 0x00], PayloadChecksumMode.ModbusCrc16LoHi);
                DataReceived?.Invoke(this, reply);
            }
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() { IsOpen = false; return ValueTask.CompletedTask; }
    }

    private sealed class FakeBridgeService : ISerialBridgeService
    {
        public Task<string> StartAsync(SerialBridgeProfile profile, CancellationToken cancellationToken = default) => Task.FromResult("b1");
        public Task StopAsync(string bridgeId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeRemoteClient : IRemoteSerialClient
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

    private sealed class FakeTransportService : ITransportService
    {
        public ITransportSession CreateSession(TransportOptions options) => new FakeModbusTcpTransportSession();
    }

    private sealed class FakeModbusTcpTransportSession : ITransportSession
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public TransportOptions Options { get; } = new() { Protocol = TransportProtocol.Tcp, Mode = TransportMode.Client, RemoteHost = "127.0.0.1", RemotePort = 502 };
        public TransportSessionState State => TransportSessionState.Connected;
        public string? BoundLocalEndpoint => "127.0.0.1:51000";
        public byte[] LastSent { get; private set; } = [];
        public event EventHandler<TransportMessage>? MessageReceived;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void InjectRx(byte[] payload) =>
            MessageReceived?.Invoke(this, new TransportMessage(DateTimeOffset.Now, Id, TransportEventKind.Received, State, "127.0.0.1:502", payload, null, null));
        public Task SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            LastSent = payload.ToArray();
            MessageReceived?.Invoke(this, new TransportMessage(DateTimeOffset.Now, Id, TransportEventKind.Sent, State, "127.0.0.1:502", payload, null, null));
            return Task.CompletedTask;
        }
        public Task SendToAsync(ReadOnlyMemory<byte> payload, string remoteEndPoint, CancellationToken cancellationToken = default) => SendAsync(payload, cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
