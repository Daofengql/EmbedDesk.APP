namespace EmbedDesk.Mcp;

/// <summary>
/// Provider-neutral automation boundary used by the MCP adapter. Implementations may be
/// backed by the live WPF workspace or by a headless test host.
/// </summary>
public interface IMcpAutomationHost : IAsyncDisposable
{
    Task<McpAppStatus> GetStatusAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<McpSessionInfo>> ListSessionsAsync(CancellationToken cancellationToken = default);
    Task<McpDeviceStatus> GetDeviceStatusAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<McpSerialPortInfo>> ListSerialPortsAsync(CancellationToken cancellationToken = default);
    Task<McpSessionInfo> OpenSerialAsync(
        string portName, int baudRate, int dataBits, string parity, string stopBits, string flowControl,
        bool dtr, bool rts, CancellationToken cancellationToken = default);
    Task<McpReadPage> ReadSerialAsync(
        string sessionId, long afterSequence, int maxBytes, int waitMs,
        CancellationToken cancellationToken = default);
    Task<McpWriteResult> WriteSerialAsync(
        string sessionId, string data, string encoding, bool appendCrLf, string? requestId,
        CancellationToken cancellationToken = default);
    Task SetSerialControlLinesAsync(
        string sessionId, bool dtr, bool rts, CancellationToken cancellationToken = default);
    Task CloseSerialAsync(string sessionId, CancellationToken cancellationToken = default);

