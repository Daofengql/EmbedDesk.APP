using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using EmbedDesk.App.Controls;
using EmbedDesk.App.Services;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Diagnostics;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Diagnostics;
using EmbedDesk.Infrastructure.Networking;
using EmbedDesk.Infrastructure.Serial;

namespace EmbedDesk.App.SmokeTests;

internal static class BluetoothChecks
{
    internal static async Task RunAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "EmbedDesk-BluetoothSmoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var fakeBt = new FakeBluetoothService();

            // 1. Test DebugSessionDialog creation, Workspace integration & Persistence for Ble + BluetoothSpp
            await using (var vm = CreateVm(fakeBt, tempDir))
            {
                var workspace = new DebugAssistantWorkspace { DataContext = vm };
                var win = new Window
                {
                    Title = "Debug Assistant Bluetooth Smoke",
                    Width = 1220,
                    Height = 780,
                    Content = workspace,
                    Background = (Brush)Application.Current.FindResource("PanelBrush")
                };
                win.Show();
                try
                {
                    await Task.Delay(120);

                    // Open picker modal and verify both Bluetooth options exist alongside Serial/Network
                    var newBtn = (Button)workspace.FindName("EmptyNewSessionButton");
                    newBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(100);
                    var dialog = workspace.SessionDialog ?? throw new InvalidOperationException("DebugSessionDialog did not open");
                    var bleBtn = (Button)dialog.FindName("BleTypeButton");
                    var sppBtn = (Button)dialog.FindName("BluetoothSppTypeButton");
                    Require(bleBtn.IsVisible && sppBtn.IsVisible, "DebugSessionDialog exposes both BLE and Classic SPP session options");
                    await FileWorkspaceChecks.CaptureAsync(win, "embeddesk-debug-picker-bluetooth.png");

                    // Create BLE session via dialog
                    bleBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(80);
                    ((TextBox)dialog.FindName("BtAddressBox")).Text = "D8:85:AC:DE:9F:80";
                    ((Button)dialog.FindName("ApplyButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(150);

                    Require(workspace.Tabs.Count == 1 && workspace.Tabs[0].Owner is BleDebugView,
                        "BLE session opens as a top-level Debug Assistant tab");

                    var bleView = (BleDebugView)workspace.Tabs[0].Owner;
                    var scanToggle = (Button)bleView.FindName("ScanToggleButton");
                    scanToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(100);

                    // Inject fake BLE advertisements including Espressif NUS + MiBeacon
                    fakeBt.Scanner.EmitAdvertisement(new BleAdvertisementFrame
                    {
                        BluetoothAddress = 0xD885ACDE9F80UL,
                        AddressFormatted = "D8:85:AC:DE:9F:80",
                        AddressType = BleAddressType.Random,
                        DeviceName = "ESP32-Modbus-BLE",
                        Rssi = -52,
                        IsConnectable = true,
                        ServiceUuids = [BluetoothUuidCatalog.NordicUartServiceUuid],
                        ManufacturerCompanyId = 0x02E5,
                        ManufacturerCompanyName = "Espressif Systems (乐鑫)",
                        ManufacturerPayload = [0x01, 0x02, 0xAA],
                        RawPayload = BleAdStructureParser.BuildAdvertisementPreviewBytes(new BlePeripheralConfig
                        {
                            LocalName = "ESP32-Modbus-BLE",
                            ServiceUuid = BluetoothUuidCatalog.FromShortUuid(0xFFE0),
                            ManufacturerCompanyId = 0x02E5,
                            ManufacturerHex = "01 02 AA"
                        }),
                        Structures =
                        [
                            BleAdStructureParser.DescribeSection(0x01, [0x06]),
                            BleAdStructureParser.DescribeSection(0x09, "ESP32-Modbus-BLE"u8.ToArray()),
                            BleAdStructureParser.DescribeSection(0xFF, [0xE5, 0x02, 0x01, 0x02, 0xAA])
                        ]
                    });
                    fakeBt.Scanner.EmitAdvertisement(new BleAdvertisementFrame
                    {
                        BluetoothAddress = 0xA4C138112233UL,
                        AddressFormatted = "A4:C1:38:11:22:33",
                        DeviceName = "MJ_HT_V1",
                        Rssi = -71,
                        IsConnectable = false,
                        ManufacturerCompanyId = 0x038F,
                        ManufacturerCompanyName = "Xiaomi (小米)"
                    });

                    // Wait for batched 200ms UI flush
                    await Task.Delay(350);
                    var scannedGrid = (DataGrid)bleView.FindName("ScannedDevicesGrid");
                    Require(scannedGrid.Items.Count == 2, $"BLE scanner radar displays 2 discovered devices (got {scannedGrid.Items.Count})");
                    scannedGrid.SelectedIndex = 0;
                    await Task.Delay(80);

                    var adText = ((TextBox)bleView.FindName("AdDetailBox")).Text;
                    Require(adText.Contains("ESP32-Modbus-BLE", StringComparison.Ordinal) && adText.Contains("Espressif", StringComparison.Ordinal),
                        "BLE AD structure inspector decodes device name and manufacturer payload");

                    // Connect to selected BLE device & verify GATT tree + Read/Write/Notify
                    ((Button)bleView.FindName("ConnectSelectedButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(200);
                    var gattTree = (TreeView)bleView.FindName("GattServicesTree");
                    var mtuText = ((TextBlock)bleView.FindName("MtuText")).Text;
                    Require(gattTree.Items.Count == 2 && mtuText.Contains("29", StringComparison.Ordinal),
                        $"BLE GATT browser discovers 2 services and updates negotiated MTU ({mtuText})");

                    // Select Battery Level characteristic & Read
                    var batteryServiceNode = (TreeViewItem)gattTree.Items[0];
                    var batteryCharNode = (TreeViewItem)batteryServiceNode.Items[0];
                    batteryCharNode.IsSelected = true;
                    await Task.Delay(60);
                    ((Button)bleView.FindName("ReadCharButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(100);
                    var charVal = ((TextBox)bleView.FindName("CharValueBox")).Text;
                    Require(charVal == "5F", $"BLE GATT Read retrieves battery level byte 0x5F (got '{charVal}')");

                    await FileWorkspaceChecks.CaptureAsync(win, "embeddesk-ble-gatt.png");

                    // Switch to BLE UART Passthrough mode -> verify MTU chunking (MTU=29 -> max 26B chunk)
                    ((RadioButton)bleView.FindName("UartStreamModeRadio")).IsChecked = true;
                    win.UpdateLayout();
                    await Task.Delay(120);

                    var payload60 = Encoding.ASCII.GetBytes(new string('M', 60));
                    await bleView.UartStreamConsole.DirectSendRawAsync(payload60, "MTU 分片发送");
                    Require(fakeBt.LastClient is not null
                            && fakeBt.LastClient.WrittenChunks.Count == 3
                            && fakeBt.LastClient.WrittenChunks[0].Length == 26
                            && fakeBt.LastClient.WrittenChunks[1].Length == 26
                            && fakeBt.LastClient.WrittenChunks[2].Length == 8,
                        "BLE UART stream automatically chunks 60-byte payload by negotiated ATT MTU-3 (26+26+8)");

                    // Verify Modbus Master over BLE UART inside the right sidebar
                    var bleModbusTab = (RadioButton)bleView.UartStreamConsole.FindName("ModbusDtuTab");
                    bleModbusTab.IsChecked = true;
                    win.UpdateLayout();
                    await Task.Delay(80);
                    var modbusPanel = bleView.UartStreamConsole.ModbusPanel;
                    ((Button)modbusPanel.FindName("DirectSendButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(100);

                    var modbusReply = PayloadChecksumCodec.AppendChecksum([0x01, 0x03, 0x04, 0x41, 0xBC, 0x00, 0x00], PayloadChecksumMode.ModbusCrc16LoHi);
                    fakeBt.LastClient!.EmitNotification(BluetoothUuidCatalog.NordicUartServiceUuid, BluetoothUuidCatalog.NordicUartTxCharUuid, modbusReply);
                    await Task.Delay(120);
                    var decodeSummary = ((TextBlock)modbusPanel.FindName("DecodeSummaryText")).Text;
                    Require(decodeSummary.Contains("读保持寄存器成功", StringComparison.Ordinal),
                        $"Modbus Master decodes RTU reply received over BLE NUS Notify ({decodeSummary})");

                    await FileWorkspaceChecks.CaptureAsync(win, "embeddesk-ble-uart.png");

                    // Switch to BLE Peripheral mode & verify GATT Server + echo + unsupported hardware guard
                    ((RadioButton)bleView.FindName("PeripheralModeRadio")).IsChecked = true;
                    win.UpdateLayout();
                    await Task.Delay(100);
                    var adPreview = ((TextBlock)bleView.FindName("PeripheralAdPreviewText")).Text;
                    Require(adPreview.Contains("B · ", StringComparison.Ordinal), "BLE Peripheral mode previews encoded AD TLV bytes");

                    ((Button)bleView.FindName("StartPeripheralButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(120);
                    Require(fakeBt.LastPeripheral?.IsRunning == true, "BLE Peripheral server starts advertising local GATT service");

                    fakeBt.LastPeripheral!.EmitWrite(BluetoothUuidCatalog.NordicUartRxCharUuid, "PING-BT"u8.ToArray(), responseNeeded: true, "Phone-Test");
                    await Task.Delay(120);
                    var periphLog = ((TextBox)bleView.FindName("PeripheralLogBox")).Text;
                    Require(periphLog.Contains("PING-BT", StringComparison.Ordinal)
                            && fakeBt.LastPeripheral.LastNotified.SequenceEqual("PING-BT"u8.ToArray()),
                        "BLE Peripheral logs incoming GATT write and auto-echoes via Notify");

                    await FileWorkspaceChecks.CaptureAsync(win, "embeddesk-ble-peripheral.png");

                    // Create Classic Bluetooth SPP tab via Dialog & test RFCOMM + Mapped COM + Auto-CRC + Server
                    ((Button)workspace.FindName("NewSessionButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(80);
                    var dialog2 = workspace.SessionDialog ?? throw new InvalidOperationException("Second dialog did not open");
                    ((Button)dialog2.FindName("BluetoothSppTypeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(60);
                    ((Button)dialog2.FindName("ApplyButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(180);

                    Require(workspace.Tabs.Count == 2 && workspace.Tabs[1].Owner is BluetoothSppView,
                        "Classic Bluetooth SPP session opens cleanly alongside BLE tab");

                    var sppView = (BluetoothSppView)workspace.Tabs[1].Owner;
                    ((Button)sppView.FindName("ScanClassicButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(120);
                    var mappedHint = ((TextBlock)sppView.FindName("MappedComHintText")).Text;
                    Require(mappedHint.Contains("COM9", StringComparison.Ordinal),
                        $"Classic SPP displays OS-mapped COM port hint ({mappedHint})");

                    sppView.ClientConnect_Click(sppView, new RoutedEventArgs());
                    await Task.Delay(120);
                    Require(fakeBt.LastRfcommClient?.IsConnected == true, "Classic SPP RFCOMM client connects cleanly");

                    var sppConsole = sppView.StreamConsole;
                    ((CheckBox)sppConsole.FindName("SendHexBox")).IsChecked = true;
                    ((ComboBox)sppConsole.FindName("ChecksumBox")).SelectedItem = PayloadChecksumMode.ModbusCrc16LoHi;
                    ((TextBox)sppConsole.FindName("SendTextBox")).Text = "01 03 00 00 00 02";
                    await Task.Delay(50);
                    ((Button)sppConsole.FindName("SendButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(100);

                    Require(fakeBt.LastRfcommClient!.LastSent.SequenceEqual(new byte[] { 0x01, 0x03, 0x00, 0x00, 0x00, 0x02, 0xC4, 0x0B }),
                        "Classic SPP stream console appends Modbus CRC16 automatically on send");

                    fakeBt.LastRfcommClient.EmitRx("SPP-ACK\r\n"u8.ToArray());
                    await Task.Delay(120);
                    Require(sppConsole.TrafficBuffer.ReceivedBytes == 9, "Classic SPP receives incoming RFCOMM bytes accurately");

                    await FileWorkspaceChecks.CaptureAsync(win, "embeddesk-bluetooth-spp.png");

                    // Test unsupported Peripheral capability guard explicitly
                    var noPeriphBt = new FakeBluetoothService(peripheralSupported: false);
                    var noPeriphView = new BleDebugView(noPeriphBt);
                    var guardWin = new Window { Width = 800, Height = 600, Content = noPeriphView };
                    guardWin.Show();
                    await Task.Delay(150);
                    Require(!((Button)noPeriphView.FindName("StartPeripheralButton")).IsEnabled
                            && ((TextBlock)noPeriphView.FindName("PeripheralSupportText")).Text.Contains("不支持", StringComparison.Ordinal),
                        "BLE Peripheral start button disables gracefully with warning when adapter lacks Peripheral Role");
                    await noPeriphView.ShutdownAsync();
                    guardWin.Close();
                }
                finally
                {
                    await workspace.ShutdownAsync();
                    win.Close();
                }
            }

            // 2. Verify Workspace Persistence restores both BLE & Classic SPP sessions (disarmed/stopped)
            await using (var vm2 = CreateVm(fakeBt, tempDir))
            {
                var workspace2 = new DebugAssistantWorkspace { DataContext = vm2 };
                var win2 = new Window { Width = 1000, Height = 700, Content = workspace2 };
                win2.Show();
                try
                {
                    await Task.Delay(150);
                    Require(workspace2.Tabs.Count == 2
                            && workspace2.Tabs[0].Owner is BleDebugView
                            && workspace2.Tabs[1].Owner is BluetoothSppView
                            && !workspace2.HasActiveWork,
                        "Workspace persistence restores both BLE and Classic SPP tabs in stopped idle state");
                }
                finally
                {
                    await workspace2.ShutdownAsync();
                    win2.Close();
                }
            }

            // 3. Real Windows Host Bluetooth Adapter Check (runs actual WinRT calls against this PC's Intel adapter)
            var realBt = new WindowsBluetoothService();
            var realCaps = await realBt.GetCapabilitiesAsync();
            Console.WriteLine($"REAL_BT has={realCaps.HasAdapter} on={realCaps.IsRadioOn} name='{realCaps.AdapterName}' central={realCaps.IsCentralRoleSupported} periph={realCaps.IsPeripheralRoleSupported} le={realCaps.IsLowEnergySupported} classic={realCaps.IsClassicSupported}");
            Require(!string.IsNullOrWhiteSpace(realCaps.StatusMessage), "Real Windows Bluetooth adapter capability probe returned diagnostic status");
            if (realCaps.HasAdapter && realCaps.IsRadioOn && realCaps.IsLowEnergySupported)
            {
                await using var realScanner = realBt.CreateBleScanner();
                var realCount = 0;
                realScanner.AdvertisementReceived += (_, _) => Interlocked.Increment(ref realCount);
                await realScanner.StartAsync();
                await Task.Delay(800);
                await realScanner.StopAsync();
                Console.WriteLine($"PASS Real Windows BLE scanner started & stopped cleanly (observed {realCount} live beacons in 800ms)");

                var paired = await realBt.DiscoverClassicDevicesAsync(includeUnpaired: false);
                Console.WriteLine($"PASS Real Windows Classic Bluetooth query returned {paired.Count} paired device(s)");

                await using var realSppServer = await realBt.StartRfcommServerAsync(
                    BluetoothUuidCatalog.SerialPortProfileUuid, "EmbedDesk Smoke SPP");
                Require(realSppServer.IsListening, "Real Windows RFCOMM 0x1101 SPP listener started and advertised cleanly");
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static MainWindowViewModel CreateVm(IBluetoothService bt, string tempDir) =>
        new(
            new FakeTransportService(),
            new FakeSerialService(),
            new FakeBridgeService(),
            new FakeRemoteClient(),
            remoteSettingsDirectory: tempDir,
            bluetoothService: bt);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + message);
        Console.WriteLine("PASS " + message);
    }

    private sealed class FakeBluetoothService(bool peripheralSupported = true) : IBluetoothService
    {
        public FakeBleScanner Scanner { get; } = new();
        public FakeBleClientSession? LastClient { get; private set; }
        public FakeBlePeripheralServer? LastPeripheral { get; private set; }
        public FakeRfcommStreamSession? LastRfcommClient { get; private set; }

        public Task<BluetoothAdapterCapabilities> GetCapabilitiesAsync(CancellationToken ct = default) =>
            Task.FromResult(new BluetoothAdapterCapabilities
            {
                HasAdapter = true,
                IsRadioOn = true,
                AdapterName = "Fake Intel Wireless BT",
                RawAddress = 0x7015FB85CF54UL,
                BluetoothAddressFormatted = "70:15:FB:85:CF:54",
                IsLowEnergySupported = true,
                IsClassicSupported = true,
                IsCentralRoleSupported = true,
                IsPeripheralRoleSupported = peripheralSupported,
                IsAdvertisingSupported = peripheralSupported,
                MaxAdvertisementDataLength = 31,
                StatusMessage = peripheralSupported
                    ? "Fake Intel Wireless BT · 已开启 · 支持主机 + 从机广播"
                    : "Fake Legacy BT · 已开启 · 不支持 BLE Peripheral"
            });

        public Task<bool> SetRadioPowerAsync(bool turnOn, CancellationToken ct = default) => Task.FromResult(true);
        public IBleAdvertisementScanner CreateBleScanner() => Scanner;

        public Task<IReadOnlyList<BluetoothPairedDeviceInfo>> DiscoverClassicDevicesAsync(bool includeUnpaired = true, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<BluetoothPairedDeviceInfo>>(
            [
                new BluetoothPairedDeviceInfo
                {
                    DeviceId = "bt-1",
                    Name = "ESP32-SPP",
                    RawAddress = 0xAABBCCDDEE01UL,
                    AddressFormatted = "AA:BB:CC:DD:EE:01",
                    Kind = BluetoothDeviceKind.Classic,
                    IsPaired = true,
                    IsConnected = false,
                    ServiceSummaries = ["SPP 串口 (1101)"],
                    MappedComPorts = [new BluetoothMappedComPort("COM9", "传出 SPP", "Standard Serial over Bluetooth link (COM9)")]
                }
            ]);

        public Task<bool> TryPairDeviceAsync(string deviceId, ulong? bluetoothAddress = null, CancellationToken ct = default) => Task.FromResult(true);

        public Task<IBleClientSession> ConnectBleAsync(ulong bluetoothAddress, CancellationToken ct = default)
        {
            LastClient = new FakeBleClientSession(bluetoothAddress);
            return Task.FromResult<IBleClientSession>(LastClient);
        }

        public Task<IBlePeripheralServer> CreateBlePeripheralAsync(BlePeripheralConfig config, CancellationToken ct = default)
        {
            if (!peripheralSupported) throw new NotSupportedException("Adapter does not support Peripheral");
            LastPeripheral = new FakeBlePeripheralServer(config);
            return Task.FromResult<IBlePeripheralServer>(LastPeripheral);
        }

        public Task<IRfcommStreamSession> ConnectRfcommAsync(ulong bluetoothAddress, Guid? serviceUuid = null, string? deviceId = null, CancellationToken ct = default)
        {
            LastRfcommClient = new FakeRfcommStreamSession(bluetoothAddress);
            return Task.FromResult<IRfcommStreamSession>(LastRfcommClient);
        }

        public Task<IRfcommServerSession> StartRfcommServerAsync(Guid serviceUuid, string serviceName, CancellationToken ct = default) =>
            Task.FromResult<IRfcommServerSession>(new FakeRfcommServerSession(serviceUuid, serviceName));
    }

    private sealed class FakeBleScanner : IBleAdvertisementScanner
    {
        public bool IsScanning { get; private set; }
        public event EventHandler<BleAdvertisementFrame>? AdvertisementReceived;
        public event EventHandler<string?>? Stopped;

        public Task StartAsync(CancellationToken ct = default) { IsScanning = true; return Task.CompletedTask; }
        public Task StopAsync() { IsScanning = false; Stopped?.Invoke(this, null); return Task.CompletedTask; }
        public void EmitAdvertisement(BleAdvertisementFrame frame) => AdvertisementReceived?.Invoke(this, frame);
        public ValueTask DisposeAsync() { IsScanning = false; return ValueTask.CompletedTask; }
    }

    private sealed class FakeBleClientSession(ulong mac) : IBleClientSession
    {
        public bool IsConnected { get; private set; } = true;
        public ulong BluetoothAddress { get; } = mac;
        public string DeviceName => "ESP32-Modbus-BLE";
        public int Mtu => 29;
        public List<byte[]> WrittenChunks { get; } = [];
        public event EventHandler<int>? MtuChanged { add { } remove { } }
        public event EventHandler<bool>? ConnectionChanged;
        public event EventHandler<BleCharacteristicNotification>? CharacteristicValueChanged;

        public Task<IReadOnlyList<BleGattServiceInfo>> DiscoverServicesAsync(bool uncached = true, CancellationToken ct = default)
        {
            var battSvc = BluetoothUuidCatalog.FromShortUuid(0x180F);
            var battChar = BluetoothUuidCatalog.FromShortUuid(0x2A19);
            return Task.FromResult<IReadOnlyList<BleGattServiceInfo>>(
            [
                new BleGattServiceInfo
                {
                    Uuid = battSvc,
                    Name = BluetoothUuidCatalog.DescribeService(battSvc),
                    Characteristics =
                    [
                        new BleGattCharacteristicInfo { Uuid = battChar, Name = "Battery Level", Properties = BleGattProperties.Read | BleGattProperties.Notify }
                    ]
                },
                new BleGattServiceInfo
                {
                    Uuid = BluetoothUuidCatalog.NordicUartServiceUuid,
                    Name = BluetoothUuidCatalog.DescribeService(BluetoothUuidCatalog.NordicUartServiceUuid),
                    Characteristics =
                    [
                        new BleGattCharacteristicInfo { Uuid = BluetoothUuidCatalog.NordicUartRxCharUuid, Name = "NUS RX", Properties = BleGattProperties.Write | BleGattProperties.WriteWithoutResponse },
                        new BleGattCharacteristicInfo { Uuid = BluetoothUuidCatalog.NordicUartTxCharUuid, Name = "NUS TX", Properties = BleGattProperties.Notify | BleGattProperties.Read }
                    ]
                }
            ]);
        }

        public Task<byte[]> ReadCharacteristicAsync(Guid s, Guid c, bool uncached = true, CancellationToken ct = default)
            => Task.FromResult(new byte[] { 0x5F });

        public Task WriteCharacteristicAsync(Guid s, Guid c, ReadOnlyMemory<byte> data, bool withoutResponse = false, CancellationToken ct = default)
        {
            WrittenChunks.Add(data.ToArray());
            return Task.CompletedTask;
        }

        public Task SetNotifyAsync(Guid s, Guid c, bool enable, bool preferIndicate = false, CancellationToken ct = default) => Task.CompletedTask;
        public void EmitNotification(Guid svc, Guid chr, byte[] val) => CharacteristicValueChanged?.Invoke(this, new BleCharacteristicNotification(svc, chr, val));

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            ConnectionChanged?.Invoke(this, false);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeBlePeripheralServer(BlePeripheralConfig cfg) : IBlePeripheralServer
    {
        public bool IsRunning { get; private set; }
        public int SubscribedClientCount { get; private set; } = 1;
        public string StatusMessage => $"已开启 BLE 从机广播 · {cfg.LocalName}";
        public byte[] LastNotified { get; private set; } = [];
        public event EventHandler<BlePeripheralWriteRequest>? WriteReceived;
        public event EventHandler<BlePeripheralSubscription>? SubscriptionChanged;
        public event EventHandler<string>? LogMessage;

        public Task StartAsync(CancellationToken ct = default)
        {
            IsRunning = true;
            SubscriptionChanged?.Invoke(this, new BlePeripheralSubscription(BluetoothUuidCatalog.NordicUartTxCharUuid, 1));
            LogMessage?.Invoke(this, StatusMessage);
            return Task.CompletedTask;
        }
        public Task StopAsync() { IsRunning = false; return Task.CompletedTask; }
        public Task UpdateCharacteristicValueAsync(Guid c, byte[] value, bool notify = true, CancellationToken ct = default)
        {
            LastNotified = value.ToArray();
            return Task.CompletedTask;
        }
        public void EmitWrite(Guid chr, byte[] value, bool responseNeeded, string peer)
            => WriteReceived?.Invoke(this, new BlePeripheralWriteRequest(chr, value, responseNeeded, peer));
        public ValueTask DisposeAsync() { IsRunning = false; return ValueTask.CompletedTask; }
    }

    private sealed class FakeRfcommStreamSession(ulong mac) : IRfcommStreamSession
    {
        public bool IsConnected { get; private set; } = true;
        public string PeerName => "ESP32-SPP";
        public string PeerAddress => BluetoothAddressFormatter.Format(mac);
        public string ServiceName => "SPP (0x1101)";
        public byte[] LastSent { get; private set; } = [];
        public event EventHandler<ReadOnlyMemory<byte>>? DataReceived;
        public event EventHandler<string?>? Disconnected { add { } remove { } }

        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default) { LastSent = data.ToArray(); return Task.CompletedTask; }
        public void EmitRx(byte[] data) => DataReceived?.Invoke(this, data);
        public ValueTask DisposeAsync() { IsConnected = false; return ValueTask.CompletedTask; }
    }

    private sealed class FakeRfcommServerSession(Guid svcUuid, string svcName) : IRfcommServerSession
    {
        public bool IsListening => true;
        public bool HasClient => false;
        public Guid ServiceUuid => svcUuid;
        public string ServiceName => svcName;
        public string ConnectedPeerLabel => string.Empty;
        public event EventHandler<string>? ClientConnected { add { } remove { } }
        public event EventHandler<string?>? ClientDisconnected { add { } remove { } }
        public event EventHandler<ReadOnlyMemory<byte>>? DataReceived { add { } remove { } }
        public event EventHandler<string>? StatusMessage { add { } remove { } }
        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeSerialService : ISerialPortService
    {
        public Task<IReadOnlyList<SerialPortDescriptor>> ScanAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SerialPortDescriptor>>([]);
        public ISerialPortChannel CreateChannel(SerialPortSettings settings) => throw new NotSupportedException();
    }
    private sealed class FakeBridgeService : ISerialBridgeService
    {
        public Task<string> StartAsync(SerialBridgeProfile p, CancellationToken ct = default) => Task.FromResult("b");
        public Task StopAsync(string id, CancellationToken ct = default) => Task.CompletedTask;
    }
    private sealed class FakeRemoteClient : IRemoteSerialClient
    {
        public bool IsConnected => false;
        public string Endpoint => string.Empty;
        public IReadOnlyList<RemoteSerialPort> Ports => [];
        public event EventHandler? PortsChanged { add { } remove { } }
        public event EventHandler? ConnectionChanged { add { } remove { } }
        public Task ConnectAsync(string h, int p, CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync() => Task.CompletedTask;
        public ISerialPortChannel CreateChannel(string n, SerialPortSettings s) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class FakeTransportService : ITransportService
    {
        public ITransportSession CreateSession(TransportOptions o) => throw new NotSupportedException();
    }
}
