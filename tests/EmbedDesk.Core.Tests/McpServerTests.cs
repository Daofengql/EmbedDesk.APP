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
        Assert.DoesNotContain("serial_write", tools);
        Assert.DoesNotContain("remote_fs_write_text", tools);
        Assert.DoesNotContain("probe_tcp_ports", tools);
        Assert.DoesNotContain("serial_force_open", tools);
        Assert.DoesNotContain("hosts_apply", tools);
        Assert.DoesNotContain("media_write_image", tools);
        Assert.DoesNotContain("desktop_screenshot", tools);
        Assert.DoesNotContain("desktop_pointer", tools);
        Assert.DoesNotContain("iperf3_run", tools);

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
        var settings = new McpServerSettings { Enabled = true, Port = port, AllowRemoteFileWrites = true, AllowHighRiskOperations = true, AllowDesktopScreenshots = true, AllowDesktopInput = true, AllowIperf3 = true };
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
        Assert.Contains("hosts_apply", tools);
        Assert.Contains("remote_fs_delete", tools);
        Assert.Contains("media_format_fat32", tools);
        Assert.Contains("desktop_screenshot", tools);
        Assert.Contains("desktop_pointer", tools);
        Assert.Contains("desktop_hotkey", tools);
        Assert.Contains("iperf3_run", tools);
        Assert.Contains("iperf3_server_start", tools);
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
        Assert.True(page.NextSequence > first.SequenceStart);
        Assert.Equal("hello", page.Chunks[0].Text);

        for (var i = 0; i < 4; i++) buffer.Append(DateTimeOffset.Now, true, new byte[16 * 1024]);
        var overflow = await buffer.ReadAsync("s1", 1, 4096, 0, "connected");
        Assert.True(overflow.Truncated);
        Assert.True(overflow.BufferStartSequence > 1);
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
                new McpCapabilitySummary(true, false, true, false, true, false, false, false, false, false, false, false, false, false), "test"));

        public Task<IReadOnlyList<McpSessionInfo>> ListSessionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<McpSessionInfo>>([]);

        public Task<IReadOnlyList<McpSerialPortInfo>> ListSerialPortsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<McpSerialPortInfo>>([]);
        public Task<McpDeviceStatus> GetDeviceStatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(new McpDeviceStatus(false, "offline", 0, [], [], [], []));

        public Task<McpSessionInfo> OpenSerialAsync(string portName, int baudRate, int dataBits, string parity, string stopBits, string flowControl, bool dtr, bool rts, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpReadPage> ReadSerialAsync(string sessionId, long afterSequence, int maxBytes, int waitMs, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpWriteResult> WriteSerialAsync(string sessionId, string data, string encoding, bool appendCrLf, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetSerialControlLinesAsync(string sessionId, bool dtr, bool rts, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CloseSerialAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpSessionInfo> OpenTransportAsync(string protocol, string mode, string localHost, int localPort, string remoteHost, int remotePort, bool autoReconnect, bool lockFirstUdpPeer, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpReadPage> ReadTransportAsync(string sessionId, long afterSequence, int maxBytes, int waitMs, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpWriteResult> WriteTransportAsync(string sessionId, string data, string encoding, string? remoteEndpoint, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CloseTransportAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpTerminalProfile>> ListTerminalProfilesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<McpTerminalProfile>>([]);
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
        public Task<McpSerialForceOpenResult> ForceOpenSerialAsync(string portName, int baudRate, int dataBits, string parity, string stopBits, string flowControl, bool dtr, bool rts, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpMappingRuleInfo>> ListMappingsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<McpMappingRuleInfo>>([]);
        public Task<McpMappingRuleInfo> SetMappingAsync(string deviceId, string serviceId, string kind, int localPort, bool enabled, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteMappingAsync(string ruleId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpHostsStatus> GetHostsStatusAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpHostsApplyResult> ApplyHostsAsync(IReadOnlyList<McpHostsRule> rules, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpHostsApplyResult> RemoveHostsAsync(string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpRemotePathResult> DeleteRemotePathAsync(string sessionId, string path, bool directory, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpRemotePathResult> RenameRemotePathAsync(string sessionId, string sourcePath, string destinationPath, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<McpMediaDisk>> ListRemovableMediaAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpMediaWriteResult> WriteRemovableMediaImageAsync(string imagePath, int diskIndex, string expectedUniqueId, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpMediaFormatResult> FormatRemovableMediaAsync(int diskIndex, string expectedUniqueId, string label, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();        public Task<IReadOnlyList<McpDesktopProfile>> ListDesktopProfilesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<McpDesktopProfile>>([]);
        public Task<McpSessionInfo> OpenDesktopAsync(string profileName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDesktopScreenshot> CaptureDesktopScreenshotAsync(string sessionId, long afterFrameSequence, int waitMs, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDesktopInputResult> DesktopPointerAsync(string sessionId, int x, int y, string action, string button, int amount, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDesktopInputResult> DesktopKeyAsync(string sessionId, string key, string action, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDesktopInputResult> DesktopHotkeyAsync(string sessionId, IReadOnlyList<string> keys, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDesktopInputResult> DesktopTextAsync(string sessionId, string text, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CloseDesktopAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();        public Task<McpIperf3Result> RunIperf3Async(string host, int port, int seconds, bool reverse, bool udp, int blockBytes, long bandwidthBps, int timeoutMs, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpSessionInfo> StartIperf3ServerAsync(string listenAddress, int port, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpIperf3ServerStatus> GetIperf3ServerStatusAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task StopIperf3ServerAsync(string sessionId, string? requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();        public Task<McpProbeResult> ProbePingAsync(string host, int? tcpPort, string addressFamily, string? localAddress, int packetSize, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpPortScanResult> ScanTcpPortsAsync(string host, string ports, int timeoutMs, int concurrency, string addressFamily, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpTraceResult> TraceRouteAsync(string host, string addressFamily, int maxHops, int timeoutMs, bool resolveNames, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpDnsResult> QueryDnsAsync(string query, string recordType, string server, int port, bool useTcp, bool useHttps, int timeoutMs, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<McpTlsResult> InspectTlsAsync(string host, int port, string? serverName, int timeoutMs, bool checkRevocation, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}