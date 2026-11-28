using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows;
using EmbedDesk.App.Controls;
using EmbedDesk.App.Mcp;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Bridging;
using EmbedDesk.Infrastructure.Networking;
using EmbedDesk.Mcp;

namespace EmbedDesk.App.SmokeTests;

internal static class McpSmokeChecks
{
    internal static async Task RunAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "EmbedDesk-Mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var port = FreePort();
        var token = new string('m', 48);
        var serial = new FakeSerialService();
        var fakeRemote = new FakeRemoteDebugService();
        await using var remoteSerial = new RemoteSerialClient();
        await using var model = new MainWindowViewModel(new TcpUdpTransportService(), serial, new FakeBridge(), remoteSerial,
            remoteDebugService: fakeRemote, remoteSettingsDirectory: Path.Combine(directory, "workspace"));
        var settings = new McpServerSettings
        {
            Enabled = true, Port = port, AllowSerialWrites = true,
            AllowTransportWrites = true, AllowDeviceControl = true, AllowTerminalWrites = true,
            AllowRemoteExec = true, AllowRemoteFiles = true, AllowRemoteFileWrites = true, AllowActiveProbes = true, AllowHighRiskOperations = true,
            AllowDesktopScreenshots = true, AllowDesktopInput = true, AllowIperf3 = true, AllowNetworkDiscovery = true, AllowSystemInfo = true, AllowS3 = true, AllowDownloads = true
        };
        await model.InitializeAsync();
        await using var vncFixture = new VncMcpFixture();
        await using var s3Fixture = new S3ObjectStorageChecks.S3ObjectFixture();
        await using var downloadServer = new DownloadManagerChecks.DownloadServer();
        model.RemoteDebug!.Profiles.Add(new RemoteConnectionProfile
        {
            Name = "MCP VNC", Protocol = RemoteProtocol.Vnc, Host = "127.0.0.1", Port = vncFixture.Port
        });
        model.RemoteDebug!.Profiles.Add(new RemoteConnectionProfile
        {
            Name = "MCP S3", Protocol = RemoteProtocol.S3, Host = s3Fixture.Endpoint, Port = 443, S3Region = "us-east-1", S3Bucket = "sample-bucket", S3AccessKeyId = "smoke-access-key", S3SecretAccessKey = "smoke-secret-key"
        });
        var desktopHost = new Window
        {
            Content = new RemoteDebugWorkspace { DataContext = model.RemoteDebug },
            Width = 820, Height = 620, ShowInTaskbar = false, WindowStyle = WindowStyle.ToolWindow,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -2000, Top = -2000
        };
        desktopHost.Show();
        var hostsPath = Path.Combine(directory, "hosts");
        await File.WriteAllTextAsync(hostsPath, "127.0.0.1 localhost\r\n");
        await using var automation = new WpfMcpAutomationHost(model, settings, Path.Combine(directory, "workspace"), hostsPath);
        await using var host = new McpServerHost(automation, settings, token);
        await host.StartAsync();
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        try
        {
            var ports = await CallAsync(client, host.Endpoint, token, 1, "serial_list_ports", new { });
            var portNames = ports.GetProperty("result").EnumerateArray().Select(item => item.GetProperty("portName").GetString()).ToArray();
            Require(portNames.Contains("COM3"), "MCP lists the workspace serial ports");

            var opened = await CallAsync(client, host.Endpoint, token, 2, "serial_open", new { port_name = "COM3", baud_rate = 115200 });
            var sessionId = opened.GetProperty("sessionId").GetString() ?? throw new InvalidOperationException("serial_open returned no session id");
            Require(opened.GetProperty("kind").GetString() == "serial", "MCP creates a visible serial session");

            var busy = await CallErrorAsync(client, host.Endpoint, token, 20, "serial_open", new { port_name = "COM3", baud_rate = 115200 });
            Require(busy.Contains("PORT_BUSY", StringComparison.Ordinal), "MCP reports PORT_BUSY when the same COM is already owned by another tab");

            var write = await CallAsync(client, host.Endpoint, token, 3, "serial_write", new { session_id = sessionId, data = "AT", encoding = "utf8", request_id = "same-request" });
            Require(write.GetProperty("bytesWritten").GetInt32() == 2 && !write.GetProperty("replayed").GetBoolean(), "MCP serial_write returns the accepted byte count");
            var replay = await CallAsync(client, host.Endpoint, token, 4, "serial_write", new { session_id = sessionId, data = "AT", encoding = "utf8", request_id = "same-request" });
            Require(replay.GetProperty("replayed").GetBoolean() && serial.Writes.Count == 1, "MCP request_id prevents duplicate serial writes");

            var page = await CallAsync(client, host.Endpoint, token, 5, "serial_read", new { session_id = sessionId, after_sequence = 0, max_bytes = 4096, wait_ms = 500 });
            var chunks = page.GetProperty("chunks").EnumerateArray().ToArray();
            Require(chunks.Length == 2 && chunks.Any(item => item.GetProperty("direction").GetString() == "tx") && chunks.Any(item => item.GetProperty("direction").GetString() == "rx"),
                "MCP serial_read returns exactly one ordered TX and RX chunk without duplicate subscriptions");
            Require(page.GetProperty("nextSequence").GetInt64() > 0, "MCP serial_read advances a sequence cursor");

            await CallEmptyAsync(client, host.Endpoint, token, 6, "serial_close", new { session_id = sessionId });

            var closed = await CallErrorAsync(client, host.Endpoint, token, 21, "serial_read", new { session_id = sessionId, after_sequence = 0, max_bytes = 4096 });
            Require(closed.Contains("SESSION_CLOSED", StringComparison.Ordinal), "MCP reports SESSION_CLOSED after the user-visible serial tab is gone");

            fakeRemote.Files["/tmp/mcp.txt"] = Encoding.UTF8.GetBytes("hello from ssh");
            model.RemoteDebug!.Profiles.Add(new RemoteConnectionProfile
            {
                Name = "MCP SSH", Protocol = RemoteProtocol.Ssh, Host = "127.0.0.1", Port = 22,
                Username = "tester", AuthenticationMode = RemoteAuthenticationMode.PrivateKey,
                PrivateKeyPath = "test-key"
            });
            var terminalProfiles = await CallAsync(client, host.Endpoint, token, 30, "terminal_profiles", new { });
            var profileItems = terminalProfiles.GetProperty("result").EnumerateArray().ToArray();
            Require(profileItems.Any(item => item.GetProperty("name").GetString() == "MCP SSH"
                    && item.GetProperty("protocol").GetString() == "ssh" && !item.GetProperty("isLocal").GetBoolean())
                && profileItems.Any(item => item.GetProperty("isLocal").GetBoolean()),
                "MCP terminal_profiles lists saved SSH profiles and the local Shell without credentials");
            var terminalOpen = await CallAsync(client, host.Endpoint, token, 7, "terminal_open", new { profile_name = "MCP SSH" });
            var terminalId = terminalOpen.GetProperty("sessionId").GetString() ?? throw new InvalidOperationException("terminal_open returned no session id");
            var terminalWrite = await CallAsync(client, host.Endpoint, token, 8, "terminal_write", new { session_id = terminalId, text = "echo hi\n", append_new_line = false });
            Require(terminalWrite.GetProperty("bytesWritten").GetInt32() == 8, "MCP terminal_write returns the accepted SSH byte count");
            fakeRemote.EmitText("prompt> ");
            var terminalPage = await CallAsync(client, host.Endpoint, token, 9, "terminal_read", new { session_id = terminalId, after_sequence = 0, max_bytes = 4096, wait_ms = 500 });
            var terminalChunks = terminalPage.GetProperty("chunks").EnumerateArray().ToArray();
            Require(terminalChunks.Any(item => item.GetProperty("direction").GetString() == "tx"), "MCP terminal_read exposes independently queued TX data");
            var terminalCursor = terminalWrite.GetProperty("nextSequence").GetInt64();
            fakeRemote.EmitText("prompt> ");
            var terminalRxPage = await CallAsync(client, host.Endpoint, token, 10, "terminal_read", new { session_id = terminalId, after_sequence = terminalCursor, max_bytes = 4096, wait_ms = 500 });
            var terminalRxChunks = terminalRxPage.GetProperty("chunks").EnumerateArray().ToArray();
            Require(terminalRxChunks.Any(item => item.GetProperty("direction").GetString() == "rx") && terminalRxChunks.All(item => item.GetProperty("direction").GetString() == "rx"),
                "MCP terminal_read continues from the write cursor and receives only new RX chunks");

            var exec = await CallAsync(client, host.Endpoint, token, 11, "remote_exec", new { session_id = terminalId, command = "uname -a", timeout_ms = 2000 });
            Require(exec.GetProperty("exitCode").GetInt32() == 0 && exec.GetProperty("stdout").GetString()!.Contains("uname -a", StringComparison.Ordinal),
                "MCP remote_exec returns exit code and stdout");
            var files = await CallAsync(client, host.Endpoint, token, 12, "remote_fs_list", new { session_id = terminalId, path = "/tmp" });
            Require(files.GetProperty("result").EnumerateArray().Any(item => item.GetProperty("name").GetString() == "mcp.txt"),
                "MCP remote_fs_list exposes the SSH file listing");
            var textFile = await CallAsync(client, host.Endpoint, token, 13, "remote_fs_read_text", new { session_id = terminalId, path = "/tmp/mcp.txt", max_bytes = 4096 });
            Require(textFile.GetProperty("text").GetString() == "hello from ssh", "MCP remote_fs_read_text returns bounded file content");
            var remoteWrite = await CallAsync(client, host.Endpoint, token, 31, "remote_fs_write_text", new
            {
                session_id = terminalId, path = "/tmp/mcp-written.txt", text = "hello from mcp",
                encoding = "utf8", request_id = "remote-write-1"
            });
            Require(remoteWrite.GetProperty("bytesWritten").GetInt32() == 14
                && Encoding.UTF8.GetString(fakeRemote.Files["/tmp/mcp-written.txt"]) == "hello from mcp",
                "MCP remote_fs_write_text uploads bounded text to the SSH session");
            var remoteReplay = await CallAsync(client, host.Endpoint, token, 32, "remote_fs_write_text", new
            {
                session_id = terminalId, path = "/tmp/mcp-written.txt", text = "hello from mcp",
                encoding = "utf8", request_id = "remote-write-1"
            });
            Require(remoteReplay.GetProperty("replayed").GetBoolean() && fakeRemote.UploadCount == 1,
                "MCP remote_fs_write_text request_id prevents duplicate uploads");
            var remoteExists = await CallErrorAsync(client, host.Endpoint, token, 33, "remote_fs_write_text", new
            {
                session_id = terminalId, path = "/tmp/mcp-written.txt", text = "replacement",
                encoding = "utf8", request_id = "remote-write-2"
            });
            Require(remoteExists.Contains("REMOTE_FILE_EXISTS", StringComparison.Ordinal),
                "MCP remote_fs_write_text refuses to overwrite by default");
            var mkdir = await CallAsync(client, host.Endpoint, token, 34, "remote_fs_mkdir", new
            {
                session_id = terminalId, path = "/tmp/mcp-directory"
            });
            Require(mkdir.GetProperty("created").GetBoolean() && fakeRemote.Directories.Contains("/tmp/mcp-directory"),
                "MCP remote_fs_mkdir creates a remote directory");
            var mappingList = await CallAsync(client, host.Endpoint, token, 40, "mapping_list", new { });
            Require(mappingList.GetProperty("result").GetArrayLength() == 0,
                "MCP mapping_list exposes saved mapping rules through high-risk mode");

            var hostsApply = await CallAsync(client, host.Endpoint, token, 41, "hosts_apply", new
            {
                rules = new[] { new { enabled = true, domain = "device.test", address = "10.20.30.40", comment = "mcp" } },
                request_id = "hosts-apply-1"
            });
            var hostsText = await File.ReadAllTextAsync(hostsPath);
            Require(hostsText.Contains(HostsFileService.BeginMarker, StringComparison.Ordinal)
                && hostsText.Contains("10.20.30.40\tdevice.test", StringComparison.Ordinal)
                && File.Exists(hostsApply.GetProperty("backupPath").GetString()),
                "MCP hosts_apply updates only the managed block and returns a backup");
            var hostsReplay = await CallAsync(client, host.Endpoint, token, 42, "hosts_apply", new
            {
                rules = new[] { new { enabled = true, domain = "device.test", address = "10.20.30.40", comment = "mcp" } },
                request_id = "hosts-apply-1"
            });
            Require(hostsReplay.GetProperty("replayed").GetBoolean(),
                "MCP hosts_apply request_id prevents duplicate writes");
            var hostsStatus = await CallAsync(client, host.Endpoint, token, 43, "hosts_status", new { });
            Require(hostsStatus.GetProperty("managedBlockPresent").GetBoolean()
                && hostsStatus.GetProperty("rules").EnumerateArray().Any(rule => rule.GetProperty("domain").GetString() == "device.test"),
                "MCP hosts_status reads the managed block");
            await CallAsync(client, host.Endpoint, token, 44, "hosts_remove", new { request_id = "hosts-remove-1" });
            Require(!(await File.ReadAllTextAsync(hostsPath)).Contains(HostsFileService.BeginMarker, StringComparison.Ordinal),
                "MCP hosts_remove clears only the managed block");

            var renamed = await CallAsync(client, host.Endpoint, token, 45, "remote_fs_rename", new
            {
                session_id = terminalId, source_path = "/tmp/mcp-written.txt", destination_path = "/tmp/mcp-renamed.txt",
                request_id = "remote-rename-1"
            });
            Require(fakeRemote.Files.ContainsKey("/tmp/mcp-renamed.txt") && !fakeRemote.Files.ContainsKey("/tmp/mcp-written.txt")
                && !renamed.GetProperty("replayed").GetBoolean(),
                "MCP remote_fs_rename moves a remote file through SFTP");
            var renamedReplay = await CallAsync(client, host.Endpoint, token, 46, "remote_fs_rename", new
            {
                session_id = terminalId, source_path = "/tmp/mcp-written.txt", destination_path = "/tmp/mcp-renamed.txt",
                request_id = "remote-rename-1"
            });
            Require(renamedReplay.GetProperty("replayed").GetBoolean(),
                "MCP remote_fs_rename request_id prevents duplicate moves");
            await CallAsync(client, host.Endpoint, token, 47, "remote_fs_delete", new
            {
                session_id = terminalId, path = "/tmp/mcp-renamed.txt", directory = false, request_id = "remote-delete-1"
            });
            Require(!fakeRemote.Files.ContainsKey("/tmp/mcp-renamed.txt"),
                "MCP remote_fs_delete removes the selected remote file");
            var desktopProfiles = await CallAsync(client, host.Endpoint, token, 60, "desktop_profiles", new { });
            Require(desktopProfiles.GetProperty("result").EnumerateArray().Any(item =>
                item.GetProperty("name").GetString() == "MCP VNC" && item.GetProperty("protocol").GetString() == "vnc"),
                "MCP desktop_profiles lists saved VNC profiles");

            var desktopOpen = await CallAsync(client, host.Endpoint, token, 61, "desktop_open", new { profile_name = "MCP VNC" });
            var desktopId = desktopOpen.GetProperty("sessionId").GetString() ?? throw new InvalidOperationException("desktop_open returned no session id");
            Require(desktopOpen.GetProperty("kind").GetString() == "desktop" && desktopOpen.GetProperty("canRead").GetBoolean(),
                "MCP opens a visible VNC desktop session");

            var screenshotResult = await CallResultAsync(client, host.Endpoint, token, 62, "desktop_screenshot", new
            {
                session_id = desktopId, after_frame_sequence = 0, wait_ms = 5000
            });
            var image = screenshotResult.GetProperty("content").EnumerateArray().Single();
            var screenshotMeta = screenshotResult.GetProperty("structuredContent");
            var png = Convert.FromBase64String(image.GetProperty("data").GetString() ?? string.Empty);
            Require(image.GetProperty("type").GetString() == "image" && image.GetProperty("mimeType").GetString() == "image/png"
                && png.Length > 8 && png[0] == 0x89 && png[1] == 0x50 && png[2] == 0x4E && png[3] == 0x47
                && screenshotMeta.GetProperty("width").GetInt32() == 64 && screenshotMeta.GetProperty("height").GetInt32() == 48,
                "MCP desktop_screenshot returns a native PNG image with remote dimensions");

            var click = await CallAsync(client, host.Endpoint, token, 63, "desktop_click", new
            {
                session_id = desktopId, x = 20, y = 15, button = "left", count = 1, request_id = "vnc-click-1"
            });
            Require(!click.GetProperty("replayed").GetBoolean() && vncFixture.Pointers.Any(point => point == (20, 15, (byte)1)),
                "MCP desktop_click sends a VNC pointer click at remote coordinates");
            var clickReplay = await CallAsync(client, host.Endpoint, token, 64, "desktop_click", new
            {
                session_id = desktopId, x = 20, y = 15, button = "left", count = 1, request_id = "vnc-click-1"
            });
            Require(clickReplay.GetProperty("replayed").GetBoolean(), "MCP VNC input request_id prevents duplicate clicks");

            await CallAsync(client, host.Endpoint, token, 65, "desktop_key", new { session_id = desktopId, key = "enter", action = "press" });
            await CallAsync(client, host.Endpoint, token, 66, "desktop_text", new { session_id = desktopId, text = "A" });
            await CallAsync(client, host.Endpoint, token, 67, "desktop_hotkey", new { session_id = desktopId, keys = new[] { "ctrl", "c" } });
            Require(vncFixture.Keys.Contains((0xff0du, true)) && vncFixture.Keys.Contains((0xff0du, false))
                && vncFixture.Keys.Contains((65u, true)) && vncFixture.Keys.Contains((65u, false))
                && vncFixture.Keys.Contains((0xffe3u, true)) && vncFixture.Keys.Contains((99u, true)),
                "MCP desktop key, text and hotkey tools send VNC keyboard events");

            var sessions = await CallAsync(client, host.Endpoint, token, 68, "session_list", new { });
            Require(sessions.GetProperty("result").EnumerateArray().Any(item => item.GetProperty("sessionId").GetString() == desktopId
                && item.GetProperty("kind").GetString() == "desktop"), "MCP session_list includes the VNC desktop session");
            await CallEmptyAsync(client, host.Endpoint, token, 69, "desktop_close", new { session_id = desktopId });
            Require(model.RemoteDebug.DesktopSessions.Count == 0, "MCP desktop_close removes the VNC tab");
            var iperfPort = FreePort();
            var iperfStart = await CallAsync(client, host.Endpoint, token, 70, "iperf3_server_start", new
            {
                listen_address = "127.0.0.1", port = iperfPort, request_id = "iperf-server-start-1"
            });
            var iperfSessionId = iperfStart.GetProperty("sessionId").GetString() ?? throw new InvalidOperationException("iperf3_server_start returned no session id");
            var iperfSessions = await CallAsync(client, host.Endpoint, token, 71, "session_list", new { });
            Require(iperfSessions.GetProperty("result").EnumerateArray().Any(item => item.GetProperty("sessionId").GetString() == iperfSessionId
                && item.GetProperty("kind").GetString() == "iperf3_server"), "MCP session_list includes a managed iperf3 server");
            var iperfResult = await CallAsync(client, host.Endpoint, token, 72, "iperf3_run", new
            {
                host = "127.0.0.1", port = iperfPort, seconds = 1, reverse = false, udp = false,
                block_bytes = 8192, bandwidth_bps = 20_000_000, timeout_ms = 30000
            });
            Require(iperfResult.GetProperty("protocol").GetString() == "tcp"
                && iperfResult.GetProperty("localBytes").GetInt64() > 0
                && iperfResult.GetProperty("peerBytes").GetInt64() > 0,
                "MCP iperf3_run completes a managed TCP throughput test");
            var iperfStatus = await CallAsync(client, host.Endpoint, token, 73, "iperf3_server_status", new { session_id = iperfSessionId });
            Require(iperfStatus.GetProperty("state").GetString() == "运行中"
                && iperfStatus.GetProperty("lastResult").ValueKind == JsonValueKind.Object,
                "MCP iperf3_server_status exposes the last result");
            await CallEmptyAsync(client, host.Endpoint, token, 74, "iperf3_server_stop", new
            {
                session_id = iperfSessionId, request_id = "iperf-server-stop-1"
            });
            var stoppedIperf = await CallErrorAsync(client, host.Endpoint, token, 75, "iperf3_server_status", new { session_id = iperfSessionId });
            Require(stoppedIperf.Contains("SESSION_CLOSED", StringComparison.Ordinal), "MCP iperf3_server_stop releases the managed server");
            await CallEmptyAsync(client, host.Endpoint, token, 15, "terminal_close", new { session_id = terminalId });
            Require(model.RemoteDebug.Sessions.Count == 0, "MCP terminal_close removes the SSH session");

            using (var scanListener = new TcpListener(IPAddress.Loopback, 0))
            {
                scanListener.Start();
                var scanPort = ((IPEndPoint)scanListener.LocalEndpoint).Port;
                var scan = await CallAsync(client, host.Endpoint, token, 35, "probe_tcp_ports", new
                {
                    host = "127.0.0.1", ports = scanPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    timeout_ms = 1000, concurrency = 1, address_family = "ipv4"
                });
                using var scanPeer = await scanListener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Require(scan.GetProperty("scanned").GetInt32() == 1 && scan.GetProperty("open").GetInt32() == 1,
                    "MCP probe_tcp_ports reports the open loopback port");
            }
            var trace = await CallAsync(client, host.Endpoint, token, 36, "probe_trace", new
            {
                host = "127.0.0.1", address_family = "ipv4", max_hops = 1, timeout_ms = 1000, resolve_names = false
            });
            Require(trace.GetProperty("hops").GetArrayLength() == 1,
                "MCP probe_trace returns a bounded route trace");

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var tcpPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            var transportOpen = await CallAsync(client, host.Endpoint, token, 16, "transport_open", new
            {
                protocol = "tcp", mode = "client", local_host = "127.0.0.1", local_port = 0, remote_host = "127.0.0.1", remote_port = tcpPort
            });
            var transportId = transportOpen.GetProperty("sessionId").GetString() ?? throw new InvalidOperationException("transport_open returned no session id");
            using var peer = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
            using var peerStream = peer.GetStream();
            await CallAsync(client, host.Endpoint, token, 17, "transport_write", new { session_id = transportId, data = "ping", encoding = "utf8" });
            var incoming = new byte[4];
            await peerStream.ReadExactlyAsync(incoming);
            Require(Encoding.UTF8.GetString(incoming) == "ping", "MCP transport_write reaches the TCP peer");
            await peerStream.WriteAsync(Encoding.UTF8.GetBytes("pong"));
            var transportPage = await CallAsync(client, host.Endpoint, token, 18, "transport_read", new { session_id = transportId, after_sequence = 0, max_bytes = 4096, wait_ms = 500 });
            var transportChunks = transportPage.GetProperty("chunks").EnumerateArray().ToArray();
            Require(transportChunks.Any(item => item.GetProperty("direction").GetString() == "rx" && item.GetProperty("text").GetString() == "pong"),
                "MCP transport_read receives TCP RX chunks");
            await CallEmptyAsync(client, host.Endpoint, token, 19, "transport_close", new { session_id = transportId });
            Require(model.Sessions.All(item => item.AutomationId != transportId), "MCP transport_close removes the network session");
            var ranges = await CallAsync(client, host.Endpoint, token, 81, "net_list_local_ranges", new { });
            Require(ranges.TryGetProperty("result", out var rangeItems) && rangeItems.ValueKind == JsonValueKind.Array,
                "MCP lists local network ranges");
            var localInfo = await CallAsync(client, host.Endpoint, token, 82, "system_info", new { });
            Require(!string.IsNullOrWhiteSpace(localInfo.GetProperty("machineName").GetString())
                && localInfo.GetProperty("logicalProcessorCount").GetInt32() > 0
                && localInfo.TryGetProperty("adapters", out _) && localInfo.TryGetProperty("disks", out _),
                "MCP system_info returns local hardware and network inventory");
            var device = await CallAsync(client, host.Endpoint, token, 20, "device_status", new { });
            Require(device.TryGetProperty("online", out _) && device.TryGetProperty("localServices", out _) && device.TryGetProperty("mappings", out _),
                "MCP device_status exposes read-only connection-center state");
            var pairs = await CallAsync(client, host.Endpoint, token, 901, "device_virtual_serial_pairs", new { });
            var pairArray = pairs.ValueKind == JsonValueKind.Array ? pairs : pairs.TryGetProperty("result", out var list) ? list : default;
            Require(pairArray.ValueKind == JsonValueKind.Array, "MCP lists com0com serial pairs for mapping workflows");
            var service = await CallAsync(client, host.Endpoint, token, 902, "device_service_set", new
            {
                name = "MCP test service", kind = "tcp", target_host = "127.0.0.1", target_port = 9, enabled = true
            });
            var serviceId = service.GetProperty("id").GetString() ?? throw new InvalidOperationException("device_service_set returned no service id");
            var withService = await CallAsync(client, host.Endpoint, token, 903, "device_status", new { });
            Require(withService.GetProperty("localServices").EnumerateArray().Any(item => item.GetProperty("id").GetString() == serviceId),
                "MCP creates a local shared service through the connection center");
            var deletedService = await CallAsync(client, host.Endpoint, token, 904, "device_service_delete", new { service_id = serviceId });
            Require(deletedService.GetProperty("id").GetString() == serviceId, "MCP device_service_delete returns the removed resource identity");
            var withoutService = await CallAsync(client, host.Endpoint, token, 905, "device_status", new { });
            Require(withoutService.GetProperty("localServices").EnumerateArray().All(item => item.GetProperty("id").GetString() != serviceId),
                "MCP removes a local shared service with stable ownership");
            var approvalError = await CallErrorAsync(client, host.Endpoint, token, 906, "device_approve", new { session_id = "missing-approval", allow = true });
            Require(approvalError.Contains("DEVICE_APPROVAL_NOT_FOUND", StringComparison.Ordinal),
                "MCP returns a stable error when a pending approval is gone");
            var s3Profiles = await CallAsync(client, host.Endpoint, token, 907, "s3_profiles", new { });
            var s3ProfileArray = s3Profiles.ValueKind == JsonValueKind.Array ? s3Profiles : s3Profiles.TryGetProperty("result", out var s3List) ? s3List : default;
            Require(s3ProfileArray.ValueKind == JsonValueKind.Array
                && s3ProfileArray.EnumerateArray().Any(item => item.GetProperty("name").GetString() == "MCP S3"),
                "MCP lists saved S3 profiles without exposing credentials");
            var s3Source = Path.Combine(directory, "s3-source.bin");
            var s3Destination = Path.Combine(directory, "s3-destination.bin");
            var s3Payload = Encoding.UTF8.GetBytes("EmbedDesk MCP S3 transfer payload");
            await File.WriteAllBytesAsync(s3Source, s3Payload);
            var upload = await CallAsync(client, host.Endpoint, token, 908, "s3_upload_start", new
            {
                profile_name = "MCP S3", bucket = "sample-bucket", key = "mcp/upload.bin",
                local_path = s3Source, request_id = "s3-upload-once"
            });
            var uploadTaskId = upload.GetProperty("taskId").GetString() ?? throw new InvalidOperationException("s3_upload_start returned no task id");
            var uploadStatus = await WaitForS3TaskAsync(client, host.Endpoint, token, uploadTaskId, 909);
            Require(uploadStatus.GetProperty("state").GetString() == "completed",
                "MCP S3 upload task completes through the stored profile");
            var replayUpload = await CallAsync(client, host.Endpoint, token, 909, "s3_upload_start", new
            {
                profile_name = "MCP S3", bucket = "sample-bucket", key = "mcp/upload.bin",
                local_path = s3Source, request_id = "s3-upload-once"
            });
            Require(replayUpload.GetProperty("taskId").GetString() == uploadTaskId && replayUpload.GetProperty("replayed").GetBoolean(),
                "MCP S3 request_id reuses the existing upload task");
            var listed = await CallAsync(client, host.Endpoint, token, 910, "s3_list_objects", new
            {
                profile_name = "MCP S3", bucket = "sample-bucket", prefix = "mcp/"
            });
            Require(listed.GetProperty("entries").EnumerateArray().Any(item => item.GetProperty("key").GetString() == "mcp/upload.bin"),
                "MCP S3 list_objects returns the uploaded object");
            var download = await CallAsync(client, host.Endpoint, token, 911, "s3_download_start", new
            {
                profile_name = "MCP S3", bucket = "sample-bucket", key = "mcp/upload.bin",
                local_path = s3Destination, request_id = "s3-download-once"
            });
            var downloadTaskId = download.GetProperty("taskId").GetString() ?? throw new InvalidOperationException("s3_download_start returned no task id");
            var downloadStatus = await WaitForS3TaskAsync(client, host.Endpoint, token, downloadTaskId, 912);
            Require(downloadStatus.GetProperty("state").GetString() == "completed"
                && (await File.ReadAllBytesAsync(s3Destination)).SequenceEqual(s3Payload),
                "MCP S3 download task completes and preserves the object bytes");
            var deleted = await CallAsync(client, host.Endpoint, token, 913, "s3_delete", new
            {
                profile_name = "MCP S3", bucket = "sample-bucket", key = "mcp/upload.bin", request_id = "s3-delete-once"
            });
            Require(deleted.GetProperty("key").GetString() == "mcp/upload.bin",
                "MCP S3 delete uses high-risk mode and returns the deleted key");
            var s3TaskError = await CallErrorAsync(client, host.Endpoint, token, 914, "s3_task_status", new { task_id = "missing-s3-task" });
            Require(s3TaskError.Contains("S3_TASK_NOT_FOUND", StringComparison.Ordinal),
                "MCP returns a stable error for missing S3 transfer tasks");
            var downloadDirectory = Path.Combine(directory, "downloads");
            var addedDownload = await CallAsync(client, host.Endpoint, token, 915, "download_add", new
            {
                urls = new[] { downloadServer.Address("mcp-download.bin").AbsoluteUri }, directory = downloadDirectory,
                connections = 1, request_id = "download-once"
            });
            var managerDownloadTaskId = addedDownload.GetProperty("tasks")[0].GetProperty("taskId").GetString()
                ?? throw new InvalidOperationException("download_add returned no task id");
            var completedDownload = await WaitForDownloadAsync(client, host.Endpoint, token, managerDownloadTaskId, 916);
            var downloadPath = completedDownload.GetProperty("destination").GetString() ?? throw new InvalidOperationException("download task returned no destination");
            Require(completedDownload.GetProperty("status").GetString() == "completed"
                && (await File.ReadAllBytesAsync(downloadPath)).SequenceEqual(downloadServer.Data),
                "MCP download_add controls the visible download manager and publishes complete bytes");
            var replayedDownload = await CallAsync(client, host.Endpoint, token, 917, "download_add", new
            {
                urls = new[] { downloadServer.Address("mcp-download.bin").AbsoluteUri }, directory = downloadDirectory,
                connections = 1, request_id = "download-once"
            });
            Require(replayedDownload.GetProperty("replayed").GetBoolean()
                && replayedDownload.GetProperty("tasks")[0].GetProperty("taskId").GetString() == managerDownloadTaskId,
                "MCP download request_id reuses the existing download tasks");
            var clearedDownloads = await CallAsync(client, host.Endpoint, token, 918, "download_clear_finished", new { });
            Require(clearedDownloads.GetProperty("removed").GetInt32() >= 1,
                "MCP download_clear_finished removes terminal download records");
        }
        finally
        {
            desktopHost.Close();
            await host.DisposeAsync();
            await automation.DisposeAsync();
            foreach (var window in Application.Current.Windows.OfType<DownloadManagerWindow>().ToArray()) window.Close();
            await model.DisposeAsync();
            try { Directory.Delete(directory, true); } catch { }
        }
    }
    private static async Task<JsonElement> WaitForDownloadAsync(HttpClient client, string endpoint, string token,
        string taskId, int requestId)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            await Task.Delay(25);
            var list = await CallAsync(client, endpoint, token, requestId, "download_list", new { });
            var tasks = list.ValueKind == JsonValueKind.Array ? list
                : list.TryGetProperty("result", out var result) ? result : default;
            if (tasks.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("download_list returned no task array.");
            var task = tasks.EnumerateArray().FirstOrDefault(item =>
                item.GetProperty("taskId").GetString() == taskId);
            if (task.ValueKind == JsonValueKind.Object)
            {
                var state = task.GetProperty("status").GetString();
                if (state is "completed" or "canceled" or "failed") return task;
            }
        }
        throw new TimeoutException("Download task did not reach a terminal state.");
    }
    private static async Task<JsonElement> WaitForS3TaskAsync(HttpClient client, string endpoint, string token,
        string taskId, int requestId)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            await Task.Delay(50);
            var status = await CallAsync(client, endpoint, token, requestId, "s3_task_status", new { task_id = taskId });
            var state = status.GetProperty("state").GetString();
            if (state is "completed" or "canceled" or "failed") return status;
        }
        throw new TimeoutException("S3 transfer task did not reach a terminal state.");
    }
    private static async Task<JsonElement> CallAsync(HttpClient client, string endpoint, string token, int id, string tool, object arguments)
    {
        var result = await CallResultAsync(client, endpoint, token, id, tool, arguments);
        return result.TryGetProperty("structuredContent", out var structured)
            ? structured.Clone()
            : throw new InvalidOperationException($"MCP {tool} returned no structuredContent.");
    }

    private static async Task<JsonElement> CallResultAsync(HttpClient client, string endpoint, string token, int id, string tool, object arguments)
    {
        var body = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            method = "tools/call",
            @params = new { name = tool, arguments }
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Authorization = new("Bearer", token);
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"MCP {tool} returned {(int)response.StatusCode}: {text}");
        using var document = ParseSse(text);
        var root = document.RootElement;
        if (root.TryGetProperty("error", out var error)) throw new InvalidOperationException(error.ToString());
        var result = root.GetProperty("result");
        if (result.TryGetProperty("isError", out var isError) && isError.GetBoolean()) throw new InvalidOperationException(result.ToString());
        return result.Clone();
    }
    private static async Task<string> CallErrorAsync(HttpClient client, string endpoint, string token, int id, string tool, object arguments)
    {
        var body = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method = "tools/call", @params = new { name = tool, arguments } });
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Authorization = new("Bearer", token);
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"MCP {tool} returned {(int)response.StatusCode}: {text}");
        using var document = ParseSse(text);
        var result = document.RootElement.GetProperty("result");
        if (result.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True) return result.GetRawText();
        throw new InvalidOperationException($"MCP {tool} unexpectedly succeeded: {text}");
    }
    private static async Task CallEmptyAsync(HttpClient client, string endpoint, string token, int id, string tool, object arguments)
    {
        var body = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method = "tools/call", @params = new { name = tool, arguments } });
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Authorization = new("Bearer", token);
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"MCP {tool} returned {(int)response.StatusCode}: {text}");
        using var document = ParseSse(text);
        if (document.RootElement.TryGetProperty("error", out var error)) throw new InvalidOperationException(error.ToString());
    }

    private static JsonDocument ParseSse(string text)
    {
        var data = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith("data:", StringComparison.Ordinal))
            .Select(line => line[5..].Trim())
            .LastOrDefault() ?? throw new InvalidDataException("No SSE data found: " + text);
        return JsonDocument.Parse(data);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class VncMcpFixture : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _worker;
        public VncMcpFixture()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _worker = RunAsync(_stop.Token);
        }

        public int Port { get; }
        public ConcurrentQueue<(uint Keysym, bool Down)> Keys { get; } = new();
        public ConcurrentQueue<(int X, int Y, byte Buttons)> Pointers { get; } = new();

        private async Task RunAsync(CancellationToken token)
        {
            try
            {
                using var peer = await _listener.AcceptTcpClientAsync(token);
                using var stream = peer.GetStream();
                async Task<byte[]> ReadAsync(int count)
                {
                    var data = new byte[count];
                    await stream.ReadExactlyAsync(data, token);
                    return data;
                }
                async Task WriteAsync(byte[] data) => await stream.WriteAsync(data, token);

                await WriteAsync(Encoding.ASCII.GetBytes("RFB 003.008\n"));
                _ = await ReadAsync(12);
                await WriteAsync([1, 1]);
                _ = await ReadAsync(1);
                await WriteAsync([0, 0, 0, 0]);
                _ = await ReadAsync(1);
                var name = Encoding.UTF8.GetBytes("EmbedDesk MCP VNC");
                var init = new byte[24 + name.Length];
                BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(0), 64);
                BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(2), 48);
                BinaryPrimitives.WriteUInt32BigEndian(init.AsSpan(20), (uint)name.Length);
                name.CopyTo(init, 24);
                await WriteAsync(init);
                _ = await ReadAsync(20);
                var encodings = await ReadAsync(4);
                _ = await ReadAsync(BinaryPrimitives.ReadUInt16BigEndian(encodings.AsSpan(2)) * 4);

                var sent = false;
                while (!token.IsCancellationRequested)
                {
                    var type = (await ReadAsync(1))[0];
                    if (type == 3)
                    {
                        _ = await ReadAsync(9);
                        if (sent) continue;
                        var frame = new byte[16 + 64 * 48 * 4];
                        frame[0] = 0;
                        frame[3] = 1;
                        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(8), 64);
                        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(10), 48);
                        for (var y = 0; y < 48; y++)
                        for (var x = 0; x < 64; x++)
                        {
                            var offset = 16 + (y * 64 + x) * 4;
                            frame[offset] = (byte)(40 + y);
                            frame[offset + 1] = (byte)(80 + x);
                            frame[offset + 2] = 35;
                        }
                        await WriteAsync(frame);
                        sent = true;
                    }
                    else if (type == 4)
                    {
                        var key = await ReadAsync(7);
                        Keys.Enqueue((BinaryPrimitives.ReadUInt32BigEndian(key.AsSpan(3)), key[0] != 0));
                    }
                    else if (type == 5)
                    {
                        var pointer = await ReadAsync(5);
                        Pointers.Enqueue((BinaryPrimitives.ReadUInt16BigEndian(pointer.AsSpan(1)),
                            BinaryPrimitives.ReadUInt16BigEndian(pointer.AsSpan(3)), pointer[0]));
                    }
                    else if (type == 6)
                    {
                        var header = await ReadAsync(7);
                        _ = await ReadAsync((int)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(3)));
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try { await _worker; } catch { }
            _stop.Dispose();
        }
    }
    private static void Require(bool value, string description)
    {
        if (!value) throw new InvalidOperationException(description);
        Console.WriteLine($"PASS {description}");
    }
}

