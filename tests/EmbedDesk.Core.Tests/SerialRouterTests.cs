using System.Buffers.Binary;
using System.IO.Ports;
using System.Net;
using System.Net.Sockets;
using System.Text;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Serial;
using EmbedDesk.Infrastructure.SerialRouting;
using Xunit;

namespace EmbedDesk.Core.Tests;

public sealed class SerialRouterTests
{
    [Fact]
    public void UsbIpVhciInterop_BuildsExactBinaryBuffersAndParsesImportedDevices()
    {
        Assert.Equal(0x0022E000u, WindowsUsbIpVhciTransport.IoctlPluginHardware);
        Assert.Equal(0x0022E004u, WindowsUsbIpVhciTransport.IoctlPlugoutHardware);
        Assert.Equal(0x0022E008u, WindowsUsbIpVhciTransport.IoctlGetImportedDevices);
        Assert.Equal(0x0022E018u, WindowsUsbIpVhciTransport.IoctlPluginHardwareOnce);

        // v.0.9.8.1 layout (1124 B, serial@1104, wsk_events@1120)
        var attach0981 = WindowsUsbIpVhciTransport.BuildPluginHardwareBuffer("127.0.0.1", "45123", "1-1", "EDTEST000001", wskEvents: false, WindowsUsbIpVhciTransport.VhciAbiLayout.V0981);
        Assert.Equal(1124, attach0981.Length);
        Assert.Equal(1124u, BinaryPrimitives.ReadUInt32LittleEndian(attach0981.AsSpan(0, 4)));
        Assert.Equal("1-1", ReadCString(attach0981.AsSpan(12, 32)));
        Assert.Equal("45123", ReadCString(attach0981.AsSpan(44, 32)));
        Assert.Equal("127.0.0.1", ReadCString(attach0981.AsSpan(76, 1025)));
        Assert.Equal("EDTEST000001", ReadCString(attach0981.AsSpan(1104, 16)));
        Assert.Equal(0, attach0981[1120]);

        // master post-09/27 layout (1120 B, serial@1101, wsk_events@1117)
        var attachMaster = WindowsUsbIpVhciTransport.BuildPluginHardwareBuffer("127.0.0.1", "45123", "1-1", "EDTEST000001", wskEvents: true, WindowsUsbIpVhciTransport.VhciAbiLayout.Master);
        Assert.Equal(1120, attachMaster.Length);
        Assert.Equal(1120u, BinaryPrimitives.ReadUInt32LittleEndian(attachMaster.AsSpan(0, 4)));
        Assert.Equal("EDTEST000001", ReadCString(attachMaster.AsSpan(1101, 16)));
        Assert.Equal(1, attachMaster[1117]);

        // Legacy v.0.9.8.0 (1120 B, busid@8) & v.0.9.7.8 (1116 B, busid@8)
        var attach0980 = WindowsUsbIpVhciTransport.BuildPluginHardwareBuffer("127.0.0.1", "45123", "1-1", "EDTEST000001", wskEvents: false, WindowsUsbIpVhciTransport.VhciAbiLayout.V0980);
        Assert.Equal(1120, attach0980.Length);
        Assert.Equal("1-1", ReadCString(attach0980.AsSpan(8, 32)));
        var attach0978 = WindowsUsbIpVhciTransport.BuildPluginHardwareBuffer("127.0.0.1", "45123", "1-1", "EDTEST000001", wskEvents: false, WindowsUsbIpVhciTransport.VhciAbiLayout.V0978);
        Assert.Equal(1116, attach0978.Length);

        var detach = WindowsUsbIpVhciTransport.BuildPlugoutHardwareBuffer(7);
        Assert.Equal(8, detach.Length);
        Assert.Equal(8u, BinaryPrimitives.ReadUInt32LittleEndian(detach.AsSpan(0, 4)));
        Assert.Equal(7, BinaryPrimitives.ReadInt32LittleEndian(detach.AsSpan(4, 4)));

        // Construct a synthetic 1-device get_imported_devices reply for v.0.9.8.1 (4 + 1132 = 1136 bytes)
        var raw = new byte[4 + 1132];
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(0, 4), (uint)raw.Length);
        var entry = raw.AsSpan(4, 1132);
        BinaryPrimitives.WriteInt32LittleEndian(entry.Slice(0, 4), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(entry.Slice(4, 4), 0x11223344u);
        Encoding.UTF8.GetBytes("1-2").CopyTo(entry.Slice(8, 32));
        Encoding.UTF8.GetBytes("3240").CopyTo(entry.Slice(40, 32));
        Encoding.UTF8.GetBytes("127.0.0.1").CopyTo(entry.Slice(72, 1025));
        BinaryPrimitives.WriteUInt32LittleEndian(entry.Slice(1100, 4), 0x00010002u);
        BinaryPrimitives.WriteInt32LittleEndian(entry.Slice(1104, 4), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.Slice(1108, 2), UsbIpCdcAcmConstants.VendorId);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.Slice(1110, 2), UsbIpCdcAcmConstants.ProductId);
        Encoding.UTF8.GetBytes("EDABCD123456").CopyTo(entry.Slice(1112, 16));

