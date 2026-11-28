namespace EmbedDesk.Mcp;

/// <summary>Persisted, non-secret MCP server preferences.</summary>
public sealed class McpServerSettings
{
    public bool Enabled { get; set; }
    public int Port { get; set; } = 38471;
    public bool AllowSerialWrites { get; set; }
    public bool AllowTransportWrites { get; set; }
    public bool AllowDeviceControl { get; set; }
    public bool AllowTerminalWrites { get; set; }
    public bool AllowRemoteExec { get; set; }
    public bool AllowActiveProbes { get; set; }
    public bool AllowRemoteFiles { get; set; }
    public bool AllowRemoteFileWrites { get; set; }
    public bool AllowHighRiskOperations { get; set; }
    public bool AllowDesktopScreenshots { get; set; }
    public bool AllowDesktopInput { get; set; }
    public bool AllowIperf3 { get; set; }
    public bool AllowNetworkDiscovery { get; set; }
    public bool AllowSystemInfo { get; set; }
    public bool AllowS3 { get; set; }
    public bool AllowDownloads { get; set; }
    public bool AllowLanFiles { get; set; }
    public bool AllowPidTools { get; set; }
    public bool AllowCameraTools { get; set; }
    public bool AllowAppManagement { get; set; }
    public bool AllowRecordingTools { get; set; }
    public bool AllowBinaryEditor { get; set; }
    public bool AllowTlsCertificateTools { get; set; }

    public McpServerSettings Clone() => new()
    {
        Enabled = Enabled,
        Port = Port,
        AllowSerialWrites = AllowSerialWrites,
        AllowTransportWrites = AllowTransportWrites,
        AllowDeviceControl = AllowDeviceControl,
        AllowTerminalWrites = AllowTerminalWrites,
        AllowRemoteExec = AllowRemoteExec,
        AllowActiveProbes = AllowActiveProbes,
        AllowRemoteFiles = AllowRemoteFiles,
        AllowRemoteFileWrites = AllowRemoteFileWrites,
        AllowHighRiskOperations = AllowHighRiskOperations,
        AllowDesktopScreenshots = AllowDesktopScreenshots,
        AllowDesktopInput = AllowDesktopInput,
        AllowIperf3 = AllowIperf3,
        AllowNetworkDiscovery = AllowNetworkDiscovery,
        AllowSystemInfo = AllowSystemInfo,
        AllowS3 = AllowS3,
        AllowDownloads = AllowDownloads,
        AllowLanFiles = AllowLanFiles,
        AllowPidTools = AllowPidTools,
        AllowCameraTools = AllowCameraTools,
        AllowAppManagement = AllowAppManagement,
        AllowRecordingTools = AllowRecordingTools,
        AllowBinaryEditor = AllowBinaryEditor,
        AllowTlsCertificateTools = AllowTlsCertificateTools
    };

    public void Normalize()
    {
        Port = Port is >= 1024 and <= 65535 ? Port : 38471;
    }
}

public sealed record McpAppStatus(
    bool Ready,
    string Version,
    string Endpoint,
    int ActiveSessions,
    McpCapabilitySummary Capabilities,
    string SecurityNote);

public sealed record McpCapabilitySummary(
    bool Serial,
    bool SerialWrites,
    bool Transport,
    bool TransportWrites,
    bool DeviceControl,
    bool Terminal,
    bool TerminalWrites,
    bool RemoteExec,
    bool ActiveProbes,
    bool RemoteFiles,
    bool RemoteFileWrites,
    bool HighRiskOperations,
    bool DesktopScreenshots,
    bool DesktopInput,
    bool Iperf3,
    bool NetworkDiscovery,
    bool SystemInfo,
    bool S3,
    bool Downloads,
    bool LanFiles,
    bool PidTools,
    bool CameraTools,
    bool AppManagement,
    bool RecordingTools,
    bool BinaryEditor,
    bool TlsCertificateTools);

public sealed record McpSessionInfo(
    string SessionId,
    string Kind,
    string State,
    string Title,
    string Detail,
    long NextSequence,
    bool CanRead,
    bool CanWrite);

public sealed record McpSerialPortInfo(
    string PortName,
    string DisplayName,
    string Description,
    string Manufacturer,
    bool Available,
    bool Shared,
    bool InUse);

