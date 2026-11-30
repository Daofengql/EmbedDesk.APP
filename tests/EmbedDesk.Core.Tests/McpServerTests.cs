using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EmbedDesk.Mcp;
using ModelContextProtocol.Client;
using Xunit;

namespace EmbedDesk.Core.Tests;

public sealed class McpServerTests
{
    [Fact]
    public async Task Server_initializes_lists_filtered_tools_and_rejects_missing_token()
    {
        var port = FreePort();
        var token = new string('t', 48);
        var settings = new McpServerSettings { Enabled = true, Port = port, AllowSerialWrites = false, AllowTransportWrites = false };
        await using var host = new McpServerHost(new FakeAutomationHost(), settings, token);
        await host.StartAsync();
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        var unauthorized = await PostAsync(client, host.Endpoint, null,
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-11-25\",\"capabilities\":{},\"clientInfo\":{\"name\":\"test\",\"version\":\"1\"}}}");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        var initialize = await PostAsync(client, host.Endpoint, token,
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-11-25\",\"capabilities\":{},\"clientInfo\":{\"name\":\"test\",\"version\":\"1\"}}}");
        Assert.Equal(HttpStatusCode.OK, initialize.StatusCode);
        using var initializeJson = ParseSse(await initialize.Content.ReadAsStringAsync());
        Assert.Equal("EmbedDesk", initializeJson.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());

        var list = await PostAsync(client, host.Endpoint, token,
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\",\"params\":{}}");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using var listJson = ParseSse(await list.Content.ReadAsStringAsync());
        var tools = listJson.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(item => item.GetProperty("name").GetString()).ToList();
        Assert.Contains("app_status", tools);
        Assert.Contains("serial_read", tools);
        Assert.Contains("terminal_profiles", tools);
        Assert.Contains("mqtt_open", tools);
        Assert.DoesNotContain("mqtt_publish", tools);
        Assert.DoesNotContain("serial_write", tools);
        Assert.DoesNotContain("remote_fs_write_text", tools);
        Assert.DoesNotContain("probe_tcp_ports", tools);
        Assert.DoesNotContain("serial_force_open", tools);
        Assert.DoesNotContain("hosts_apply", tools);
        Assert.DoesNotContain("media_write_image", tools);
        Assert.DoesNotContain("desktop_screenshot", tools);
        Assert.DoesNotContain("desktop_pointer", tools);
        Assert.DoesNotContain("iperf3_run", tools);
        Assert.DoesNotContain("net_discover_local", tools);
        Assert.DoesNotContain("system_info", tools);
        Assert.DoesNotContain("device_start", tools);
        Assert.DoesNotContain("s3_profiles", tools);
        Assert.DoesNotContain("download_add", tools);
        Assert.DoesNotContain("lan_files_status", tools);
        Assert.DoesNotContain("pid_open", tools);
        Assert.DoesNotContain("camera_open", tools);
        Assert.DoesNotContain("device_service_set", tools);

        var call = await PostAsync(client, host.Endpoint, token,
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"app_status\",\"arguments\":{}}}");
        Assert.Equal(HttpStatusCode.OK, call.StatusCode);
        using var callJson = ParseSse(await call.Content.ReadAsStringAsync());
        var structured = callJson.RootElement.GetProperty("result").GetProperty("structuredContent");
        Assert.True(structured.GetProperty("ready").GetBoolean());
    }