        var parsed = WindowsUsbIpVhciTransport.ParseImportedDevicesBuffer(raw, WindowsUsbIpVhciTransport.VhciAbiLayout.V0981);
        var dev = Assert.Single(parsed);
        Assert.Equal(3, dev.Port);
        Assert.Equal("1-2", dev.BusId);
        Assert.Equal("127.0.0.1", dev.Host);
        Assert.Equal("EDABCD123456", dev.Serial);
        Assert.Equal(UsbIpCdcAcmConstants.VendorId, dev.VendorId);
        Assert.Equal(UsbIpCdcAcmConstants.ProductId, dev.ProductId);
    }

    [Fact]
    public async Task UsbIpCdcAcmServer_HandlesDevListImportDescriptorsLineCodingAndBulkIo()
    {
        await using var server = new UsbIpCdcAcmServer();
        var device = new UsbIpCdcAcmDevice("1-1", 1, "EDUNIT123456");
        var receivedFromCom = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        device.DataReceivedFromCom += (_, data) => receivedFromCom.TrySetResult(data.ToArray());
        server.RegisterDevice(device);

        // 1. OP_REQ_DEVLIST
        using (var listClient = new TcpClient())
        {
            await listClient.ConnectAsync(IPAddress.Loopback, server.BoundPort);
            var stream = listClient.GetStream();
            var req = new byte[8];
            BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(0, 2), UsbIpCdcAcmConstants.ProtocolVersion);
            BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(2, 2), 0x8005); // OP_REQ_DEVLIST
            await stream.WriteAsync(req);

            var hdr = new byte[12];
            await stream.ReadExactlyAsync(hdr);
            Assert.Equal(0x0005, BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(2, 2)));
            Assert.Equal(0u, BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(4, 4)));
            Assert.Equal(1u, BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(8, 4)));
        }

        // 2. OP_REQ_IMPORT + Control + CDC-ACM + Bulk OUT + Bulk IN + CMD_UNLINK
        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, server.BoundPort);
        var s = client.GetStream();
        var importReq = new byte[8 + 32];
        BinaryPrimitives.WriteUInt16BigEndian(importReq.AsSpan(0, 2), UsbIpCdcAcmConstants.ProtocolVersion);
        BinaryPrimitives.WriteUInt16BigEndian(importReq.AsSpan(2, 2), 0x8003); // OP_REQ_IMPORT
        Encoding.ASCII.GetBytes("1-1").CopyTo(importReq.AsSpan(8));
        await s.WriteAsync(importReq);

        var importRep = new byte[8 + 312];
        await s.ReadExactlyAsync(importRep);
        Assert.Equal(0x0003, BinaryPrimitives.ReadUInt16BigEndian(importRep.AsSpan(2, 2)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32BigEndian(importRep.AsSpan(4, 4)));
        Assert.Equal(UsbIpCdcAcmConstants.VendorId, BinaryPrimitives.ReadUInt16BigEndian(importRep.AsSpan(8 + 300, 2)));

        // GET_DESCRIPTOR (Device Descriptor, 18 bytes)
        await SendSubmitAsync(s, seq: 1, dir: 1, ep: 0, len: 18, setup: [0x80, 0x06, 0x00, 0x01, 0x00, 0x00, 18, 0x00]);
        var (status1, data1) = await ReadRetSubmitAsync(s, expectedIn: true);
        Assert.Equal(0, status1);
        Assert.Equal(18, data1.Length);
        Assert.Equal(0x02, data1[4]); // CDC class

        // SET_LINE_CODING (9600 8E1)
        var lineCoding = new byte[7];
        BinaryPrimitives.WriteUInt32LittleEndian(lineCoding.AsSpan(0, 4), 9600);
        lineCoding[4] = 0; // 1 stop bit
        lineCoding[5] = 2; // Even parity
        lineCoding[6] = 8; // 8 data bits
        await SendSubmitAsync(s, seq: 2, dir: 0, ep: 0, len: 7, setup: [0x21, 0x20, 0x00, 0x00, 0x00, 0x00, 7, 0x00], outPayload: lineCoding);
        var (status2, _) = await ReadRetSubmitAsync(s, expectedIn: false);
        Assert.Equal(0, status2);
        Assert.Equal(9600, device.PeerState.BaudRate);
        Assert.Equal(Parity.Even, device.PeerState.Parity);

        // SET_CONTROL_LINE_STATE (DTR=1, RTS=1)
        await SendSubmitAsync(s, seq: 3, dir: 0, ep: 0, len: 0, setup: [0x21, 0x22, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00]);
        var (status3, _) = await ReadRetSubmitAsync(s, expectedIn: false);
        Assert.Equal(0, status3);
        Assert.True(device.PeerState.IsOpen && device.PeerState.Dtr && device.PeerState.Rts);

        // Bulk OUT (Host -> Virtual COM)
        var txPayload = "HELLO-CDC"u8.ToArray();
        await SendSubmitAsync(s, seq: 4, dir: 0, ep: 2, len: txPayload.Length, setup: new byte[8], outPayload: txPayload);
        var (status4, _) = await ReadRetSubmitAsync(s, expectedIn: false);
        Assert.Equal(0, status4);
        Assert.Equal(txPayload, await receivedFromCom.Task.WaitAsync(TimeSpan.FromSeconds(2)));

        // Bulk IN (Virtual COM -> Host): submit pending URB first, then push data from router
        await SendSubmitAsync(s, seq: 5, dir: 1, ep: 2, len: 64, setup: new byte[8]);
        await Task.Delay(30);
        var rxPayload = "REPLY-FROM-ROUTER"u8.ToArray();
        device.EnqueueToCom(rxPayload);
        var (status5, data5) = await ReadRetSubmitAsync(s, expectedIn: true);
        Assert.Equal(0, status5);
        Assert.Equal(rxPayload, data5);

        // CMD_UNLINK on pending Bulk IN URB
        await SendSubmitAsync(s, seq: 6, dir: 1, ep: 2, len: 64, setup: new byte[8]);
        await Task.Delay(30);
        var unlink = new byte[48];
        BinaryPrimitives.WriteUInt32BigEndian(unlink.AsSpan(0, 4), 2); // CMD_UNLINK
        BinaryPrimitives.WriteUInt32BigEndian(unlink.AsSpan(4, 4), 7); // seq
        BinaryPrimitives.WriteUInt32BigEndian(unlink.AsSpan(20, 4), 6); // unlink seq 6
        await s.WriteAsync(unlink);
        var retUnlink = new byte[48];
        await s.ReadExactlyAsync(retUnlink);
        Assert.Equal(4u, BinaryPrimitives.ReadUInt32BigEndian(retUnlink.AsSpan(0, 4)));
        Assert.Equal(7u, BinaryPrimitives.ReadUInt32BigEndian(retUnlink.AsSpan(4, 4)));
        Assert.Equal(-104, BinaryPrimitives.ReadInt32BigEndian(retUnlink.AsSpan(20, 4)));
    }

    [Fact]
    public void NmeaSimulators_ProduceValidFramedSentences()
    {
        var gen0183 = new Nmea0183Generator(new Nmea0183Config
        {
            StartLatitude = 48.8584,
            StartLongitude = 2.2945,
            MotionMode = NmeaMotionMode.AlongHeading,
            TrueHeadingDeg = 90,
            SpeedKnots = 10,
            TalkerId = "GP",
            EnableRmc = true,
            EnableGga = true,
            EnableGll = true,
            EnableGsa = true,
            EnableGsv = true,
            EnableVtg = true,
            EnableZda = true,
            EnableHdt = true
        }, seed: 42);

        var batch = gen0183.NextBatch(new DateTimeOffset(2026, 12, 11, 8, 30, 0, TimeSpan.Zero), 1.0);
        var lines = batch.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.True(lines.Length >= 8);
        foreach (var line in lines)
        {
            Assert.StartsWith("$GP", line, StringComparison.Ordinal);
            var star = line.IndexOf('*');
            Assert.True(star > 4);
            var expected = Nmea0183Generator.ComputeChecksum(line[1..star]).ToString("X2");
            Assert.Equal(expected, line[(star + 1)..]);
        }

        var gen2000Ascii = new Nmea2000Generator(new Nmea2000Config { Format = Nmea2000WireFormat.ActisenseAscii });
        var n2kA = gen2000Ascii.NextBatch(DateTimeOffset.UtcNow, 1.0);
        Assert.Contains(" R ", n2kA, StringComparison.Ordinal);

        var gen2000Sea = new Nmea2000Generator(new Nmea2000Config { Format = Nmea2000WireFormat.SeaSmartPcdin });
        var n2kS = gen2000Sea.NextBatch(DateTimeOffset.UtcNow, 1.0);
        Assert.Contains("$PCDIN,", n2kS, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SerialRouterEngine_SplitterMergerBridgeBusAndBackupWorkEndToEnd()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "EmbedDesk-RouterTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var fakeSerial = new InMemorySerialService();
            var fakeVhci = new FakeVhciTransport();
            await using var engine = new SerialRouterEngine(fakeSerial, tempDir, fakeVhci);

            // 1. Splitter: Physical COM1 -> Physical COM2 & COM3
            var split = await engine.AddRouteAsync(new SerialRouteConfig
            {
                Name = "分流测试",
                Mode = SerialRouteMode.Splitter,
                Endpoints =
                [
                    new SerialEndpointConfig { Id = "src", Kind = SerialEndpointKind.PhysicalCom, Role = SerialEndpointRole.Primary, PhysicalPortName = "COM1" },
                    new SerialEndpointConfig { Id = "out1", Kind = SerialEndpointKind.PhysicalCom, Role = SerialEndpointRole.Peer, PhysicalPortName = "COM2" },
                    new SerialEndpointConfig { Id = "out2", Kind = SerialEndpointKind.PhysicalCom, Role = SerialEndpointRole.Peer, PhysicalPortName = "COM3" }
                ]
            }, startImmediately: true);

            fakeSerial.Inject("COM1", "PING-SPLIT\r\n"u8.ToArray());
            await WaitUntilAsync(() => fakeSerial.ReadSentText("COM2").Contains("PING-SPLIT") && fakeSerial.ReadSentText("COM3").Contains("PING-SPLIT"));
            await engine.StopRouteAsync(split.Id);

            // 2. Merger (Line-Delimited): COM1 + COM2 -> COM3 (partial fragments reassembled without tearing!)
            var merge = await engine.AddRouteAsync(new SerialRouteConfig
            {
                Name = "合并测试",
                Mode = SerialRouteMode.Merger,
                MergeFraming = MergeFramingMode.LineDelimited,
                Endpoints =
                [
                    new SerialEndpointConfig { Id = "dst", Kind = SerialEndpointKind.PhysicalCom, Role = SerialEndpointRole.Primary, PhysicalPortName = "COM3" },
                    new SerialEndpointConfig { Id = "in1", Kind = SerialEndpointKind.PhysicalCom, Role = SerialEndpointRole.Peer, PhysicalPortName = "COM1" },
                    new SerialEndpointConfig { Id = "in2", Kind = SerialEndpointKind.PhysicalCom, Role = SerialEndpointRole.Peer, PhysicalPortName = "COM2" }
                ]
            }, startImmediately: true);
            fakeSerial.ClearSent("COM3");
            fakeSerial.Inject("COM1", "$AAA,"u8.ToArray());
            fakeSerial.Inject("COM2", "$BBB,FULL\n"u8.ToArray());
            fakeSerial.Inject("COM1", "PART2\n"u8.ToArray());
            await WaitUntilAsync(() => fakeSerial.ReadSentText("COM3").Contains("$AAA,PART2\n") && fakeSerial.ReadSentText("COM3").Contains("$BBB,FULL\n"));
            Assert.Equal("$BBB,FULL\n$AAA,PART2\n", fakeSerial.ReadSentText("COM3"));
            await engine.StopRouteAsync(merge.Id);

            // 3. Bus: COM1 + COM2 + COM3 (broadcast to others, zero self-echo)
            var bus = await engine.AddRouteAsync(new SerialRouteConfig
            {
                Name = "总线测试",
                Mode = SerialRouteMode.Bus,
                Endpoints =
                [
                    new SerialEndpointConfig { Id = "n1", Kind = SerialEndpointKind.PhysicalCom, Role = SerialEndpointRole.Peer, PhysicalPortName = "COM1" },
                    new SerialEndpointConfig { Id = "n2", Kind = SerialEndpointKind.PhysicalCom, Role = SerialEndpointRole.Peer, PhysicalPortName = "COM2" },
                    new SerialEndpointConfig { Id = "n3", Kind = SerialEndpointKind.PhysicalCom, Role = SerialEndpointRole.Peer, PhysicalPortName = "COM3" }
                ]
            }, startImmediately: true);
            fakeSerial.ClearSent("COM1"); fakeSerial.ClearSent("COM2"); fakeSerial.ClearSent("COM3");
            fakeSerial.Inject("COM2", "BUS-MSG"u8.ToArray());
            await WaitUntilAsync(() => fakeSerial.ReadSentText("COM1") == "BUS-MSG" && fakeSerial.ReadSentText("COM3") == "BUS-MSG");
            Assert.Equal(string.Empty, fakeSerial.ReadSentText("COM2"));
            await engine.StopRouteAsync(bus.Id);

            // 4. Bridge: FileSource -> Physical COM4
            var sampleFile = Path.Combine(tempDir, "sample.txt");
            await File.WriteAllTextAsync(sampleFile, "FILE-LINE-1\nFILE-LINE-2\n", Encoding.UTF8);
            var fileBridge = await engine.AddRouteAsync(new SerialRouteConfig
            {
                Name = "文件桥接",
                Mode = SerialRouteMode.Bridge,
                Endpoints =
                [
                    new SerialEndpointConfig { Id = "f", Kind = SerialEndpointKind.FileSource, Role = SerialEndpointRole.Primary, FilePath = sampleFile, FileFormat = FileReplayFormat.Lines, LoopPlayback = false, BytesPerSecond = 20000 },
                    new SerialEndpointConfig { Id = "c", Kind = SerialEndpointKind.PhysicalCom, Role = SerialEndpointRole.Peer, PhysicalPortName = "COM4" }
                ]
            }, startImmediately: true);
            await WaitUntilAsync(() => fakeSerial.ReadSentText("COM4").Contains("FILE-LINE-2"));
            await engine.StopRouteAsync(fileBridge.Id);

            // 5. Backup export/import round-trip
            var backupJson = engine.ExportBackupJson();
            var count = await engine.ImportBackupJsonAsync(backupJson);
            Assert.Equal(4, count);
            Assert.Equal(4, engine.TotalRouteCount);

            // 6. Unified VirtualSerialHub scan/open/ownership/cleanup contract (used by Connection Center + Router + MCP)
            var targets = engine.VirtualHub.ScanUnifiedVirtualTargets();
            Assert.Contains(targets, t => t.IsUsbIpAutoCreate);
            var autoTarget = targets.First(t => t.IsUsbIpAutoCreate);
            var (ep, resolved) = await engine.VirtualHub.OpenUnifiedEndpointAsync(autoTarget, "conn-map:test", "远程映射 · TEST123");
            Assert.True(resolved.IsUsbIp && !resolved.IsUsbIpAutoCreate);
            Assert.True(VirtualSerialPortNames.IsComName(resolved.PublicPort));
            Assert.Contains(engine.VirtualHub.GetManagedPorts(), p => p.ComPortName == resolved.PublicPort && p.InUseByRouteName == "远程映射 · TEST123");
            await ep.DisposeAsync();
            Assert.DoesNotContain(engine.VirtualHub.GetManagedPorts(), p => p.ComPortName == resolved.PublicPort);
            await Assert.ThrowsAsync<IOException>(() => engine.VirtualHub.OpenUnifiedEndpointAsync(
                new VirtualSerialPair("COM101", "LEGACY0", string.Empty, string.Empty), "conn-map:legacy", "旧规则"));

            // 7. Duplicate-port rejection & virtual port reference cleanup
            await Assert.ThrowsAsync<ArgumentException>(() => engine.AddRouteAsync(new SerialRouteConfig
            {
                Name = "重复串口拒绝",
                Mode = SerialRouteMode.Bridge,
                Endpoints =
                [
                    new SerialEndpointConfig { Kind = SerialEndpointKind.PhysicalCom, Role = SerialEndpointRole.Primary, PhysicalPortName = "COM1" },
                    new SerialEndpointConfig { Kind = SerialEndpointKind.PhysicalCom, Role = SerialEndpointRole.Peer, PhysicalPortName = "com1" }
                ]
            }));

            var standalone = await engine.CreateStandaloneVirtualPortAsync();
            var refRoute = await engine.AddRouteAsync(new SerialRouteConfig
            {
                Name = "固定引用虚拟口",
                Mode = SerialRouteMode.Bridge,
                Endpoints =
                [
                    new SerialEndpointConfig { Kind = SerialEndpointKind.VirtualCom, Role = SerialEndpointRole.Primary, VirtualPortId = standalone.PortId },
                    new SerialEndpointConfig { Kind = SerialEndpointKind.TcpServer, Role = SerialEndpointRole.Peer, Host = "127.0.0.1", Port = 19001 }
                ]
            }, startImmediately: false);
            Assert.Contains(engine.FindRoutesReferencingVirtualPort(standalone.PortId), r => r.Id == refRoute.Id);
            await engine.RemoveVirtualPortAsync(standalone.PortId);
            Assert.Empty(engine.FindRoutesReferencingVirtualPort(standalone.PortId));
            var cleanedCfg = engine.GetRouteConfig(refRoute.Id)!;
            Assert.Equal(string.Empty, cleanedCfg.Endpoints[0].VirtualPortId);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task SerialRouterEngine_BridgeMonitorBranchAndTapChannel_CaptureBidirectionalFramesAndAllowDirectedInjection()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "EmbedDesk-RouterMonTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var fakeSerial = new InMemorySerialService();
            var fakeVhci = new FakeVhciTransport();
            await using var engine = new SerialRouterEngine(fakeSerial, tempDir, fakeVhci);

            var bridge = await engine.AddRouteAsync(new SerialRouteConfig
            {
                Name = "PLC 监控桥",
                Mode = SerialRouteMode.Bridge,
                Endpoints =
                [
                    new SerialEndpointConfig { Id = "sideA", Kind = SerialEndpointKind.PhysicalCom, Role = SerialEndpointRole.Primary, PhysicalPortName = "COM1" },
                    new SerialEndpointConfig { Id = "sideB", Kind = SerialEndpointKind.PhysicalCom, Role = SerialEndpointRole.Peer, PhysicalPortName = "COM2" },
                    new SerialEndpointConfig { Id = "mon1", Kind = SerialEndpointKind.PhysicalCom, Role = SerialEndpointRole.Monitor, PhysicalPortName = "COM3" }
                ]
            }, startImmediately: true);

            Assert.Equal(SerialRouteMode.Bridge, bridge.Mode);

            // A -> B is forwarded to COM2 and mirrored to passive Monitor COM3
            fakeSerial.Inject("COM1", "CMD-A2B\n"u8.ToArray());
            await WaitUntilAsync(() => fakeSerial.ReadSentText("COM2") == "CMD-A2B\n" && fakeSerial.ReadSentText("COM3") == "CMD-A2B\n");

            // B -> A is forwarded to COM1 and mirrored to passive Monitor COM3
            fakeSerial.Inject("COM2", "RSP-B2A\n"u8.ToArray());
            await WaitUntilAsync(() => fakeSerial.ReadSentText("COM1") == "RSP-B2A\n" && fakeSerial.ReadSentText("COM3").Contains("RSP-B2A\n", StringComparison.Ordinal));

            // Writing bytes INTO the passive Monitor port COM3 must NEVER leak back into A or B
            fakeSerial.ClearSent("COM1");
            fakeSerial.ClearSent("COM2");
            fakeSerial.Inject("COM3", "POLLUTE-IGNORED\n"u8.ToArray());
            await Task.Delay(120);
            Assert.Equal(string.Empty, fakeSerial.ReadSentText("COM1"));
            Assert.Equal(string.Empty, fakeSerial.ReadSentText("COM2"));
            var snapWithDrop = engine.SnapshotRuntimes().Single(r => r.RouteId == bridge.Id);
            Assert.True(snapWithDrop.Endpoints.Single(e => e.EndpointId == "mon1").DroppedBytes > 0);

            // Adding a second Monitor branch preserves Bridge mode and can be removed independently
            await engine.AddEndpointToRouteAsync(bridge.Id, new SerialEndpointConfig
            {
                Id = "mon2",
                Kind = SerialEndpointKind.PhysicalCom,
                Role = SerialEndpointRole.Monitor,
                PhysicalPortName = "COM4"
            });
            Assert.Equal(SerialRouteMode.Bridge, engine.GetRouteConfig(bridge.Id)!.Mode);
            await engine.RemoveEndpointFromRouteAsync(bridge.Id, "mon2");
            Assert.Equal(3, engine.GetRouteConfig(bridge.Id)!.Endpoints.Count);

            // In-app SerialRouteMonitorChannel captures labeled A->B & B->A frames and controls injection target
            await using var tapChannel = engine.CreateMonitorChannel(bridge.Id);
            var tapped = new List<SerialRouteTapFrame>();
            tapChannel.TapFrameReceived += (_, f) => { lock (tapped) tapped.Add(f); };
            await tapChannel.OpenAsync();

            fakeSerial.ClearSent("COM1");
            fakeSerial.ClearSent("COM2");
            fakeSerial.Inject("COM1", "TX-01"u8.ToArray());
            fakeSerial.Inject("COM2", "RX-02"u8.ToArray());
            await WaitUntilAsync(() => { lock (tapped) return tapped.Count >= 2; });

            lock (tapped)
            {
                Assert.True(tapped[0].IsForwardDirection);
                Assert.Contains("A→B", tapped[0].DirectionTag, StringComparison.Ordinal);
                Assert.Equal("TX-01", Encoding.UTF8.GetString(tapped[0].Data));

                Assert.False(tapped[1].IsForwardDirection);
                Assert.Contains("B→A", tapped[1].DirectionTag, StringComparison.Ordinal);
                Assert.Equal("RX-02", Encoding.UTF8.GetString(tapped[1].Data));
            }

            // ReadOnly blocks accidental writes
            Assert.Equal(BridgeMonitorInjectionTarget.ReadOnly, tapChannel.InjectionTarget);
            await Assert.ThrowsAsync<InvalidOperationException>(() => tapChannel.SendAsync("BLOCKED"u8.ToArray()));

            // Switching injection target directs forged frames cleanly to Side B or Side A
            tapChannel.InjectionTarget = BridgeMonitorInjectionTarget.ToSideB;
            await tapChannel.SendAsync("FORGE-B"u8.ToArray());
            await WaitUntilAsync(() => fakeSerial.ReadSentText("COM2").Contains("FORGE-B", StringComparison.Ordinal));
            Assert.DoesNotContain("FORGE-B", fakeSerial.ReadSentText("COM1"), StringComparison.Ordinal);

            tapChannel.InjectionTarget = BridgeMonitorInjectionTarget.ToSideA;
            await tapChannel.SendAsync("FORGE-A"u8.ToArray());
            await WaitUntilAsync(() => fakeSerial.ReadSentText("COM1").Contains("FORGE-A", StringComparison.Ordinal));
            Assert.DoesNotContain("FORGE-A", fakeSerial.ReadSentText("COM2"), StringComparison.Ordinal);

            await engine.StopRouteAsync(bridge.Id);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static async Task SendSubmitAsync(NetworkStream s, uint seq, uint dir, uint ep, int len, byte[] setup, byte[]? outPayload = null)
    {
        var buf = new byte[48 + (outPayload?.Length ?? 0)];
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), 1); // CMD_SUBMIT
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), seq);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), 0x00010001u);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(12, 4), dir);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(16, 4), ep);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(24, 4), len);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(32, 4), -1);
        setup.AsSpan(0, 8).CopyTo(buf.AsSpan(40, 8));
        if (outPayload is { Length: > 0 }) outPayload.CopyTo(buf, 48);
        await s.WriteAsync(buf);
    }

    private static async Task<(int Status, byte[] Data)> ReadRetSubmitAsync(NetworkStream s, bool expectedIn)
    {
        var hdr = new byte[48];
        await s.ReadExactlyAsync(hdr);
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0, 4)));
        var status = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(20, 4));
        var actual = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(24, 4));
        if (!expectedIn || actual <= 0) return (status, []);
        var data = new byte[actual];
        await s.ReadExactlyAsync(data);
        return (status, data);
    }

    private static string ReadCString(ReadOnlySpan<byte> span)
    {
        var nul = span.IndexOf((byte)0);
        return Encoding.UTF8.GetString(nul >= 0 ? span[..nul] : span);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(4);
        while (!predicate())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition was not satisfied in time.");
            await Task.Delay(15);
        }
    }

    private sealed class FakeVhciTransport : IVhciDriverTransport
    {
        private int _portCounter;
        private readonly Dictionary<string, string> _serialToCom = new(StringComparer.OrdinalIgnoreCase);

        public VirtualDriverDiagnostics ProbeDiagnostics() =>
            new(true, true, true, true, _serialToCom.Count, @"\\?\usbip-fake", "Fake VHCI ready", null);

        public int Attach(string host, int tcpPort, string busId, string? serialNumber, bool once = true)
        {
            var p = Interlocked.Increment(ref _portCounter);
            if (!string.IsNullOrEmpty(serialNumber))
                _serialToCom[serialNumber] = $"COM{30 + p}";
            return p;
        }

        public bool Detach(int vhciPort) => true;
        public IReadOnlyList<VhciImportedDevice> GetImportedDevices() => [];
        public string? FindComPortByUsbSerial(string serialNumber, ushort vendorId = UsbIpCdcAcmConstants.VendorId, ushort productId = UsbIpCdcAcmConstants.ProductId) =>
            _serialToCom.TryGetValue(serialNumber, out var com) ? com : null;
        public bool TryRenameComPort(string serialNumber, string targetComPort, ushort vendorId, ushort productId, out string error)
        {
            _serialToCom[serialNumber] = targetComPort;
            error = string.Empty;
            return true;
        }
    }

    private sealed class InMemorySerialService : ISerialPortService
    {
        private readonly Dictionary<string, FakeChannel> _channels = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, MemoryStream> _sent = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _gate = new();

        public Task<IReadOnlyList<SerialPortDescriptor>> ScanAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SerialPortDescriptor>>(
            [
                new("COM1", "COM1", "Mock Port 1", null),
                new("COM2", "COM2", "Mock Port 2", null),
                new("COM3", "COM3", "Mock Port 3", null),
                new("COM4", "COM4", "Mock Port 4", null)
            ]);

        public ISerialPortChannel CreateChannel(SerialPortSettings settings)
        {
            lock (_gate)
            {
                var ch = new FakeChannel(settings, bytes =>
                {
                    lock (_gate)
                    {
                        if (!_sent.TryGetValue(settings.PortName, out var ms)) _sent[settings.PortName] = ms = new MemoryStream();
                        ms.Write(bytes);
                    }
                });
                _channels[settings.PortName] = ch;
                return ch;
            }
        }

        public void Inject(string portName, byte[] data)
        {
            FakeChannel ch;
            lock (_gate) ch = _channels[portName];
            ch.Emit(data);
        }

        public string ReadSentText(string portName)
        {
            lock (_gate) return _sent.TryGetValue(portName, out var ms) ? Encoding.UTF8.GetString(ms.ToArray()) : string.Empty;
        }

        public void ClearSent(string portName)
        {
            lock (_gate) if (_sent.TryGetValue(portName, out var ms)) ms.SetLength(0);
        }

        private sealed class FakeChannel(SerialPortSettings settings, Action<byte[]> onSend) : ISerialPortChannel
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