public sealed record McpReadChunk(
    long Sequence,
    DateTimeOffset Timestamp,
    string Direction,
    string? RemoteEndpoint,
    string DataBase64,
    string Text,
    int ByteCount);

public sealed record McpReadPage(
    string SessionId,
    long BufferStartSequence,
    long NextSequence,
    long LastSequence,
    bool HasMore,
    bool Truncated,
    string State,
    IReadOnlyList<McpReadChunk> Chunks);

public sealed record McpWriteResult(
    string SessionId,
    long SequenceStart,
    long NextSequence,
    int BytesWritten,
    string? RequestId,
    bool Replayed);

public sealed record McpRemoteCommandResult(
    string SessionId,
    int ExitCode,
    string Stdout,
    string Stderr,
    bool StdoutTruncated,
    bool StderrTruncated,
    long ElapsedMilliseconds);

public sealed record McpRemoteFileEntry(
    string Name,
    string FullPath,
    bool IsDirectory,
    long Size,
    DateTimeOffset? Modified,
    string Permissions);

public sealed record McpRemoteTextFile(
    string SessionId,
    string Path,
    string Text,
    long BytesRead,
    bool Truncated);

public sealed record McpRemoteFileWriteResult(
    string SessionId,
    string Path,
    int BytesWritten,
    string? RequestId,
    bool Replayed);

public sealed record McpRemoteDirectoryResult(
    string SessionId,
    string Path,
    bool Created);

public sealed record McpTerminalProfile(
    string Name,
    string Protocol,
    string Host,
    int Port,
    string Username,
    bool IsLocal);

public sealed record McpLogEntry(
    long Sequence,
    DateTimeOffset Timestamp,
    string Category,
    string Message,
    string Kind,
    string FullText);

public sealed record McpLogPage(
    long NextSequence,
    long LastSequence,
    bool HasMore,
    IReadOnlyList<McpLogEntry> Entries);

public sealed record McpLogClearResult(int Removed, long LastSequence);

public sealed record McpRemoteProfile(
    string Name,
    string Protocol,
    string Host,
    int Port,
    string Username,
    bool AcceptUnknownHostKey,
    string AuthenticationMode,
    string PrivateKeyPath,
    string S3Region,
    string S3Bucket,
    bool HasStoredCredential,
    bool IsOpen);

public sealed record McpSshKeyChange(string Path, bool Registered);

public sealed record McpCredentialPromptResult(
    string ProfileName,
    string CredentialKind,
    bool Supplied,
    string Detail);

public sealed record McpStcpTunnel(
    string ProfileId,
    string Name,
    string Role,
    string ServerAddress,
    int ServerPort,
    string ServiceName,
    string TargetHost,
    int TargetPort,
    int LocalPort,
    int MaxBytesPerSecond,
    bool Enabled,
    bool HasSecret);

public sealed record McpStcpTunnelSaveResult(
    McpStcpTunnel Profile,
    bool Created,
    string? GeneratedSecret);

public sealed record McpConfigurationExportResult(
    string Path,
    int Bytes,
    int RemoteProfiles,
    int NetworkProfiles,
    int SerialBridgeProfiles,
    int StcpProfiles,
    int DebugProfiles);

public sealed record McpConfigurationImportResult(
    string Path,
    int RemoteProfiles,
    int NetworkProfiles,
    int SerialBridgeProfiles,
    int StcpProfiles,
    int DebugProfiles,
    int Added,
    int Skipped);

public sealed record McpNetworkPreset(
    string PresetId,
    string Name,
    string Protocol,
    string Mode,
    string LocalHost,
    int LocalPort,
    string ClientLocalAddress,
    string RemoteHost,
    int RemotePort,
    bool AutoReconnect,
    bool TreatAsHttp,
    string MqttTopic,
    string MqttUsername,
    bool MqttUseTls);

public sealed record McpSerialBridgePreset(string PresetId, string Name, string Host, int Port);

public sealed record McpDebugPreset(
    string PresetId,
    string Name,
    string Transport,
    string Host,
    int Port,
    string PortName,
    int BaudRate,
    int DataBits,
    string Parity,
    string StopBits,
    string FlowControl,
    string LocalHost,
    int LocalPort,
    int TimeoutMilliseconds);

public sealed record McpRecordingSource(string SessionId, string Title, string Kind);