    Task<McpSessionInfo> OpenTransportAsync(
        string protocol, string mode, string localHost, int localPort,
        string remoteHost, int remotePort, bool autoReconnect, bool lockFirstUdpPeer,
        CancellationToken cancellationToken = default);
    Task<McpReadPage> ReadTransportAsync(
        string sessionId, long afterSequence, int maxBytes, int waitMs,
        CancellationToken cancellationToken = default);
    Task<McpWriteResult> WriteTransportAsync(
        string sessionId, string data, string encoding, string? remoteEndpoint, string? requestId,
        CancellationToken cancellationToken = default);
    Task CloseTransportAsync(string sessionId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<McpTerminalProfile>> ListTerminalProfilesAsync(CancellationToken cancellationToken = default);
    Task<McpSessionInfo> OpenTerminalAsync(
        string profileName, CancellationToken cancellationToken = default);
    Task<McpReadPage> ReadTerminalAsync(
        string sessionId, long afterSequence, int maxBytes, int waitMs,
        CancellationToken cancellationToken = default);
    Task<McpWriteResult> WriteTerminalAsync(
        string sessionId, string text, bool appendNewLine, string? requestId,
        CancellationToken cancellationToken = default);
    Task ResizeTerminalAsync(
        string sessionId, int columns, int rows, CancellationToken cancellationToken = default);
    Task CloseTerminalAsync(string sessionId, CancellationToken cancellationToken = default);
    Task<McpRemoteCommandResult> ExecuteRemoteCommandAsync(
        string sessionId, string command, int timeoutMs, int maxOutputBytes,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<McpRemoteFileEntry>> ListRemoteFilesAsync(
        string sessionId, string path, CancellationToken cancellationToken = default);
    Task<McpRemoteTextFile> ReadRemoteTextFileAsync(
        string sessionId, string path, int maxBytes, CancellationToken cancellationToken = default);
    Task<McpRemoteFileWriteResult> WriteRemoteTextFileAsync(
        string sessionId, string path, string text, string encoding, bool overwrite, string? requestId,
        CancellationToken cancellationToken = default);
    Task<McpRemoteDirectoryResult> CreateRemoteDirectoryAsync(
        string sessionId, string path, CancellationToken cancellationToken = default);

    Task<McpSerialForceOpenResult> ForceOpenSerialAsync(
        string portName, int baudRate, int dataBits, string parity, string stopBits, string flowControl,
        bool dtr, bool rts, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<McpMappingRuleInfo>> ListMappingsAsync(CancellationToken cancellationToken = default);
    Task<McpMappingRuleInfo> SetMappingAsync(
        string deviceId, string serviceId, string kind, int localPort, bool enabled,
        CancellationToken cancellationToken = default);
    Task DeleteMappingAsync(string ruleId, CancellationToken cancellationToken = default);

    Task<McpHostsStatus> GetHostsStatusAsync(CancellationToken cancellationToken = default);
    Task<McpHostsApplyResult> ApplyHostsAsync(
        IReadOnlyList<McpHostsRule> rules, string? requestId, CancellationToken cancellationToken = default);
    Task<McpHostsApplyResult> RemoveHostsAsync(string? requestId, CancellationToken cancellationToken = default);

    Task<McpRemotePathResult> DeleteRemotePathAsync(
        string sessionId, string path, bool directory, string? requestId,
        CancellationToken cancellationToken = default);
    Task<McpRemotePathResult> RenameRemotePathAsync(
        string sessionId, string sourcePath, string destinationPath, string? requestId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<McpMediaDisk>> ListRemovableMediaAsync(CancellationToken cancellationToken = default);
    Task<McpMediaWriteResult> WriteRemovableMediaImageAsync(
        string imagePath, int diskIndex, string expectedUniqueId, string? requestId,
        CancellationToken cancellationToken = default);
    Task<McpMediaFormatResult> FormatRemovableMediaAsync(
        int diskIndex, string expectedUniqueId, string label, string? requestId,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<McpDesktopProfile>> ListDesktopProfilesAsync(CancellationToken cancellationToken = default);
    Task<McpSessionInfo> OpenDesktopAsync(string profileName, CancellationToken cancellationToken = default);
    Task<McpDesktopScreenshot> CaptureDesktopScreenshotAsync(
        string sessionId, long afterFrameSequence, int waitMs, CancellationToken cancellationToken = default);
    Task<McpDesktopInputResult> DesktopPointerAsync(
        string sessionId, int x, int y, string action, string button, int amount, string? requestId,
        CancellationToken cancellationToken = default);
    Task<McpDesktopInputResult> DesktopKeyAsync(
        string sessionId, string key, string action, string? requestId, CancellationToken cancellationToken = default);
    Task<McpDesktopInputResult> DesktopHotkeyAsync(
        string sessionId, IReadOnlyList<string> keys, string? requestId, CancellationToken cancellationToken = default);
    Task<McpDesktopInputResult> DesktopTextAsync(
        string sessionId, string text, string? requestId, CancellationToken cancellationToken = default);
    Task CloseDesktopAsync(string sessionId, CancellationToken cancellationToken = default);
    Task<McpIperf3Result> RunIperf3Async(
        string host, int port, int seconds, bool reverse, bool udp, int blockBytes, long bandwidthBps,
        int timeoutMs, CancellationToken cancellationToken = default);
    Task<McpSessionInfo> StartIperf3ServerAsync(
        string listenAddress, int port, string? requestId, CancellationToken cancellationToken = default);
    Task<McpIperf3ServerStatus> GetIperf3ServerStatusAsync(
        string sessionId, CancellationToken cancellationToken = default);
    Task StopIperf3ServerAsync(
        string sessionId, string? requestId, CancellationToken cancellationToken = default);
    Task<McpProbeResult> ProbePingAsync(
        string host, int? tcpPort, string addressFamily, string? localAddress, int packetSize,
        CancellationToken cancellationToken = default);
    Task<McpPortScanResult> ScanTcpPortsAsync(
        string host, string ports, int timeoutMs, int concurrency, string addressFamily,
        CancellationToken cancellationToken = default);
    Task<McpTraceResult> TraceRouteAsync(
        string host, string addressFamily, int maxHops, int timeoutMs, bool resolveNames,
        CancellationToken cancellationToken = default);
    Task<McpDnsResult> QueryDnsAsync(
        string query, string recordType, string server, int port, bool useTcp, bool useHttps,
        int timeoutMs, CancellationToken cancellationToken = default);
    Task<McpTlsResult> InspectTlsAsync(
        string host, int port, string? serverName, int timeoutMs, bool checkRevocation,
        CancellationToken cancellationToken = default);
}