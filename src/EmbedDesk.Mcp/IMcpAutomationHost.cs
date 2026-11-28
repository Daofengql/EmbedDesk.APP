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
    Task<McpDeviceActionResult> StartDeviceAsync(CancellationToken cancellationToken = default);
    Task<McpDeviceActionResult> StopDeviceAsync(CancellationToken cancellationToken = default);
    Task<McpDeviceActionResult> ApproveDeviceAsync(string sessionId, bool allow, CancellationToken cancellationToken = default);
    Task<McpDeviceActionResult> DisconnectDevicePeerAsync(string sessionId, CancellationToken cancellationToken = default);
    Task<McpDeviceService> SaveDeviceServiceAsync(string? serviceId, string name, string kind, string targetHost, int targetPort, string portName, bool enabled, CancellationToken cancellationToken = default);
    Task<McpDeviceService> DeleteDeviceServiceAsync(string serviceId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<McpVirtualSerialPair>> ListVirtualSerialPairsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<McpS3Profile>> ListS3ProfilesAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<McpS3Bucket>> ListS3BucketsAsync(string profileName, CancellationToken cancellationToken = default);
    Task<McpS3ObjectPage> ListS3ObjectsAsync(string profileName, string bucket, string prefix,
        string? continuationToken, CancellationToken cancellationToken = default);
    Task<McpS3TaskInfo> StartS3DownloadAsync(string profileName, string bucket, string key,
        string localPath, bool overwrite, string? requestId, CancellationToken cancellationToken = default);
    Task<McpS3TaskInfo> StartS3UploadAsync(string profileName, string bucket, string key,
        string localPath, bool overwrite, string? requestId, CancellationToken cancellationToken = default);
    Task<McpS3TaskInfo> GetS3TaskStatusAsync(string taskId, CancellationToken cancellationToken = default);
    Task<McpS3TaskInfo> CancelS3TaskAsync(string taskId, CancellationToken cancellationToken = default);
    Task<McpS3DeleteResult> DeleteS3ObjectAsync(string profileName, string bucket, string key,
        string? requestId, CancellationToken cancellationToken = default);
    Task<McpDownloadAddResult> AddDownloadsAsync(IReadOnlyList<string> urls, string directory,
        int connections, string? requestId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<McpDownloadTask>> ListDownloadsAsync(CancellationToken cancellationToken = default);
    Task<McpDownloadTask> PauseDownloadAsync(string taskId, CancellationToken cancellationToken = default);
    Task<McpDownloadTask> ResumeDownloadAsync(string taskId, CancellationToken cancellationToken = default);
    Task<McpDownloadTask> CancelDownloadAsync(string taskId, CancellationToken cancellationToken = default);
    Task<McpDownloadClearResult> ClearFinishedDownloadsAsync(CancellationToken cancellationToken = default);
    Task<McpLanServerInfo> StartLanFileServerAsync(string root, string name, int port,
        CancellationToken cancellationToken = default);
    Task<McpLanServerInfo> StopLanFileServerAsync(CancellationToken cancellationToken = default);
    Task<McpLanServerInfo> GetLanFileServerStatusAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<McpLanServerDiscovery>> DiscoverLanFileServersAsync(int timeoutMs,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<McpLanFileEntry>> ListLanFilesAsync(string address, string accessCode,
        string relativePath, CancellationToken cancellationToken = default);
    Task<McpLanTaskInfo> StartLanUploadAsync(string address, string accessCode, string relativePath,
        string localPath, bool overwrite, int workers, string? requestId,
        CancellationToken cancellationToken = default);
    Task<McpLanTaskInfo> StartLanDownloadAsync(string address, string accessCode, string relativePath,
        string localPath, string? requestId, CancellationToken cancellationToken = default);
    Task<McpLanTaskInfo> GetLanTaskStatusAsync(string taskId, CancellationToken cancellationToken = default);
    Task<McpLanTaskInfo> CancelLanTaskAsync(string taskId, CancellationToken cancellationToken = default);
    Task<McpDebugSessionInfo> OpenPidAsync(string transport, string host, int port, string portName,
        int baudRate, int dataBits, string parity, string stopBits, string flowControl, string name,
        CancellationToken cancellationToken = default);
    Task<McpPidSnapshot> GetPidSnapshotAsync(string sessionId, CancellationToken cancellationToken = default);
    Task<McpDebugCommandResult> SetPidParametersAsync(string sessionId, int channel,
        float p, float i, float d, CancellationToken cancellationToken = default);
    Task<McpDebugCommandResult> SetPidTargetAsync(string sessionId, int channel, int target,
        CancellationToken cancellationToken = default);
    Task<McpDebugCommandResult> SetPidPeriodAsync(string sessionId, int channel, uint period,
        CancellationToken cancellationToken = default);
    Task<McpDebugCommandResult> ControlPidAsync(string sessionId, int channel, string action,
        CancellationToken cancellationToken = default);
    Task<McpDebugCommandResult> ClearPidSamplesAsync(string sessionId, CancellationToken cancellationToken = default);
    Task<McpDebugCommandResult> ExportPidCsvAsync(string sessionId, string path, bool includeFiltered,
        CancellationToken cancellationToken = default);
    Task ClosePidAsync(string sessionId, CancellationToken cancellationToken = default);

    Task<McpDebugSessionInfo> OpenCameraAsync(string transport, string host, int port, string portName,
        int baudRate, int dataBits, string parity, string stopBits, string flowControl, string name,
        CancellationToken cancellationToken = default);
    Task<McpCameraStatus> GetCameraStatusAsync(string sessionId, CancellationToken cancellationToken = default);
    Task<McpCameraFrame> CaptureCameraFrameAsync(string sessionId, int device, int waitMs,
        CancellationToken cancellationToken = default);
    Task<McpDebugRegisterResult> ReadCameraRegisterAsync(string sessionId, int device, uint address,
        int addressWidth, int valueWidth, CancellationToken cancellationToken = default);
    Task<McpDebugRegisterResult> WriteCameraRegisterAsync(string sessionId, int device, uint address,
        uint value, int addressWidth, int valueWidth, CancellationToken cancellationToken = default);
    Task CloseCameraAsync(string sessionId, CancellationToken cancellationToken = default);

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
    Task<McpSessionInfo> OpenMqttAsync(string host, int port, string clientId, string username, string password,
        bool useTls, string caCertificatePath, string clientCertificatePath, string clientCertificatePassword,
        IReadOnlyList<McpMqttSubscription> subscriptions, string publishTopic, int qualityOfService, bool retain,
        bool cleanSession, int keepAliveSeconds, int protocolVersion, string willTopic, string willPayload,
        int willQualityOfService, bool willRetain, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<McpMqttSubscription>> ListMqttSubscriptionsAsync(string sessionId,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<McpMqttSubscription>> SubscribeMqttAsync(string sessionId,
        IReadOnlyList<McpMqttSubscription> subscriptions, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<McpMqttSubscription>> UnsubscribeMqttAsync(string sessionId,
        IReadOnlyList<string> topics, CancellationToken cancellationToken = default);
    Task<McpMqttPublishResult> PublishMqttAsync(string sessionId, string topic, string data, string encoding,
        int qualityOfService, bool retain, string? requestId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<McpTerminalProfile>> ListTerminalProfilesAsync(CancellationToken cancellationToken = default);
    Task<McpLogPage> ReadLogsAsync(long afterSequence, int limit, string? category, string? kind, string? search,
        CancellationToken cancellationToken = default);
    Task<McpLogClearResult> ClearLogsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<McpRemoteProfile>> ListRemoteProfilesAsync(CancellationToken cancellationToken = default);
    Task<McpRemoteProfile> SaveRemoteProfileAsync(string name, string protocol, string host, int port,
        string username, bool acceptUnknownHostKey, string authenticationMode, string privateKeyPath,
        string s3Region, string s3Bucket, string? existingName, CancellationToken cancellationToken = default);
    Task<McpRemoteProfile> DeleteRemoteProfileAsync(string name, CancellationToken cancellationToken = default);
    Task<McpCredentialPromptResult> PromptRemoteCredentialAsync(string name, string credentialKind,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> ListSshKeysAsync(CancellationToken cancellationToken = default);
    Task<McpSshKeyChange> AddSshKeyAsync(string path, CancellationToken cancellationToken = default);
    Task<McpSshKeyChange> RemoveSshKeyAsync(string path, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<McpStcpTunnel>> ListStcpTunnelsAsync(CancellationToken cancellationToken = default);
    Task<McpStcpTunnelSaveResult> SaveStcpTunnelAsync(string? profileId, string name, string role,
        string serverAddress, int serverPort, string serviceName, string targetHost, int targetPort,
        int localPort, int maxBytesPerSecond, bool enabled, string? secret, CancellationToken cancellationToken = default);
    Task<McpStcpTunnel> DeleteStcpTunnelAsync(string profileId, CancellationToken cancellationToken = default);
    Task<McpConfigurationExportResult> ExportConfigurationAsync(string path, bool overwrite,
        CancellationToken cancellationToken = default);
    Task<McpConfigurationImportResult> ImportConfigurationAsync(string path,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<McpNetworkPreset>> ListNetworkPresetsAsync(CancellationToken cancellationToken = default);
    Task<McpNetworkPreset> SaveNetworkPresetAsync(string? presetId, string name, string protocol, string mode,
        string localHost, int localPort, string clientLocalAddress, string remoteHost, int remotePort,
        bool autoReconnect, bool treatAsHttp, string mqttTopic, string mqttUsername, bool mqttUseTls,
        CancellationToken cancellationToken = default);
    Task<McpNetworkPreset> DeleteNetworkPresetAsync(string presetId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<McpSerialBridgePreset>> ListSerialBridgePresetsAsync(CancellationToken cancellationToken = default);
    Task<McpSerialBridgePreset> SaveSerialBridgePresetAsync(string? presetId, string name, string host, int port,
        CancellationToken cancellationToken = default);
    Task<McpSerialBridgePreset> DeleteSerialBridgePresetAsync(string presetId,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<McpDebugPreset>> ListDebugPresetsAsync(CancellationToken cancellationToken = default);
    Task<McpDebugPreset> SaveDebugPresetAsync(string? presetId, string name, string transport, string host,
        int port, string portName, int baudRate, int dataBits, string parity, string stopBits, string flowControl,
        string localHost, int localPort, int timeoutMilliseconds, CancellationToken cancellationToken = default);
    Task<McpDebugPreset> DeleteDebugPresetAsync(string presetId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<McpRecordingSource>> ListRecordingSourcesAsync(CancellationToken cancellationToken = default);
    Task<McpRecordingTask> StartRecordingAsync(string sessionId, string path, bool overwrite, string? requestId,
        CancellationToken cancellationToken = default);
    Task<McpRecordingTask> StopRecordingAsync(string taskId, CancellationToken cancellationToken = default);
    Task<McpRecordingTask> GetRecordingStatusAsync(string taskId, CancellationToken cancellationToken = default);
    Task<McpRecordingInfo> InspectRecordingAsync(string path, CancellationToken cancellationToken = default);
    Task<McpRecordingTask> ExportRecordingSourceAsync(string sessionId, string path, bool overwrite,
        string? requestId, CancellationToken cancellationToken = default);
    Task<McpRecordingTask> ReplayRecordingAsync(string path, string? targetSessionId, double speed,
        string? requestId, CancellationToken cancellationToken = default);
    Task<McpRecordingTask> CancelRecordingTaskAsync(string taskId, CancellationToken cancellationToken = default);
    Task<McpBinarySessionInfo> OpenBinaryFileAsync(string path, CancellationToken cancellationToken = default);
    Task<McpBinarySessionInfo> GetBinaryStatusAsync(string sessionId, CancellationToken cancellationToken = default);
    Task<McpBinaryReadResult> ReadBinaryAsync(string sessionId, long offset, int length,
        CancellationToken cancellationToken = default);
    Task<McpBinarySearchResult> SearchBinaryAsync(string sessionId, string pattern, string encoding,
        long start, CancellationToken cancellationToken = default);
    Task<McpBinarySessionInfo> ReplaceBinaryAsync(string sessionId, long offset, string data, string encoding,
        CancellationToken cancellationToken = default);
    Task<McpBinarySessionInfo> UndoBinaryAsync(string sessionId, CancellationToken cancellationToken = default);
    Task<McpBinarySessionInfo> RedoBinaryAsync(string sessionId, CancellationToken cancellationToken = default);
    Task<McpBinaryMutationResult> SaveBinaryAsync(string sessionId, string? path,
        CancellationToken cancellationToken = default);
    Task CloseBinaryAsync(string sessionId, CancellationToken cancellationToken = default);
    Task<McpTlsArtifactResult> GenerateTlsKeyAsync(string algorithm, string privateKeyPath,
        string publicKeyPath, bool overwrite, CancellationToken cancellationToken = default);
    Task<McpTlsArtifactResult> GenerateTlsCsrAsync(string algorithm, string subject,
        IReadOnlyList<string> subjectAlternativeNames, string csrPath, string privateKeyPath,
        string publicKeyPath, bool overwrite, CancellationToken cancellationToken = default);
    Task<McpTlsArtifactResult> GenerateTlsCertificateAsync(string algorithm, string subject,
        IReadOnlyList<string> subjectAlternativeNames, int validDays, bool certificateAuthority,
        bool serverAuthentication, bool clientAuthentication, string certificatePath,
        string privateKeyPath, string publicKeyPath, bool overwrite, CancellationToken cancellationToken = default);
    Task<McpTlsArtifactResult> IssueTlsCertificateAsync(string csrPath, string caCertificatePath,
        string caPrivateKeyPath, int validDays, string outputPath, bool overwrite,
        CancellationToken cancellationToken = default);
    Task<McpTlsCertificateInfo> InspectTlsCertificateAsync(string path,
        CancellationToken cancellationToken = default);
    Task<McpTlsArtifactResult> ImportTlsPkcs12Async(string path, string password,
        string certificatePath, string privateKeyPath, bool overwrite, CancellationToken cancellationToken = default);
    Task<McpTlsArtifactResult> ExportTlsPkcs12Async(string certificatePath, string privateKeyPath,
        string? password, string outputPath, bool overwrite, CancellationToken cancellationToken = default);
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
    Task<McpRemoteTransferTask> StartRemoteFileUploadAsync(string sessionId, string localPath,
        string remotePath, bool overwrite, string? requestId, CancellationToken cancellationToken = default);
    Task<McpRemoteTransferTask> StartRemoteFileDownloadAsync(string sessionId, string remotePath,
        string localPath, bool overwrite, string? requestId, CancellationToken cancellationToken = default);
    Task<McpRemoteTransferTask> GetRemoteFileTaskStatusAsync(string taskId,
        CancellationToken cancellationToken = default);
    Task<McpRemoteTransferTask> CancelRemoteFileTaskAsync(string taskId,
        CancellationToken cancellationToken = default);

    Task<McpSerialForceOpenResult> ForceOpenSerialAsync(
        string portName, int baudRate, int dataBits, string parity, string stopBits, string flowControl,
        bool dtr, bool rts, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<McpMappingRuleInfo>> ListMappingsAsync(CancellationToken cancellationToken = default);
    Task<McpMappingRuleInfo> SetMappingAsync(
        string deviceId, string serviceId, string kind, int localPort, string virtualPort, string bridgePort, bool enabled,
        CancellationToken cancellationToken = default);
    Task DeleteMappingAsync(string ruleId, CancellationToken cancellationToken = default);

    Task<McpHostsStatus> GetHostsStatusAsync(CancellationToken cancellationToken = default);
    Task<McpHostsProfiles> ListHostsProfilesAsync(CancellationToken cancellationToken = default);
    Task<McpHostsProfiles> SaveHostsProfileAsync(string name, IReadOnlyList<McpHostsRule> rules, bool select,
        CancellationToken cancellationToken = default);
    Task<McpHostsProfiles> DeleteHostsProfileAsync(string name, CancellationToken cancellationToken = default);
    Task<McpHostsConfigurationResult> ExportHostsProfilesAsync(string path, bool overwrite,
        CancellationToken cancellationToken = default);
    Task<McpHostsConfigurationResult> ImportHostsProfilesAsync(string path,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<McpHostsBackup>> ListHostsBackupsAsync(CancellationToken cancellationToken = default);
    Task<McpHostsRestoreResult> RestoreHostsBackupAsync(string path, CancellationToken cancellationToken = default);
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
    Task<IReadOnlyList<McpNetworkRange>> ListNetworkRangesAsync(CancellationToken cancellationToken = default);
    Task<McpNetworkDiscoveryResult> DiscoverNetworkAsync(
        string localAddress, int concurrency, CancellationToken cancellationToken = default);
    Task<McpNatResult> DetectNatAsync(
        IReadOnlyList<string> servers, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<McpUpnpDevice>> DiscoverUpnpAsync(
        string searchTarget, int durationMs, CancellationToken cancellationToken = default);
    Task<McpLocalSystemInfo> GetLocalSystemInfoAsync(CancellationToken cancellationToken = default);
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