public sealed record McpRecordingTask(
    string TaskId,
    string Operation,
    string State,
    string SourceSessionId,
    string Source,
    string Path,
    long Bytes,
    long Records,
    string Detail,
    DateTimeOffset StartedAt,
    DateTimeOffset UpdatedAt);

public sealed record McpRecordingInfo(
    string Path,
    string Source,
    int Records,
    long Bytes,
    DateTimeOffset? FirstTimestamp,
    DateTimeOffset? LastTimestamp);

public sealed record McpBinarySessionInfo(
    string SessionId,
    string Path,
    long Length,
    int ModifiedBytes,
    bool CanUndo,
    bool CanRedo);

public sealed record McpBinaryReadResult(
    string SessionId,
    long Offset,
    int Length,
    string DataBase64,
    string Hex);

public sealed record McpBinaryMutationResult(
    string SessionId,
    string Operation,
    long Offset,
    int Bytes,
    bool Saved,
    string Path);

public sealed record McpBinarySearchResult(string SessionId, long Offset, bool Found);

public sealed record McpTlsArtifactResult(
    string Operation,
    string CertificatePath,
    string PrivateKeyPath,
    string PublicKeyPath,
    string CsrPath,
    string Pkcs12Path,
    string? GeneratedPassword);

public sealed record McpTlsCertificateInfo(
    string Path,
    string Subject,
    string Issuer,
    string SerialNumber,
    DateTimeOffset NotBefore,
    DateTimeOffset NotAfter,
    string SignatureAlgorithm,
    string PublicKeyAlgorithm,
    string PublicKeySize,
    string SubjectAlternativeNames,
    string KeyUsage,
    string ExtendedKeyUsage,
    string Sha256,
    bool IsCertificateAuthority);

public sealed record McpPortCheck(
    string Address,
    int Port,
    double Milliseconds,
    string Detail);

public sealed record McpPortScanResult(
    string Host,
    int Scanned,
    int Open,
    IReadOnlyList<McpPortCheck> Results);

public sealed record McpTraceHop(
    int Hop,
    string Address,
    string HostName,
    double? Milliseconds,
    string Status);

public sealed record McpTraceResult(
    string Host,
    string Address,
    int MaxHops,
    bool Reached,
    IReadOnlyList<McpTraceHop> Hops);
public sealed record McpProbeResult(
    string Kind,
    string Target,
    bool Success,
    double? Milliseconds,
    string Summary,
    string Detail);

public sealed record McpDnsRecord(string Section, string Name, string Type, string Class, uint Ttl, string Value);

public sealed record McpDnsResult(
    string Query,
    string RecordType,
    string Server,
    string Transport,
    string Status,
    double ElapsedMilliseconds,
    IReadOnlyList<McpDnsRecord> Records);

public sealed record McpTlsResult(
    string Host,
    int Port,
    string ServerName,
    bool Trusted,
    string Protocol,
    string Cipher,
    string Subject,
    string Issuer,
    DateTimeOffset NotBefore,
    DateTimeOffset NotAfter,
    string AlternativeNames,
    string Sha256,
    double ElapsedMilliseconds);
public sealed record McpDeviceService(string Id, string Name, string Kind, string Endpoint, bool Enabled, string DeviceId, string SessionId);
public sealed record McpDevicePeer(string DeviceId, bool IsOwner, string State, string Path, long SentBytes, long ReceivedBytes);
public sealed record McpDeviceMapping(string ServiceName, int LocalPort, string State, long SentBytes, long ReceivedBytes, string Error);
public sealed record McpDeviceStatus(
    bool Online,
    string State,
    int PendingApprovals,
    IReadOnlyList<McpDeviceService> LocalServices,
    IReadOnlyList<McpDeviceService> RemoteServices,
    IReadOnlyList<McpDevicePeer> Peers,
    IReadOnlyList<McpDeviceMapping> Mappings);

public sealed record McpDeviceActionResult(
    string Action,
    bool Online,
    string State,
    int PeerCount,
    int PendingApprovalCount);