    [Fact]
    public async Task High_risk_tools_require_explicit_high_risk_mode()
    {
        var port = FreePort();
        var token = new string('r', 48);
        var settings = new McpServerSettings { Enabled = true, Port = port, AllowTransportWrites = true, AllowRemoteFileWrites = true, AllowHighRiskOperations = true, AllowDeviceControl = true, AllowS3 = true, AllowDownloads = true, AllowLanFiles = true, AllowPidTools = true, AllowCameraTools = true, AllowDesktopScreenshots = true, AllowDesktopInput = true, AllowIperf3 = true, AllowNetworkDiscovery = true, AllowSystemInfo = true, AllowActiveProbes = true };
        await using var host = new McpServerHost(new FakeAutomationHost(), settings, token);
        await host.StartAsync();
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var list = await PostAsync(client, host.Endpoint, token,
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\",\"params\":{}}");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using var json = ParseSse(await list.Content.ReadAsStringAsync());
        var tools = json.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(item => item.GetProperty("name").GetString()).ToList();
        Assert.Contains("serial_force_open", tools);
        Assert.Contains("mapping_set", tools);
        Assert.Contains("device_start", tools);
        Assert.Contains("device_service_set", tools);
        Assert.Contains("device_virtual_serial_pairs", tools);
        Assert.Contains("s3_profiles", tools);
        Assert.Contains("s3_upload_start", tools);
        Assert.Contains("s3_delete", tools);
        Assert.Contains("download_add", tools);
        Assert.Contains("download_list", tools);
        Assert.Contains("lan_files_status", tools);
        Assert.Contains("remote_fs_upload_start", tools);
        Assert.Contains("mqtt_publish", tools);
        Assert.Contains("remote_fs_task_status", tools);
        Assert.Contains("lan_files_start_server", tools);
        Assert.Contains("pid_open", tools);
        Assert.Contains("camera_open", tools);
        Assert.Contains("hosts_apply", tools);
        Assert.Contains("remote_fs_delete", tools);
        Assert.Contains("media_format_fat32", tools);
        Assert.Contains("desktop_screenshot", tools);
        Assert.Contains("desktop_pointer", tools);
        Assert.Contains("desktop_hotkey", tools);
        Assert.Contains("iperf3_run", tools);
        Assert.Contains("iperf3_server_start", tools);
        Assert.Contains("net_discover_local", tools);
        Assert.Contains("net_detect_nat", tools);
        Assert.Contains("system_info", tools);
        Assert.Contains("probe_tls", tools);
        Assert.DoesNotContain("binary_open", tools);
        Assert.DoesNotContain("binary_status", tools);
        Assert.DoesNotContain("binary_read", tools);
        Assert.DoesNotContain("binary_search", tools);
        Assert.DoesNotContain("binary_replace", tools);
        Assert.DoesNotContain("binary_undo", tools);
        Assert.DoesNotContain("binary_redo", tools);
        Assert.DoesNotContain("binary_save", tools);
        Assert.DoesNotContain("binary_close", tools);
        Assert.DoesNotContain("tls_generate_key", tools);
        Assert.DoesNotContain("tls_generate_csr", tools);
        Assert.DoesNotContain("tls_generate_certificate", tools);
        Assert.DoesNotContain("tls_issue_certificate", tools);
        Assert.DoesNotContain("tls_inspect_certificate", tools);
        Assert.DoesNotContain("tls_import_pkcs12", tools);
        Assert.DoesNotContain("tls_export_pkcs12", tools);
    }
    [Fact]
    public async Task Host_origin_and_body_limits_fail_closed()
    {
        var port = FreePort();
        var token = new string('h', 48);
        var settings = new McpServerSettings { Enabled = true, Port = port };
        await using var host = new McpServerHost(new FakeAutomationHost(), settings, token);
        await host.StartAsync();
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var body = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}";

