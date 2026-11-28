using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows;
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
            AllowTransportWrites = true, AllowTerminalWrites = true,
            AllowRemoteExec = true, AllowRemoteFiles = true, AllowRemoteFileWrites = true, AllowActiveProbes = true, AllowHighRiskOperations = true
        };
        await model.InitializeAsync();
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
            var device = await CallAsync(client, host.Endpoint, token, 20, "device_status", new { });
            Require(device.TryGetProperty("online", out _) && device.TryGetProperty("localServices", out _) && device.TryGetProperty("mappings", out _),
                "MCP device_status exposes read-only connection-center state");
        }
        finally
        {
            await host.DisposeAsync();
            await automation.DisposeAsync();
            await model.DisposeAsync();
            try { Directory.Delete(directory, true); } catch { }
        }
    }
    private static async Task<JsonElement> CallAsync(HttpClient client, string endpoint, string token, int id, string tool, object arguments)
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
        return result.GetProperty("structuredContent").Clone();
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

    private static void Require(bool value, string description)
    {
        if (!value) throw new InvalidOperationException(description);
        Console.WriteLine($"PASS {description}");
    }
}