public sealed record McpVirtualSerialPair(string PublicPort, string BridgePort, string PhysicalBridgePort, bool Usable, string Problem);
public sealed record McpS3Profile(string Name, string Endpoint, string Region, string DefaultBucket);
public sealed record McpS3Bucket(string Name, DateTime? Created);
public sealed record McpS3Entry(string Name, string Key, bool IsDirectory, long Size, DateTime? Modified);
public sealed record McpS3ObjectPage(string ProfileName, string Bucket, string Prefix, string? NextToken, IReadOnlyList<McpS3Entry> Entries);
public sealed record McpS3TaskInfo(string TaskId, string Operation, string State, string ProfileName, string Bucket,
    string Key, string LocalPath, long BytesTransferred, long TotalBytes, int Percent, string Error,
    DateTimeOffset StartedAt, DateTimeOffset UpdatedAt, bool Replayed);
public sealed record McpS3DeleteResult(string ProfileName, string Bucket, string Key, string? RequestId, bool Replayed);
public sealed record McpDownloadTask(string TaskId, string Name, string Destination, long Downloaded,
    long TotalBytes, double BytesPerSecond, string Status, string Mode, string Detail);
public sealed record McpDownloadAddResult(IReadOnlyList<McpDownloadTask> Tasks, string? RequestId, bool Replayed);
public sealed record McpDownloadClearResult(int Removed, int Remaining);
public sealed record McpLanServerInfo(bool Running, string Name, string Root, int Port, string AccessCode,
    IReadOnlyList<string> Endpoints);
public sealed record McpLanServerDiscovery(string Name, string Address, int Port, string Endpoint);
public sealed record McpLanFileEntry(string Name, bool IsDirectory, long Length);
public sealed record McpDebugSessionInfo(string SessionId, string Kind, string State, string Title, string Transport, string Endpoint);
public sealed record McpPidChannel(int Channel, int Target, double Actual, float P, float I, float D, uint Period, bool? Running, int Samples);
public sealed record McpPidSnapshot(string SessionId, string State, long Samples, long Invalid, IReadOnlyList<McpPidChannel> Channels);
public sealed record McpCameraFormat(int Device, int Width, int Height, byte Kind);
public sealed record McpCameraStatus(string SessionId, string State, long Frames, long Errors, long Bytes, bool JpegMode, IReadOnlyList<McpCameraFormat> Formats);
public sealed record McpCameraFrame(string SessionId, int Device, int Width, int Height, long FrameSequence, string MimeType, byte[] Data);
public sealed record McpDebugCommandResult(string SessionId, string Command, bool Sent, string Detail);
public sealed record McpDebugRegisterResult(string SessionId, int Device, string Operation, string Value, string Detail);
public sealed record McpMqttSubscription(string Topic, int QualityOfService);
public sealed record McpMqttPublishResult(string SessionId, string Topic, int QualityOfService, bool Retain, int BytesWritten, string? RequestId, bool Replayed);
public sealed record McpRemoteTransferTask(string TaskId, string Direction, string State, string SessionId,
    string RemotePath, string LocalPath, long BytesTransferred, long TotalBytes, int Percent, string Detail,
    DateTimeOffset StartedAt, DateTimeOffset UpdatedAt, bool Replayed);
public sealed record McpLanTaskInfo(string TaskId, string Direction, string State, string Address, string RemotePath,
    string LocalPath, long BytesTransferred, long TotalBytes, int Percent, string Detail,
    DateTimeOffset StartedAt, DateTimeOffset UpdatedAt, bool Replayed);

public sealed record McpSerialOwner(int ProcessId, string ProcessName, int HandleCount);

public sealed record McpSerialForceOpenResult(
    McpSessionInfo Session,
    IReadOnlyList<McpSerialOwner> Owners,
    int ReleasedHandles,
    IReadOnlyList<string> ReleaseErrors);

public sealed record McpMappingRuleInfo(
    string RuleId,
    string DeviceId,
    string ServiceId,
    string ServiceName,
    string Kind,
    int LocalPort,
    string VirtualPort,
    string BridgePort,
    bool Enabled,
    string Status);

public sealed record McpHostsRule(bool Enabled, string Domain, string Address, string Comment = "");

public sealed record McpHostsStatus(bool ManagedBlockPresent, IReadOnlyList<McpHostsRule> Rules);

public sealed record McpHostsApplyResult(int AppliedRules, string BackupPath, string? RequestId, bool Replayed);

public sealed record McpHostsProfile(string Name, bool Selected, IReadOnlyList<McpHostsRule> Rules);

public sealed record McpHostsProfiles(IReadOnlyList<McpHostsProfile> Profiles, string SelectedProfile);