        using var badHostRequest = new HttpRequestMessage(HttpMethod.Post, host.Endpoint) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        badHostRequest.Headers.Host = "attacker.example";
        badHostRequest.Headers.Accept.ParseAdd("application/json");
        badHostRequest.Headers.Accept.ParseAdd("text/event-stream");
        badHostRequest.Headers.Authorization = new("Bearer", token);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(badHostRequest)).StatusCode);

        using var badOriginRequest = new HttpRequestMessage(HttpMethod.Post, host.Endpoint) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        badOriginRequest.Headers.Accept.ParseAdd("application/json");
        badOriginRequest.Headers.Accept.ParseAdd("text/event-stream");
        badOriginRequest.Headers.Authorization = new("Bearer", token);
        badOriginRequest.Headers.Add("Origin", "https://attacker.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(badOriginRequest)).StatusCode);

        using var oversizedRequest = new HttpRequestMessage(HttpMethod.Post, host.Endpoint) { Content = new StringContent(new string('x', 1024 * 1024 + 1), Encoding.UTF8, "application/json") };
        oversizedRequest.Headers.Accept.ParseAdd("application/json");
        oversizedRequest.Headers.Accept.ParseAdd("text/event-stream");
        oversizedRequest.Headers.Authorization = new("Bearer", token);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.SendAsync(oversizedRequest)).StatusCode);
    }
    [Fact]
    public async Task Official_sdk_client_completes_initialize_and_tool_discovery()
    {
        var port = FreePort();
        var token = new string('s', 48);
        var settings = new McpServerSettings { Enabled = true, Port = port };
        await using var host = new McpServerHost(new FakeAutomationHost(), settings, token);
        await host.StartAsync();
        await using var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(host.Endpoint),
            TransportMode = HttpTransportMode.StreamableHttp,
            EnableStandaloneGetStream = true,
            OwnsSession = false,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token }
        });
        await using var client = await McpClient.CreateAsync(transport);
        var tools = await client.ListToolsAsync();
        Assert.Contains(tools, tool => tool.Name == "app_status");
        var result = await client.CallToolAsync("app_status", new Dictionary<string, object?>());
        Assert.NotEqual(true, result.IsError);
    }
    [Fact]
    public async Task Stream_buffer_preserves_cursor_and_reports_overflow()
    {
        var buffer = new McpStreamBuffer(capacityBytes: 16 * 1024);
        var first = buffer.Append(DateTimeOffset.Now, true, Encoding.UTF8.GetBytes("hello"));
        var page = await buffer.ReadAsync("s1", 0, 4096, 0, "connected");
        Assert.Single(page.Chunks);
        Assert.Equal(first.SequenceStart, page.NextSequence);
        Assert.Equal("hello", page.Chunks[0].Text);

        var second = buffer.Append(DateTimeOffset.Now, true, Encoding.UTF8.GetBytes("world"));
        var nextPage = await buffer.ReadAsync("s1", page.NextSequence, 4096, 0, "connected");
        Assert.Single(nextPage.Chunks);
        Assert.Equal(second.SequenceStart, nextPage.Chunks[0].Sequence);
        Assert.Equal("world", nextPage.Chunks[0].Text);

        for (var i = 0; i < 4; i++) buffer.Append(DateTimeOffset.Now, true, new byte[16 * 1024]);
        var overflow = await buffer.ReadAsync("s1", 1, 4096, 0, "connected");
        Assert.True(overflow.Truncated);
        Assert.True(overflow.BufferStartSequence > 1);
    }

    [Fact]
    public async Task Stream_buffer_write_cursor_and_pagination_preserve_every_chunk()
    {
        var buffer = new McpStreamBuffer(capacityBytes: 64 * 1024);
        var write = buffer.Append(DateTimeOffset.Now, false, Encoding.UTF8.GetBytes("cmd\r"));
        Assert.Equal(write.SequenceStart, write.NextSequence);

        // Immediately appended RX chunks after a write must not be skipped by after_sequence = write.NextSequence.
        buffer.Append(DateTimeOffset.Now, true, Encoding.UTF8.GetBytes("rx-1"));
        buffer.Append(DateTimeOffset.Now, true, Encoding.UTF8.GetBytes("rx-2"));
        var rxOnly = await buffer.ReadAsync("s1", write.NextSequence, 4096, 0, "connected");
        Assert.Equal(2, rxOnly.Chunks.Count);
        Assert.Equal(["rx-1", "rx-2"], rxOnly.Chunks.Select(chunk => chunk.Text).ToArray());

        // Paginated reads with a small maxBytes budget must return every chunk across page boundaries.
        var pageBuffer = new McpStreamBuffer(capacityBytes: 64 * 1024);
        for (var i = 0; i < 5; i++)
            pageBuffer.Append(DateTimeOffset.Now, true, new byte[1024]);

        var cursor = 0L;
        var seen = new List<long>();
        while (true)
        {
            var page = await pageBuffer.ReadAsync("s2", cursor, 2048, 0, "connected");
            seen.AddRange(page.Chunks.Select(chunk => chunk.Sequence));
            cursor = page.NextSequence;
            if (!page.HasMore) break;
        }
        Assert.Equal([1L, 2L, 3L, 4L, 5L], seen);

        var empty = pageBuffer.Append(DateTimeOffset.Now, false, ReadOnlyMemory<byte>.Empty);
        Assert.Equal((5L, 5L), empty);
    }

    [Fact]
    public async Task Stream_buffer_wait_wakes_on_append_and_honors_cancellation()
    {
        var buffer = new McpStreamBuffer();
        var reader = buffer.ReadAsync("s3", 0, 4096, 5000, "connected");
        await Task.Delay(30);
        buffer.Append(DateTimeOffset.Now, true, Encoding.UTF8.GetBytes("wake"));
        var page = await reader.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Single(page.Chunks);
        Assert.Equal("wake", page.Chunks[0].Text);

        using var cts = new CancellationTokenSource(40);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            buffer.ReadAsync("s3", page.NextSequence, 4096, 5000, "connected", cts.Token));
    }
    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string endpoint, string? token, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (token is not null) request.Headers.Authorization = new("Bearer", token);
        return await client.SendAsync(request);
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

    private sealed class FakeAutomationHost : IMcpAutomationHost
    {
        public Task<McpAppStatus> GetStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(
            new McpAppStatus(true, "test", "http://127.0.0.1/mcp", 1,
                new McpCapabilitySummary(true, false, true, false, false, true, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false), "test"));

        public Task<IReadOnlyList<McpSessionInfo>> ListSessionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<McpSessionInfo>>([]);

        public Task<IReadOnlyList<McpSerialPortInfo>> ListSerialPortsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<McpSerialPortInfo>>([]);
        public Task<McpDeviceStatus> GetDeviceStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(new McpDeviceStatus(false, "offline", 0, [], [], [], []));
        public Task<McpDeviceActionResult> StartDeviceAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDeviceActionResult> StopDeviceAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDeviceActionResult> ApproveDeviceAsync(string sessionId, bool allow, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDeviceActionResult> DisconnectDevicePeerAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDeviceService> SaveDeviceServiceAsync(string? serviceId, string name, string kind, string targetHost, int targetPort, string portName, bool enabled, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDeviceService> DeleteDeviceServiceAsync(string serviceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpVirtualSerialPair>> ListVirtualSerialPairsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<McpVirtualSerialPair>>([]);
        public Task<IReadOnlyList<McpS3Profile>> ListS3ProfilesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<McpS3Profile>>([]);
        public Task<IReadOnlyList<McpS3Bucket>> ListS3BucketsAsync(string profileName, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<McpS3Bucket>>([]);
        public Task<McpS3ObjectPage> ListS3ObjectsAsync(string profileName, string bucket, string prefix, string? continuationToken, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpS3TaskInfo> StartS3DownloadAsync(string profileName, string bucket, string key, string localPath, bool overwrite, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpS3TaskInfo> StartS3UploadAsync(string profileName, string bucket, string key, string localPath, bool overwrite, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpS3TaskInfo> GetS3TaskStatusAsync(string taskId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpS3TaskInfo> CancelS3TaskAsync(string taskId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpS3DeleteResult> DeleteS3ObjectAsync(string profileName, string bucket, string key, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDownloadAddResult> AddDownloadsAsync(IReadOnlyList<string> urls, string directory, int connections, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpDownloadTask>> ListDownloadsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<McpDownloadTask>>([]);
        public Task<McpDownloadTask> PauseDownloadAsync(string taskId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDownloadTask> ResumeDownloadAsync(string taskId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDownloadTask> CancelDownloadAsync(string taskId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDownloadClearResult> ClearFinishedDownloadsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpLanServerInfo> StartLanFileServerAsync(string root, string name, int port, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpLanServerInfo> StopLanFileServerAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpLanServerInfo> GetLanFileServerStatusAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpLanServerDiscovery>> DiscoverLanFileServersAsync(int timeoutMs, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<McpLanServerDiscovery>>([]);
        public Task<IReadOnlyList<McpLanFileEntry>> ListLanFilesAsync(string address, string accessCode, string relativePath, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<McpLanFileEntry>>([]);
        public Task<McpLanTaskInfo> StartLanUploadAsync(string address, string accessCode, string relativePath, string localPath, bool overwrite, int workers, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpLanTaskInfo> StartLanDownloadAsync(string address, string accessCode, string relativePath, string localPath, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpLanTaskInfo> GetLanTaskStatusAsync(string taskId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpLanTaskInfo> CancelLanTaskAsync(string taskId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDebugSessionInfo> OpenPidAsync(string transport, string host, int port, string portName, int baudRate, int dataBits, string parity, string stopBits, string flowControl, string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpPidSnapshot> GetPidSnapshotAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDebugCommandResult> SetPidParametersAsync(string sessionId, int channel, float p, float i, float d, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDebugCommandResult> SetPidTargetAsync(string sessionId, int channel, int target, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDebugCommandResult> SetPidPeriodAsync(string sessionId, int channel, uint period, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDebugCommandResult> ControlPidAsync(string sessionId, int channel, string action, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDebugCommandResult> ClearPidSamplesAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDebugCommandResult> ExportPidCsvAsync(string sessionId, string path, bool includeFiltered, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ClosePidAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDebugSessionInfo> OpenCameraAsync(string transport, string host, int port, string portName, int baudRate, int dataBits, string parity, string stopBits, string flowControl, string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpCameraStatus> GetCameraStatusAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpCameraFrame> CaptureCameraFrameAsync(string sessionId, int device, int waitMs, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDebugRegisterResult> ReadCameraRegisterAsync(string sessionId, int device, uint address, int addressWidth, int valueWidth, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDebugRegisterResult> WriteCameraRegisterAsync(string sessionId, int device, uint address, uint value, int addressWidth, int valueWidth, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CloseCameraAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<McpSessionInfo> OpenSerialAsync(string portName, int baudRate, int dataBits, string parity, string stopBits, string flowControl, bool dtr, bool rts, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpReadPage> ReadSerialAsync(string sessionId, long afterSequence, int maxBytes, int waitMs, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpWriteResult> WriteSerialAsync(string sessionId, string data, string encoding, bool appendCrLf, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetSerialControlLinesAsync(string sessionId, bool dtr, bool rts, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CloseSerialAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpSessionInfo> OpenTransportAsync(string protocol, string mode, string localHost, int localPort, string remoteHost, int remotePort, bool autoReconnect, bool lockFirstUdpPeer, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpReadPage> ReadTransportAsync(string sessionId, long afterSequence, int maxBytes, int waitMs, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpWriteResult> WriteTransportAsync(string sessionId, string data, string encoding, string? remoteEndpoint, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CloseTransportAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpSessionInfo> OpenMqttAsync(string host, int port, string clientId, string username, string password, bool useTls, string caCertificatePath, string clientCertificatePath, string clientCertificatePassword, IReadOnlyList<McpMqttSubscription> subscriptions, string publishTopic, int qualityOfService, bool retain, bool cleanSession, int keepAliveSeconds, int protocolVersion, string willTopic, string willPayload, int willQualityOfService, bool willRetain, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpMqttSubscription>> ListMqttSubscriptionsAsync(string sessionId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<McpMqttSubscription>>([]);
        public Task<IReadOnlyList<McpMqttSubscription>> SubscribeMqttAsync(string sessionId, IReadOnlyList<McpMqttSubscription> subscriptions, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpMqttSubscription>> UnsubscribeMqttAsync(string sessionId, IReadOnlyList<string> topics, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpMqttPublishResult> PublishMqttAsync(string sessionId, string topic, string data, string encoding, int qualityOfService, bool retain, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpTerminalProfile>> ListTerminalProfilesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<McpTerminalProfile>>([]);
        public Task<McpLogPage> ReadLogsAsync(long afterSequence, int limit, string? category, string? kind, string? search, CancellationToken cancellationToken = default) => Task.FromResult(new McpLogPage(afterSequence, afterSequence, false, []));
        public Task<McpLogClearResult> ClearLogsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new McpLogClearResult(0, 0));
        public Task<IReadOnlyList<McpRemoteProfile>> ListRemoteProfilesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<McpRemoteProfile>>([]);
        public Task<McpRemoteProfile> SaveRemoteProfileAsync(string name, string protocol, string host, int port, string username, bool acceptUnknownHostKey, string authenticationMode, string privateKeyPath, string s3Region, string s3Bucket, string? existingName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpRemoteProfile> DeleteRemoteProfileAsync(string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpCredentialPromptResult> PromptRemoteCredentialAsync(string name, string credentialKind, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListSshKeysAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<McpSshKeyChange> AddSshKeyAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpSshKeyChange> RemoveSshKeyAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpStcpTunnel>> ListStcpTunnelsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<McpStcpTunnel>>([]);
        public Task<McpStcpTunnelSaveResult> SaveStcpTunnelAsync(string? profileId, string name, string role, string serverAddress, int serverPort, string serviceName, string targetHost, int targetPort, int localPort, int maxBytesPerSecond, bool enabled, string? secret, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpStcpTunnel> DeleteStcpTunnelAsync(string profileId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpConfigurationExportResult> ExportConfigurationAsync(string path, bool overwrite, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpConfigurationImportResult> ImportConfigurationAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpNetworkPreset>> ListNetworkPresetsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<McpNetworkPreset>>([]);
        public Task<McpNetworkPreset> SaveNetworkPresetAsync(string? presetId, string name, string protocol, string mode, string localHost, int localPort, string clientLocalAddress, string remoteHost, int remotePort, bool autoReconnect, bool treatAsHttp, string mqttTopic, string mqttUsername, bool mqttUseTls, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpNetworkPreset> DeleteNetworkPresetAsync(string presetId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpSerialBridgePreset>> ListSerialBridgePresetsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<McpSerialBridgePreset>>([]);
        public Task<McpSerialBridgePreset> SaveSerialBridgePresetAsync(string? presetId, string name, string host, int port, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpSerialBridgePreset> DeleteSerialBridgePresetAsync(string presetId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpDebugPreset>> ListDebugPresetsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<McpDebugPreset>>([]);
        public Task<McpDebugPreset> SaveDebugPresetAsync(string? presetId, string name, string transport, string host, int port, string portName, int baudRate, int dataBits, string parity, string stopBits, string flowControl, string localHost, int localPort, int timeoutMilliseconds, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDebugPreset> DeleteDebugPresetAsync(string presetId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpRecordingSource>> ListRecordingSourcesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<McpRecordingSource>>([]);
        public Task<McpRecordingTask> StartRecordingAsync(string sessionId, string path, bool overwrite, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpRecordingTask> StopRecordingAsync(string taskId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpRecordingTask> GetRecordingStatusAsync(string taskId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpRecordingInfo> InspectRecordingAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpRecordingTask> ExportRecordingSourceAsync(string sessionId, string path, bool overwrite, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpRecordingTask> ReplayRecordingAsync(string path, string? targetSessionId, double speed, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpRecordingTask> CancelRecordingTaskAsync(string taskId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpSessionInfo> OpenTerminalAsync(string profileName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpReadPage> ReadTerminalAsync(string sessionId, long afterSequence, int maxBytes, int waitMs, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpWriteResult> WriteTerminalAsync(string sessionId, string text, bool appendNewLine, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ResizeTerminalAsync(string sessionId, int columns, int rows, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CloseTerminalAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpRemoteCommandResult> ExecuteRemoteCommandAsync(string sessionId, string command, int timeoutMs, int maxOutputBytes, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpRemoteFileEntry>> ListRemoteFilesAsync(string sessionId, string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpRemoteTextFile> ReadRemoteTextFileAsync(string sessionId, string path, int maxBytes, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpRemoteFileWriteResult> WriteRemoteTextFileAsync(string sessionId, string path, string text, string encoding, bool overwrite, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpRemoteDirectoryResult> CreateRemoteDirectoryAsync(string sessionId, string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpRemoteTransferTask> StartRemoteFileUploadAsync(string sessionId, string localPath, string remotePath, bool overwrite, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpRemoteTransferTask> StartRemoteFileDownloadAsync(string sessionId, string remotePath, string localPath, bool overwrite, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpRemoteTransferTask> GetRemoteFileTaskStatusAsync(string taskId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpRemoteTransferTask> CancelRemoteFileTaskAsync(string taskId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpSerialForceOpenResult> ForceOpenSerialAsync(string portName, int baudRate, int dataBits, string parity, string stopBits, string flowControl, bool dtr, bool rts, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpMappingRuleInfo>> ListMappingsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<McpMappingRuleInfo>>([]);
        public Task<McpMappingRuleInfo> SetMappingAsync(string deviceId, string serviceId, string kind, int localPort, string virtualPort, string bridgePort, bool enabled, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteMappingAsync(string ruleId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpHostsStatus> GetHostsStatusAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpHostsProfiles> ListHostsProfilesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpHostsProfiles> SaveHostsProfileAsync(string name, IReadOnlyList<McpHostsRule> rules, bool select, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpHostsProfiles> DeleteHostsProfileAsync(string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpHostsConfigurationResult> ExportHostsProfilesAsync(string path, bool overwrite, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpHostsConfigurationResult> ImportHostsProfilesAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpHostsBackup>> ListHostsBackupsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpHostsRestoreResult> RestoreHostsBackupAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpHostsApplyResult> ApplyHostsAsync(IReadOnlyList<McpHostsRule> rules, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpHostsApplyResult> RemoveHostsAsync(string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpRemotePathResult> DeleteRemotePathAsync(string sessionId, string path, bool directory, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpRemotePathResult> RenameRemotePathAsync(string sessionId, string sourcePath, string destinationPath, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpMediaDisk>> ListRemovableMediaAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpMediaWriteResult> WriteRemovableMediaImageAsync(string imagePath, int diskIndex, string expectedUniqueId, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpMediaFormatResult> FormatRemovableMediaAsync(int diskIndex, string expectedUniqueId, string label, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpDesktopProfile>> ListDesktopProfilesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<McpDesktopProfile>>([]);
        public Task<McpSessionInfo> OpenDesktopAsync(string profileName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDesktopScreenshot> CaptureDesktopScreenshotAsync(string sessionId, long afterFrameSequence, int waitMs, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDesktopInputResult> DesktopPointerAsync(string sessionId, int x, int y, string action, string button, int amount, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDesktopInputResult> DesktopKeyAsync(string sessionId, string key, string action, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDesktopInputResult> DesktopHotkeyAsync(string sessionId, IReadOnlyList<string> keys, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDesktopInputResult> DesktopTextAsync(string sessionId, string text, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CloseDesktopAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpIperf3Result> RunIperf3Async(string host, int port, int seconds, bool reverse, bool udp, int blockBytes, long bandwidthBps, int timeoutMs, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpSessionInfo> StartIperf3ServerAsync(string listenAddress, int port, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpIperf3ServerStatus> GetIperf3ServerStatusAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task StopIperf3ServerAsync(string sessionId, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<McpNetworkRange>> ListNetworkRangesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<McpNetworkRange>>([]);
        public Task<McpNetworkDiscoveryResult> DiscoverNetworkAsync(string localAddress, int concurrency, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpNatResult> DetectNatAsync(IReadOnlyList<string> servers, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpUpnpDevice>> DiscoverUpnpAsync(string searchTarget, int durationMs, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<McpUpnpDevice>>([]);
        public Task<McpLocalSystemInfo> GetLocalSystemInfoAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpProbeResult> ProbePingAsync(string host, int? tcpPort, string addressFamily, string? localAddress, int packetSize, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpPortScanResult> ScanTcpPortsAsync(string host, string ports, int timeoutMs, int concurrency, string addressFamily, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpTraceResult> TraceRouteAsync(string host, string addressFamily, int maxHops, int timeoutMs, bool resolveNames, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDnsResult> QueryDnsAsync(string query, string recordType, string server, int port, bool useTcp, bool useHttps, int timeoutMs, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpTlsResult> InspectTlsAsync(string host, int port, string? serverName, int timeoutMs, bool checkRevocation, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