public sealed record McpHostsConfigurationResult(string Path, int Profiles, int Rules);

public sealed record McpHostsBackup(string Path, string FileName, DateTimeOffset Modified, long Length);

public sealed record McpHostsRestoreResult(string BackupPath, string SafetyBackupPath, bool FlushedDns);

public sealed record McpRemotePathResult(
    string SessionId,
    string Operation,
    string Path,
    string? DestinationPath,
    string? RequestId,
    bool Replayed);

public sealed record McpMediaDisk(
    int Index,
    string Model,
    long Size,
    string UniqueId,
    string DevicePath);

public sealed record McpMediaWriteResult(
    int DiskIndex,
    string DevicePath,
    string ImagePath,
    long BytesWritten,
    string Sha256,
    bool Verified,
    string? RequestId,
    bool Replayed);

public sealed record McpMediaFormatResult(
    int DiskIndex,
    string DevicePath,
    string Label,
    long Capacity,
    string? RequestId,
    bool Replayed);
public sealed record McpDesktopProfile(
    string Name,
    string Protocol,
    string Host,
    int Port,
    bool IsOpen,
    bool IsConnected);

public sealed record McpDesktopScreenshot(
    string SessionId,
    string Protocol,
    int Width,
    int Height,
    long FrameSequence,
    string MimeType,
    byte[] PngBytes);

public sealed record McpDesktopInputResult(
    string SessionId,
    string Action,
    long FrameSequence,
    string? RequestId,
    bool Replayed);
public sealed record McpIperf3UdpStatistics(
    double LossPercent,
    long Packets,
    long LostPackets,
    long? OutOfOrderPackets,
    double JitterMilliseconds);

public sealed record McpIperf3Result(
    string Host,
    int Port,
    string Protocol,
    long LocalBytes,
    long PeerBytes,
    double LocalSeconds,
    double PeerSeconds,
    double LocalBitsPerSecond,
    double PeerBitsPerSecond,
    bool LocalSender,
    McpIperf3UdpStatistics? LocalUdp,
    McpIperf3UdpStatistics? PeerUdp);

public sealed record McpIperf3ServerStatus(
    string SessionId,
    string State,
    string Endpoint,
    string Message,
    double? ProgressSeconds,
    long? ProgressBytes,
    double? ProgressBitsPerSecond,
    bool? ProgressSender,
    McpIperf3Result? LastResult);
public sealed record McpNetworkRange(
    string Name,
    string LocalAddress,
    string Network,
    string FirstHost,
    string LastHost,
    int PrefixLength,
    long AddressCount);

public sealed record McpDiscoveredDevice(
    string Status,
    string Address,
    string HostName,
    string MacAddress,
    int? LatencyMilliseconds);

public sealed record McpNetworkDiscoveryResult(
    string LocalAddress,
    string Range,
    int Scanned,
    int Online,
    IReadOnlyList<McpDiscoveredDevice> Devices);

public sealed record McpNatObservation(string Server, string MappedEndpoint, string Latency, string Detail);
public sealed record McpNatExit(
    string PublicIp,
    string Kind,
    string Label,
    string Evidence,
    IReadOnlyList<string> Nodes,
    IReadOnlyList<int> Ports,
    string LocalEndpoint);
public sealed record McpNatResult(string Label, string Evidence, IReadOnlyList<McpNatExit> Exits);

public sealed record McpUpnpDevice(string Type, string Location, string Server, string Endpoint);

public sealed record McpLocalAdapter(
    string Name,
    string Description,
    string Status,
    string MacAddress,
    IReadOnlyList<string> Addresses,
    IReadOnlyList<string> Gateways,
    IReadOnlyList<string> DnsServers);

public sealed record McpLocalDisk(
    string Name,
    string DriveType,
    string Format,
    long TotalBytes,
    long AvailableBytes,
    string VolumeLabel);

public sealed record McpLocalSystemInfo(
    string MachineName,
    string CpuName,
    int LogicalProcessorCount,
    double? CpuUsagePercent,
    long? TotalMemoryBytes,
    long? AvailableMemoryBytes,
    string OperatingSystem,
    string Architecture,
    string DotNetVersion,
    long UptimeMilliseconds,
    IReadOnlyList<string> SerialPorts,
    IReadOnlyList<McpLocalAdapter> Adapters,
    IReadOnlyList<McpLocalDisk> Disks);
