using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using EmbedDesk.App.Controls;
using EmbedDesk.App.RemoteDesktop;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Infrastructure.Diagnostics;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Connections;
using EmbedDesk.Infrastructure.Firmware;
using EmbedDesk.Infrastructure.Networking;
using EmbedDesk.Infrastructure.Remote;
using EmbedDesk.Infrastructure.Serial;
using EmbedDesk.Infrastructure.SystemInfo;
using EmbedDesk.Infrastructure.Security;
using EmbedDesk.Mcp;
using EmbedDesk.Protocols;
using ModelContextProtocol;

namespace EmbedDesk.App.Mcp;

/// <summary>MCP adapter over the live WPF workspace. All UI state changes are marshaled to the dispatcher.</summary>
public sealed class WpfMcpAutomationHost : IMcpAutomationHost
{
    private readonly MainWindowViewModel _model;
    private readonly Dispatcher _dispatcher;
    private readonly McpServerSettings _settings;
    private readonly ConcurrentDictionary<string, TrackedSession> _tracked = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, McpWriteResult> _completedWrites = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<McpWriteResult>>> _pendingWrites = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _completedWriteOrder = new();
    private readonly ConcurrentDictionary<string, McpRemoteFileWriteResult> _completedFileWrites = new(StringComparer.Ordinal);    private readonly ConcurrentDictionary<string, McpMqttPublishResult> _completedMqttPublishes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<McpMqttPublishResult>>> _pendingMqttPublishes = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _completedMqttPublishOrder = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<McpRemoteFileWriteResult>>> _pendingFileWrites = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _completedFileWriteOrder = new();
    private readonly ConcurrentDictionary<string, object> _completedHighRisk = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<object>>> _pendingHighRisk = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _completedHighRiskOrder = new();
    private readonly ConcurrentDictionary<string, McpDesktopInputResult> _completedDesktopInputs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<McpDesktopInputResult>>> _pendingDesktopInputs = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _completedDesktopInputOrder = new();
    private readonly ConcurrentDictionary<string, Iperf3ServerHandle> _iperfServers = new(StringComparer.Ordinal);    private readonly ConcurrentDictionary<string, S3TransferEntry> _s3Tasks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _s3TaskRequests = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _s3TaskOrder = new();
    private readonly object _s3StartSync = new();    private readonly ConcurrentDictionary<string, Guid[]> _downloadRequests = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _downloadRequestOrder = new();
    private readonly object _downloadStartSync = new();    private readonly ConcurrentDictionary<string, LanFileTaskEntry> _lanFileTasks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _lanTaskRequests = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _lanTaskOrder = new();
    private readonly object _lanTaskStartSync = new();    private readonly ConcurrentDictionary<string, DebugAutomationSession> _debugSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RecordingTaskEntry> _recordingTasks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _recordingRequests = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _recordingTaskOrder = new();
    private readonly object _recordingStartSync = new();
    private readonly ConcurrentDictionary<string, BinaryAutomationSession> _binarySessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RemoteFileTaskEntry> _remoteFileTasks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _remoteFileTaskRequests = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _remoteFileTaskOrder = new();
    private readonly object _remoteFileTaskStartSync = new();
    private readonly HostsFileService _hosts;
    private readonly string _settingsDirectory;
    private bool _disposed;

    public WpfMcpAutomationHost(MainWindowViewModel model, McpServerSettings settings, string? settingsDirectory = null, string? hostsPath = null)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _settings = settings?.Clone() ?? throw new ArgumentNullException(nameof(settings));
        _settings.Normalize();
        _settingsDirectory = settingsDirectory ?? AppDataPaths.SettingsDirectory;
        _hosts = new HostsFileService(hostsPath);
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
    }

    public Task<McpAppStatus> GetStatusAsync(CancellationToken cancellationToken = default) => OnUiAsync(() =>
    {
        var sessions = CollectTrackedSessions();
        var desktopCount = _model.RemoteDebug?.DesktopSessions.Count(session => !session.IsDisposed) ?? 0;
        var iperfCount = _iperfServers.Count;
        var debugCount = RefreshDebugSessionsOnUi().Count;
        return new McpAppStatus(
            true,
            typeof(WpfMcpAutomationHost).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
            $"http://127.0.0.1:{_settings.Port}/mcp",
            sessions.Count + desktopCount + iperfCount + debugCount,
            new McpCapabilitySummary(true, _settings.AllowSerialWrites, true, _settings.AllowTransportWrites, _settings.AllowDeviceControl,
                true, _settings.AllowTerminalWrites, _settings.AllowRemoteExec, _settings.AllowActiveProbes, _settings.AllowRemoteFiles,
                _settings.AllowRemoteFileWrites, _settings.AllowHighRiskOperations, _settings.AllowDesktopScreenshots, _settings.AllowDesktopInput, _settings.AllowIperf3, _settings.AllowNetworkDiscovery, _settings.AllowSystemInfo, _settings.AllowS3, _settings.AllowDownloads, _settings.AllowLanFiles, _settings.AllowPidTools, _settings.AllowCameraTools, _settings.AllowAppManagement, _settings.AllowRecordingTools, _settings.AllowBinaryEditor, _settings.AllowTlsCertificateTools),
            _settings.AllowHighRiskOperations
                ? "Loopback-only, bearer-token protected. High-risk tools can bypass native confirmation for explicitly scoped operations."
                : "Loopback-only, bearer-token protected. Destructive device and media operations require high-risk mode.");
    });

    public Task<IReadOnlyList<McpSessionInfo>> ListSessionsAsync(CancellationToken cancellationToken = default) => OnUiAsync<IReadOnlyList<McpSessionInfo>>(() =>
    {
        var sessions = CollectTrackedSessions().Select(session => session.ToInfo()).ToList();
        if (_model.RemoteDebug is { } remote)
            sessions.AddRange(remote.DesktopSessions.Where(session => !session.IsDisposed).Select(ToDesktopSessionInfo));
        sessions.AddRange(_iperfServers.Values.Select(handle => handle.ToSessionInfo()));        sessions.AddRange(RefreshDebugSessionsOnUi().Select(session =>
        {
            var info = ToDebugSessionInfo(session);
            return new McpSessionInfo(info.SessionId, info.Kind, info.State, info.Title, info.Endpoint, 0, true,
                info.Kind == "pid" ? _settings.AllowPidTools : _settings.AllowCameraTools);
        }));
        return sessions.OrderBy(session => session.SessionId, StringComparer.Ordinal).ToArray();
    });

    public Task<McpDebugSessionInfo> OpenPidAsync(string transport, string host, int port, string portName,
        int baudRate, int dataBits, string parity, string stopBits, string flowControl, string name,
        CancellationToken cancellationToken = default)
    {
        RequirePidTools();
        var endpoint = BuildDebugEndpoint(transport, host, port, portName, baudRate, dataBits, parity, stopBits, flowControl);
        return OnUiAsync(async () =>
        {
            var workspace = _model.DebugAssistant ?? throw new McpException("DEBUG_WORKSPACE_UNAVAILABLE: The debug assistant is not mounted.");
            var tab = await workspace.OpenPidForAutomationAsync(endpoint,
                string.IsNullOrWhiteSpace(name) ? "Agent PID" : name.Trim(), cancellationToken);
            var session = TrackDebugSession("pid", tab);
            return ToDebugSessionInfo(session);
        });
    }

    public Task<McpPidSnapshot> GetPidSnapshotAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        RequirePidTools();
        return OnUiAsync(() => FindPid(sessionId).PidView.SnapshotAutomation(sessionId));
    }

    public Task<McpDebugCommandResult> SetPidParametersAsync(string sessionId, int channel,
        float p, float i, float d, CancellationToken cancellationToken = default)
    {
        RequirePidTools();
        return OnUiAsync(() => FindPid(sessionId).PidView.SetAutomationParametersAsync(sessionId, channel, p, i, d));
    }

    public Task<McpDebugCommandResult> SetPidTargetAsync(string sessionId, int channel, int target,
        CancellationToken cancellationToken = default)
    {
        RequirePidTools();
        return OnUiAsync(() => FindPid(sessionId).PidView.SetAutomationTargetAsync(sessionId, channel, target));
    }

    public Task<McpDebugCommandResult> SetPidPeriodAsync(string sessionId, int channel, uint period,
        CancellationToken cancellationToken = default)
    {
        RequirePidTools();
        return OnUiAsync(() => FindPid(sessionId).PidView.SetAutomationPeriodAsync(sessionId, channel, period));
    }

    public Task<McpDebugCommandResult> ControlPidAsync(string sessionId, int channel, string action,
        CancellationToken cancellationToken = default)
    {
        RequirePidTools();
        return OnUiAsync(() => FindPid(sessionId).PidView.ControlAutomationAsync(sessionId, channel, action));
    }

    public Task<McpDebugCommandResult> ClearPidSamplesAsync(string sessionId,
        CancellationToken cancellationToken = default)
    {
        RequirePidTools();
        return OnUiAsync(() => FindPid(sessionId).PidView.ClearAutomation(sessionId));
    }

    public Task<McpDebugCommandResult> ExportPidCsvAsync(string sessionId, string path, bool includeFiltered,
        CancellationToken cancellationToken = default)
    {
        RequirePidTools();
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("path is required.");
        var fullPath = Path.GetFullPath(path.Trim());
        var parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent))
            throw new McpException("PID_EXPORT_DIRECTORY_NOT_FOUND: The CSV destination directory does not exist.");
        return OnUiAsync(async () =>
        {
            var pid = FindPid(sessionId);
            await pid.PidView.ExportCsvAsync(fullPath, includeFiltered, cancellationToken);
            return new McpDebugCommandResult(sessionId, "export_csv", true, fullPath);
        });
    }

    public Task ClosePidAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        RequirePidTools();
        return OnUiTaskAsync(async () =>
        {
            var pid = FindPid(sessionId);
            await CloseDebugSessionAsync(pid);
        });
    }

    public Task<McpDebugSessionInfo> OpenCameraAsync(string transport, string host, int port, string portName,
        int baudRate, int dataBits, string parity, string stopBits, string flowControl, string name,
        CancellationToken cancellationToken = default)
    {
        RequireCameraTools();
        var endpoint = BuildDebugEndpoint(transport, host, port, portName, baudRate, dataBits, parity, stopBits, flowControl);
        return OnUiAsync(async () =>
        {
            var workspace = _model.DebugAssistant ?? throw new McpException("DEBUG_WORKSPACE_UNAVAILABLE: The debug assistant is not mounted.");
            var tab = await workspace.OpenCameraForAutomationAsync(endpoint,
                string.IsNullOrWhiteSpace(name) ? "Agent Camera" : name.Trim(), cancellationToken);
            var session = TrackDebugSession("camera", tab);
            return ToDebugSessionInfo(session);
        });
    }

    public Task<McpCameraStatus> GetCameraStatusAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        RequireCameraTools();
        return OnUiAsync(() => FindCamera(sessionId).CameraView.SnapshotAutomation(sessionId));
    }

    public Task<McpCameraFrame> CaptureCameraFrameAsync(string sessionId, int device, int waitMs,
        CancellationToken cancellationToken = default)
    {
        RequireCameraTools();
        return OnUiAsync(() => FindCamera(sessionId).CameraView.CaptureAutomationAsync(sessionId, device, waitMs, cancellationToken));
    }

    public Task<McpDebugRegisterResult> ReadCameraRegisterAsync(string sessionId, int device, uint address,
        int addressWidth, int valueWidth, CancellationToken cancellationToken = default)
    {
        RequireCameraTools();
        return OnUiAsync(() => FindCamera(sessionId).CameraView.RegisterAutomationAsync(sessionId, device, true,
            address, 0, addressWidth, valueWidth, cancellationToken));
    }

    public Task<McpDebugRegisterResult> WriteCameraRegisterAsync(string sessionId, int device, uint address,
        uint value, int addressWidth, int valueWidth, CancellationToken cancellationToken = default)
    {
        RequireCameraTools();
        return OnUiAsync(() => FindCamera(sessionId).CameraView.RegisterAutomationAsync(sessionId, device, false,
            address, value, addressWidth, valueWidth, cancellationToken));
    }

    public Task CloseCameraAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        RequireCameraTools();
        return OnUiTaskAsync(async () =>
        {
            var camera = FindCamera(sessionId);
            await CloseDebugSessionAsync(camera);
        });
    }

    private DebugAutomationSession TrackDebugSession(string kind, DebugSessionTab tab)
    {
        var session = new DebugAutomationSession(kind + "-" + tab.AutomationId, kind, tab);
        _debugSessions[session.SessionId] = session;
        return session;
    }

    private List<DebugAutomationSession> RefreshDebugSessionsOnUi()
    {
        if (_model.DebugAssistant is not { } workspace) return [];
        var live = new Dictionary<string, DebugAutomationSession>(StringComparer.Ordinal);
        foreach (var tab in workspace.Tabs.Where(tab => !tab.IsClosing))
        {
            string? kind = tab.Owner switch { PidDebugView => "pid", CameraDebugView => "camera", _ => null };
            if (kind is null) continue;
            var session = new DebugAutomationSession(kind + "-" + tab.AutomationId, kind, tab);
            live[session.SessionId] = session;
        }
        foreach (var stale in _debugSessions.Keys.Where(id => !live.ContainsKey(id)).ToArray()) _debugSessions.TryRemove(stale, out _);
        foreach (var pair in live) _debugSessions[pair.Key] = pair.Value;
        return live.Values.ToList();
    }

    private DebugAutomationSession FindPid(string sessionId)
    {
        _ = RefreshDebugSessionsOnUi();
        if (!_debugSessions.TryGetValue(sessionId, out var session) || session.Kind != "pid")
            throw new McpException("SESSION_CLOSED: The PID tab no longer exists.");
        return session;
    }

    private DebugAutomationSession FindCamera(string sessionId)
    {
        _ = RefreshDebugSessionsOnUi();
        if (!_debugSessions.TryGetValue(sessionId, out var session) || session.Kind != "camera")
            throw new McpException("SESSION_CLOSED: The camera tab no longer exists.");
        return session;
    }

    private async Task CloseDebugSessionAsync(DebugAutomationSession session)
    {
        if (_model.DebugAssistant is not { } workspace) return;
        await workspace.CloseAutomationSessionAsync(session.Tab);
        _debugSessions.TryRemove(session.SessionId, out _);
    }

    private static McpDebugSessionInfo ToDebugSessionInfo(DebugAutomationSession session)
    {
        var transport = session.Tab.Owner switch
        {
            PidDebugView pid => pid.ConnectionPanel.CaptureEndpoint(),
            CameraDebugView camera => camera.ConnectionPanel.CaptureEndpoint(),
            _ => null
        };
        var endpoint = transport?.Transport == DebugToolTransport.Serial
            ? transport.Serial?.PortName ?? "serial"
            : transport is null ? string.Empty : $"{transport.Host}:{transport.Port}";
        return new McpDebugSessionInfo(session.SessionId, session.Kind, session.Tab.Status, session.Tab.Title,
            transport?.Transport.ToString().ToLowerInvariant() ?? string.Empty, endpoint);
    }

    private static DebugToolEndpoint BuildDebugEndpoint(string transport, string host, int port,
        string portName, int baudRate, int dataBits, string parity, string stopBits, string flowControl)
    {
        var type = (transport ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "serial" => DebugToolTransport.Serial,
            "tcp" or "tcp-client" or "tcpclient" => DebugToolTransport.TcpClient,
            "tcp-server" or "tcpserver" => DebugToolTransport.TcpServer,
            "udp" or "udp-target" or "udptarget" => DebugToolTransport.UdpTarget,
            _ => throw new ArgumentException("transport must be serial, tcp-client, tcp-server or udp-target.")
        };
        if (type == DebugToolTransport.Serial)
        {
            if (string.IsNullOrWhiteSpace(portName)) throw new ArgumentException("port_name is required for serial debug tools.");
            if (baudRate is < 50 or > 4_000_000 || dataBits is < 5 or > 8)
                throw new ArgumentOutOfRangeException(nameof(baudRate), "Invalid serial parameters.");
            return new(type, string.Empty, 0, new SerialPortSettings
            {
                PortName = portName.Trim(), BaudRate = baudRate, DataBits = dataBits,
                Parity = ParseParity(parity), StopBits = ParseStopBits(stopBits), Handshake = ParseFlowControl(flowControl)
            });
        }
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("host is required for network debug tools.");
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        return new(type, host.Trim(), port);
    }

    private void RequirePidTools()
    {
        if (!_settings.AllowPidTools)
            throw new McpException("PID_DISABLED: Enable PID debug tools in EmbedDesk MCP settings before using this tool.");
    }

    private void RequireCameraTools()
    {
        if (!_settings.AllowCameraTools)
            throw new McpException("CAMERA_DISABLED: Enable camera debug tools in EmbedDesk MCP settings before using this tool.");
    }
    public async Task<McpLanServerInfo> StartLanFileServerAsync(string root, string name, int port,
        CancellationToken cancellationToken = default)
    {
        RequireLanFiles();
        RequireHighRisk();
        if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("root is required.");
        name = (name ?? string.Empty).Trim();
        if (name.Length is 0 or > 64) throw new ArgumentException("name must be 1-64 characters.");
        await _model.LanFileService.StartServerAsync(Path.GetFullPath(root.Trim()), name, port, cancellationToken);
        await OnUiAsync(ShowLanFileWindowOnUi);
        return ToLanServerInfo();
    }

    public async Task<McpLanServerInfo> StopLanFileServerAsync(CancellationToken cancellationToken = default)
    {
        RequireLanFiles();
        await _model.LanFileService.StopServerAsync();
        return ToLanServerInfo();
    }

    public Task<McpLanServerInfo> GetLanFileServerStatusAsync(CancellationToken cancellationToken = default)
    {
        RequireLanFiles();
        return Task.FromResult(ToLanServerInfo());
    }

    public async Task<IReadOnlyList<McpLanServerDiscovery>> DiscoverLanFileServersAsync(int timeoutMs,
        CancellationToken cancellationToken = default)
    {
        RequireLanFiles();
        var timeout = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 500, 30000));
        var servers = await _model.LanFileService.DiscoverAsync(timeout, cancellationToken);
        return servers.Select(server => new McpLanServerDiscovery(server.Name, server.Address, server.Port, server.Endpoint)).ToArray();
    }

    public async Task<IReadOnlyList<McpLanFileEntry>> ListLanFilesAsync(string address, string accessCode,
        string relativePath, CancellationToken cancellationToken = default)
    {
        RequireLanFiles();
        address = NormalizeLanAddress(address);
        accessCode = RequireLanAccessCode(accessCode);
        relativePath ??= string.Empty;
        var entries = await _model.LanFileService.ListRemoteAsync(address, accessCode, relativePath, cancellationToken);
        return entries.Select(entry => new McpLanFileEntry(entry.Name, entry.IsDirectory, entry.Length)).ToArray();
    }

    public Task<McpLanTaskInfo> StartLanUploadAsync(string address, string accessCode, string relativePath,
        string localPath, bool overwrite, int workers, string? requestId,
        CancellationToken cancellationToken = default)
    {
        RequireLanFiles();
        if (!_settings.AllowRemoteFileWrites)
            throw new McpException("REMOTE_FILE_WRITES_DISABLED: Enable remote file writes in MCP settings before uploading through LAN files.");
        address = NormalizeLanAddress(address);
        accessCode = RequireLanAccessCode(accessCode);
        relativePath = NormalizeLanRelativePath(relativePath, allowEmpty: false);
        localPath = NormalizeLocalTransferPath(localPath, forUpload: true);
        if (workers is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(workers));
        var total = new FileInfo(localPath).Length;
        return Task.FromResult(StartLanTask("upload", "upload", address, relativePath, localPath, requestId, total,
            (progress, status, token) => _model.LanFileService.UploadParallelAsync(address, accessCode, relativePath,
                localPath, overwrite, progress, token, status, workers)));
    }

    public Task<McpLanTaskInfo> StartLanDownloadAsync(string address, string accessCode, string relativePath,
        string localPath, string? requestId, CancellationToken cancellationToken = default)
    {
        RequireLanFiles();
        address = NormalizeLanAddress(address);
        accessCode = RequireLanAccessCode(accessCode);
        relativePath = NormalizeLanRelativePath(relativePath, allowEmpty: false);
        localPath = NormalizeLocalTransferPath(localPath, forUpload: false);
        return Task.FromResult(StartLanTask("download", "download", address, relativePath, localPath, requestId, 0,
            (progress, status, token) => _model.LanFileService.DownloadAsync(address, accessCode, relativePath,
                localPath, progress, token, status)));
    }

    public Task<McpLanTaskInfo> GetLanTaskStatusAsync(string taskId, CancellationToken cancellationToken = default)
    {
        RequireLanFiles();
        if (string.IsNullOrWhiteSpace(taskId)) throw new ArgumentException("task_id is required.");
        if (!_lanFileTasks.TryGetValue(taskId.Trim(), out var task))
            throw new McpException("LAN_TASK_NOT_FOUND: The LAN file transfer task no longer exists.");
        return Task.FromResult(SnapshotLanTask(task));
    }

    public Task<McpLanTaskInfo> CancelLanTaskAsync(string taskId, CancellationToken cancellationToken = default)
    {
        RequireLanFiles();
        if (string.IsNullOrWhiteSpace(taskId)) throw new ArgumentException("task_id is required.");
        if (!_lanFileTasks.TryGetValue(taskId.Trim(), out var task))
            throw new McpException("LAN_TASK_NOT_FOUND: The LAN file transfer task no longer exists.");
        lock (task.Sync)
        {
            if (task.State is "completed" or "canceled" or "failed") return Task.FromResult(SnapshotLanTask(task));
            task.State = "canceling";
            task.UpdatedAt = DateTimeOffset.UtcNow;
            task.Cancellation.Cancel();
        }
        return Task.FromResult(SnapshotLanTask(task));
    }

    private McpLanServerInfo ToLanServerInfo() => new(_model.LanFileService.IsRunning, _model.LanFileService.Name,
        _model.LanFileService.Root, _model.LanFileService.Port,
        _model.LanFileService.IsRunning ? _model.LanFileService.AccessCode : string.Empty,
        _model.LanFileService.EndpointAddresses);

    private void ShowLanFileWindowOnUi()
    {
        var existing = Application.Current?.Windows.OfType<LanFileShareWindow>().FirstOrDefault();
        if (existing is not null)
        {
            existing.SyncServiceState();
            existing.RestoreFromBackground();
            return;
        }
        var window = new LanFileShareWindow(_model.LanFileService);
        if (Application.Current?.MainWindow is { } main && !ReferenceEquals(main, window)) window.Owner = main;
        window.Show();
        window.SyncServiceState();
    }

    private McpLanTaskInfo StartLanTask(string direction, string operation, string address, string remotePath,
        string localPath, string? requestId, long totalBytes,
        Func<IProgress<long>, IProgress<string>, CancellationToken, Task> action)
    {
        lock (_lanTaskStartSync)
        {
            var requestKey = string.IsNullOrWhiteSpace(requestId) ? null : operation + "\0" + requestId.Trim();
            if (requestKey is not null && _lanTaskRequests.TryGetValue(requestKey, out var existingId)
                && _lanFileTasks.TryGetValue(existingId, out var existing))
                return SnapshotLanTask(existing) with { Replayed = true };

            var task = new LanFileTaskEntry("lan-task-" + Guid.NewGuid().ToString("N"), direction,
                address, remotePath, localPath, totalBytes);
            _lanFileTasks[task.TaskId] = task;
            _lanTaskOrder.Enqueue(task.TaskId);
            if (requestKey is not null) _lanTaskRequests[requestKey] = task.TaskId;
            task.Work = Task.Run(() => RunLanTaskAsync(task, action));
            PruneLanTasks();
            return SnapshotLanTask(task);
        }
    }

    private static async Task RunLanTaskAsync(LanFileTaskEntry task,
        Func<IProgress<long>, IProgress<string>, CancellationToken, Task> action)
    {
        lock (task.Sync) { task.State = "running"; task.UpdatedAt = DateTimeOffset.UtcNow; }
        var progress = new ActionProgress<long>(value =>
        {
            lock (task.Sync)
            {
                task.BytesTransferred = Math.Max(0, value);
                task.UpdatedAt = DateTimeOffset.UtcNow;
            }
        });
        var status = new ActionProgress<string>(value =>
        {
            lock (task.Sync) { task.Detail = value ?? string.Empty; task.UpdatedAt = DateTimeOffset.UtcNow; }
        });
        try
        {
            await action(progress, status, task.Cancellation.Token);
            lock (task.Sync)
            {
                if (task.TotalBytes <= 0) task.TotalBytes = task.BytesTransferred;
                task.State = "completed";
                task.Detail = "传输完成";
                task.UpdatedAt = DateTimeOffset.UtcNow;
            }
        }
        catch (OperationCanceledException) when (task.Cancellation.IsCancellationRequested)
        {
            lock (task.Sync) { task.State = "canceled"; task.Detail = "传输已取消，断点数据保留"; task.UpdatedAt = DateTimeOffset.UtcNow; }
        }
        catch (Exception ex)
        {
            lock (task.Sync) { task.State = "failed"; task.Error = ex.Message; task.UpdatedAt = DateTimeOffset.UtcNow; }
        }
    }

    private static McpLanTaskInfo SnapshotLanTask(LanFileTaskEntry task)
    {
        lock (task.Sync)
        {
            var percent = task.TotalBytes > 0
                ? (int)Math.Clamp(task.BytesTransferred * 100d / task.TotalBytes, 0, 100)
                : 0;
            return new McpLanTaskInfo(task.TaskId, task.Direction, task.State, task.Address, task.RemotePath,
                task.LocalPath, task.BytesTransferred, task.TotalBytes, percent,
                task.Error.Length > 0 ? task.Error : task.Detail, task.StartedAt, task.UpdatedAt, false);
        }
    }

    private void PruneLanTasks()
    {
        if (_lanFileTasks.Count <= 128) return;
        var remove = _lanFileTasks.Values.Where(task =>
        {
            lock (task.Sync) return task.State is "completed" or "canceled" or "failed";
        }).OrderBy(task => task.StartedAt).Take(_lanFileTasks.Count - 128).ToArray();
        foreach (var task in remove)
        {
            _lanFileTasks.TryRemove(task.TaskId, out _);
            foreach (var request in _lanTaskRequests.Where(pair => pair.Value == task.TaskId).ToArray())
                _lanTaskRequests.TryRemove(request.Key, out _);
            task.Cancellation.Dispose();
        }
        while (_lanTaskOrder.TryDequeue(out var id) && !_lanFileTasks.ContainsKey(id)) { }
    }

    private void RequireLanFiles()
    {
        if (!_settings.AllowLanFiles)
            throw new McpException("LAN_FILES_DISABLED: Enable LAN file tools in EmbedDesk MCP settings before using this tool.");
    }

    private static string NormalizeLanAddress(string address)
    {
        var normalized = (address ?? string.Empty).Trim().TrimEnd('/');
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 || uri.AbsolutePath != "/")
            throw new ArgumentException("address must be an absolute HTTP or HTTPS service address.");
        return normalized;
    }

    private static string RequireLanAccessCode(string accessCode)
    {
        var normalized = (accessCode ?? string.Empty).Trim();
        if (normalized.Length is < 8 or > 128 || normalized.Any(char.IsControl))
            throw new ArgumentException("access_code is required.");
        return normalized;
    }

    private static string NormalizeLanRelativePath(string path, bool allowEmpty)
    {
        var normalized = (path ?? string.Empty).Trim().Replace('\\', '/').Trim('/');
        if (!allowEmpty && normalized.Length == 0) throw new ArgumentException("relative_path is required.");
        if (normalized.Length > 2048 || normalized.Split('/').Any(part => part is "." or ".." || part.Contains(':'))
            || normalized.Any(char.IsControl))
            throw new ArgumentException("relative_path contains an invalid segment.");
        return normalized;
    }

    private static string NormalizeLocalTransferPath(string path, bool forUpload)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("local_path is required.");
        var full = Path.GetFullPath(path.Trim());
        if (full.Any(char.IsControl)) throw new ArgumentException("local_path contains control characters.");
        if (forUpload)
        {
            if (!File.Exists(full)) throw new McpException("LAN_LOCAL_FILE_NOT_FOUND: The upload source does not exist.");
        }
        else
        {
            if (Directory.Exists(full)) throw new McpException("LAN_LOCAL_PATH_CONFLICT: local_path identifies a directory.");
            var parent = Path.GetDirectoryName(full);
            if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent))
                throw new McpException("LAN_LOCAL_DIRECTORY_NOT_FOUND: The download destination directory does not exist.");
        }
        return full;
    }
    public Task<IReadOnlyList<McpS3Profile>> ListS3ProfilesAsync(CancellationToken cancellationToken = default)
    {
        RequireS3();
        return OnUiAsync<IReadOnlyList<McpS3Profile>>(() => _model.RemoteDebug?.Profiles
            .Where(profile => profile.Protocol == RemoteProtocol.S3)
            .Select(profile => new McpS3Profile(profile.Name, profile.Host, profile.S3Region, profile.S3Bucket))
            .ToArray() ?? []);
    }

    public async Task<IReadOnlyList<McpS3Bucket>> ListS3BucketsAsync(string profileName,
        CancellationToken cancellationToken = default)
    {
        RequireS3();
        var context = await GetS3ContextAsync(profileName, cancellationToken);
        using var client = CreateS3Client(context);
        var buckets = await client.ListBucketsAsync(cancellationToken);
        return buckets.Select(bucket => new McpS3Bucket(bucket.Name, bucket.Created)).ToArray();
    }

    public async Task<McpS3ObjectPage> ListS3ObjectsAsync(string profileName, string bucket, string prefix,
        string? continuationToken, CancellationToken cancellationToken = default)
    {
        RequireS3();
        bucket = RequireS3Text(bucket, "bucket", 255);
        prefix ??= string.Empty;
        var context = await GetS3ContextAsync(profileName, cancellationToken);
        using var client = CreateS3Client(context);
        var page = await client.ListObjectsAsync(bucket, prefix, continuationToken, cancellationToken);
        return new McpS3ObjectPage(context.ProfileName, bucket, prefix, page.NextToken,
            page.Entries.Select(entry => new McpS3Entry(entry.Name, entry.Key, entry.IsDirectory, entry.Size, entry.Modified)).ToArray());
    }

    public async Task<McpS3TaskInfo> StartS3DownloadAsync(string profileName, string bucket, string key,
        string localPath, bool overwrite, string? requestId, CancellationToken cancellationToken = default)
    {
        RequireS3();
        bucket = RequireS3Text(bucket, "bucket", 255);
        key = NormalizeS3Key(key);
        localPath = NormalizeLocalTaskPath(localPath, forUpload: false);
        if (!overwrite && File.Exists(localPath))
            throw new McpException("S3_LOCAL_FILE_EXISTS: The destination file already exists. Set overwrite=true to replace it.");
        var context = await GetS3ContextAsync(profileName, cancellationToken);
        return StartS3Task("download", context, bucket, key, localPath, requestId,
            (client, progress, token) => client.DownloadAsync(bucket, key, localPath, progress, token, overwrite));
    }

    public async Task<McpS3TaskInfo> StartS3UploadAsync(string profileName, string bucket, string key,
        string localPath, bool overwrite, string? requestId, CancellationToken cancellationToken = default)
    {
        RequireS3();
        if (!_settings.AllowRemoteFileWrites)
            throw new McpException("REMOTE_FILE_WRITES_DISABLED: Enable remote file writes in MCP settings before uploading to S3.");
        bucket = RequireS3Text(bucket, "bucket", 255);
        key = NormalizeS3Key(key);
        localPath = NormalizeLocalTaskPath(localPath, forUpload: true);
        var context = await GetS3ContextAsync(profileName, cancellationToken);
        return StartS3Task("upload", context, bucket, key, localPath, requestId,
            (client, progress, token) => client.UploadAsync(bucket, key, localPath, progress, token, overwrite));
    }

    public Task<McpS3TaskInfo> GetS3TaskStatusAsync(string taskId, CancellationToken cancellationToken = default)
    {
        RequireS3();
        if (string.IsNullOrWhiteSpace(taskId)) throw new ArgumentException("task_id is required.");
        if (!_s3Tasks.TryGetValue(taskId.Trim(), out var task))
            throw new McpException("S3_TASK_NOT_FOUND: The transfer task no longer exists.");
        return Task.FromResult(SnapshotS3Task(task));
    }

    public Task<McpS3TaskInfo> CancelS3TaskAsync(string taskId, CancellationToken cancellationToken = default)
    {
        RequireS3();
        if (string.IsNullOrWhiteSpace(taskId)) throw new ArgumentException("task_id is required.");
        if (!_s3Tasks.TryGetValue(taskId.Trim(), out var task))
            throw new McpException("S3_TASK_NOT_FOUND: The transfer task no longer exists.");
        lock (task.Sync)
        {
            if (task.State is "completed" or "canceled" or "failed") return Task.FromResult(SnapshotS3Task(task));
            task.State = "canceling";
            task.UpdatedAt = DateTimeOffset.UtcNow;
            task.Cancellation.Cancel();
        }
        return Task.FromResult(SnapshotS3Task(task));
    }

    public async Task<McpS3DeleteResult> DeleteS3ObjectAsync(string profileName, string bucket, string key,
        string? requestId, CancellationToken cancellationToken = default)
    {
        RequireS3();
        RequireHighRisk();
        if (!_settings.AllowRemoteFileWrites)
            throw new McpException("REMOTE_FILE_WRITES_DISABLED: Enable remote file writes in MCP settings before deleting S3 objects.");
        bucket = RequireS3Text(bucket, "bucket", 255);
        key = NormalizeS3Key(key);
        var context = await GetS3ContextAsync(profileName, cancellationToken);
        return await ExecuteHighRiskOnceAsync("s3_delete", requestId, async () =>
        {
            using var client = CreateS3Client(context);
            await client.DeleteAsync(bucket, key, cancellationToken);
            return new McpS3DeleteResult(context.ProfileName, bucket, key, requestId, false);
        });
    }
    public async Task<McpDownloadAddResult> AddDownloadsAsync(IReadOnlyList<string> urls, string directory,
        int connections, string? requestId, CancellationToken cancellationToken = default)
    {
        RequireDownloads();
        ArgumentNullException.ThrowIfNull(urls);
        var addresses = urls.Select(value => Uri.TryCreate(value, UriKind.Absolute, out var uri)
                && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 ? uri : null)
            .ToArray();
        if (addresses.Length == 0 || addresses.Length > 500 || addresses.Any(uri => uri is null))
            throw new ArgumentException("urls must contain 1-500 absolute HTTP or HTTPS URLs without user information.");
        if (connections is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(connections));
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("directory is required.");
        var fullDirectory = Path.GetFullPath(directory.Trim());
        var normalizedRequest = string.IsNullOrWhiteSpace(requestId) ? null : requestId.Trim();
        Guid[] ids;
        var replayed = false;
        lock (_downloadStartSync)
        {
            if (normalizedRequest is not null && _downloadRequests.TryGetValue(normalizedRequest, out var existing))
            {
                ids = existing;
                replayed = true;
            }
            else
            {
                cancellationToken.ThrowIfCancellationRequested();
                ids = _model.DownloadManager.Add(addresses.Select(uri => uri!).ToArray(), fullDirectory, connections).ToArray();
                if (normalizedRequest is not null)
                {
                    _downloadRequests[normalizedRequest] = ids;
                    _downloadRequestOrder.Enqueue(normalizedRequest);
                    while (_downloadRequests.Count > 1024 && _downloadRequestOrder.TryDequeue(out var oldest))
                        _downloadRequests.TryRemove(oldest, out _);
                }
            }
        }
        await OnUiAsync(ShowDownloadManagerWindowOnUi);
        var snapshots = _model.DownloadManager.Snapshot().ToDictionary(item => item.Id);
        var tasks = ids.Where(snapshots.ContainsKey).Select(id => ToDownloadTask(snapshots[id])).ToArray();
        return new McpDownloadAddResult(tasks, normalizedRequest, replayed);
    }

    public Task<IReadOnlyList<McpDownloadTask>> ListDownloadsAsync(CancellationToken cancellationToken = default)
    {
        RequireDownloads();
        return Task.FromResult<IReadOnlyList<McpDownloadTask>>(_model.DownloadManager.Snapshot()
            .Select(ToDownloadTask).ToArray());
    }

    public Task<McpDownloadTask> PauseDownloadAsync(string taskId, CancellationToken cancellationToken = default)
    {
        RequireDownloads();
        var id = ParseDownloadId(taskId);
        _ = FindDownload(id);
        _model.DownloadManager.Pause(id);
        return Task.FromResult(FindDownload(id));
    }

    public Task<McpDownloadTask> ResumeDownloadAsync(string taskId, CancellationToken cancellationToken = default)
    {
        RequireDownloads();
        var id = ParseDownloadId(taskId);
        _ = FindDownload(id);
        _model.DownloadManager.Resume(id);
        return Task.FromResult(FindDownload(id));
    }

    public Task<McpDownloadTask> CancelDownloadAsync(string taskId, CancellationToken cancellationToken = default)
    {
        RequireDownloads();
        var id = ParseDownloadId(taskId);
        _ = FindDownload(id);
        _model.DownloadManager.Cancel(id);
        return Task.FromResult(FindDownload(id));
    }

    public Task<McpDownloadClearResult> ClearFinishedDownloadsAsync(CancellationToken cancellationToken = default)
    {
        RequireDownloads();
        var before = _model.DownloadManager.Snapshot().Count;
        _model.DownloadManager.ClearFinished();
        var remaining = _model.DownloadManager.Snapshot().Count;
        return Task.FromResult(new McpDownloadClearResult(before - remaining, remaining));
    }

    private void ShowDownloadManagerWindowOnUi()
    {
        var existing = Application.Current?.Windows.OfType<DownloadManagerWindow>().FirstOrDefault();
        if (existing is not null)
        {
            existing.RestoreFromBackground();
            return;
        }
        var preferences = _model.AppSettings.GetNetworkToolPreferences().Downloads;
        var window = new DownloadManagerWindow(preferences, _model.AppSettings.SaveDownloadToolPreferences, _model.DownloadManager);
        if (Application.Current?.MainWindow is { } main && !ReferenceEquals(main, window)) window.Owner = main;
        window.Show();
    }

    private McpDownloadTask FindDownload(Guid id)
    {
        var snapshot = _model.DownloadManager.Snapshot().FirstOrDefault(item => item.Id == id)
            ?? throw new McpException("DOWNLOAD_TASK_NOT_FOUND: The download task no longer exists.");
        return ToDownloadTask(snapshot);
    }

    private static Guid ParseDownloadId(string taskId) =>
        Guid.TryParse(taskId?.Trim(), out var id) ? id : throw new ArgumentException("task_id must be a download task GUID.");

    private static McpDownloadTask ToDownloadTask(HttpDownloadSnapshot snapshot) => new(
        snapshot.Id.ToString("D"), snapshot.Name, snapshot.Destination, snapshot.Downloaded, snapshot.Length,
        snapshot.BytesPerSecond, snapshot.Status.ToString().ToLowerInvariant(), snapshot.Mode, snapshot.Detail);

    private void RequireDownloads()
    {
        if (!_settings.AllowDownloads)
            throw new McpException("DOWNLOADS_DISABLED: Enable the download manager in EmbedDesk MCP settings before using this tool.");
    }
    public Task<McpDeviceStatus> GetDeviceStatusAsync(CancellationToken cancellationToken = default) => OnUiAsync(() =>
    {
        var center = _model.Connections;
        return new McpDeviceStatus(
            center.IsOnline,
            center.Status,
            center.Approvals.Count,
            center.LocalServices.Select(service => ToDeviceService(service, string.Empty, string.Empty)).ToArray(),
            center.RemoteServices.Select(service => ToDeviceService(service.Service, service.DeviceId, service.SessionId, service.TargetEndpoint)).ToArray(),
            center.Peers.Select(peer => new McpDevicePeer(peer.DeviceId, peer.IsOwner, peer.State, peer.Path, peer.SentBytes, peer.ReceivedBytes)).ToArray(),
            center.Mappings.Select(mapping => new McpDeviceMapping(mapping.ServiceName, mapping.LocalPort, mapping.Error.Length == 0 ? "运行中" : mapping.Error,
                mapping.SentBytes, mapping.ReceivedBytes, mapping.Error)).ToArray());
    });

    public Task<McpDeviceActionResult> StartDeviceAsync(CancellationToken cancellationToken = default)
    {
        RequireDeviceControl();
        return OnUiAsync(async () =>
        {
            var center = _model.Connections;
            await center.StartAsync();
            if (!center.IsOnline)
                throw new McpException("DEVICE_START_FAILED: " + (center.Error.Length == 0 ? "The connection center did not come online." : center.Error));
            return ToDeviceActionResult("start", center);
        });
    }

    public Task<McpDeviceActionResult> StopDeviceAsync(CancellationToken cancellationToken = default)
    {
        RequireDeviceControl();
        return OnUiAsync(async () =>
        {
            var center = _model.Connections;
            await center.StopAsync();
            if (center.IsOnline)
                throw new McpException("DEVICE_STOP_FAILED: " + (center.Error.Length == 0 ? "The connection center is still online." : center.Error));
            return ToDeviceActionResult("stop", center);
        });
    }

    public Task<McpDeviceActionResult> ApproveDeviceAsync(string sessionId, bool allow,
        CancellationToken cancellationToken = default)
    {
        RequireDeviceControl();
        if (string.IsNullOrWhiteSpace(sessionId)) throw new ArgumentException("session_id is required.");
        return OnUiAsync(async () =>
        {
            var center = _model.Connections;
            var approval = center.Approvals.FirstOrDefault(item =>
                string.Equals(item.SessionId, sessionId.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new McpException("DEVICE_APPROVAL_NOT_FOUND: The pending approval no longer exists.");
            await center.ApproveAsync(approval, allow);
            if (center.Approvals.Any(item => string.Equals(item.SessionId, approval.SessionId, StringComparison.OrdinalIgnoreCase)))
                throw new McpException("DEVICE_APPROVAL_FAILED: " + (center.Error.Length == 0 ? "The approval is still pending." : center.Error));
            return ToDeviceActionResult(allow ? "approve" : "reject", center);
        });
    }

    public Task<McpDeviceActionResult> DisconnectDevicePeerAsync(string sessionId,
        CancellationToken cancellationToken = default)
    {
        RequireDeviceControl();
        if (string.IsNullOrWhiteSpace(sessionId)) throw new ArgumentException("session_id is required.");
        return OnUiAsync(async () =>
        {
            var center = _model.Connections;
            var peer = center.Peers.FirstOrDefault(item =>
                string.Equals(item.SessionId, sessionId.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new McpException("DEVICE_PEER_NOT_FOUND: The connected peer no longer exists.");
            await center.DisconnectAsync(peer);
            if (center.Peers.Any(item => string.Equals(item.SessionId, peer.SessionId, StringComparison.OrdinalIgnoreCase)))
                throw new McpException("DEVICE_DISCONNECT_FAILED: " + (center.Error.Length == 0 ? "The peer is still connected." : center.Error));
            return ToDeviceActionResult("disconnect", center);
        });
    }

    public Task<McpDeviceService> SaveDeviceServiceAsync(string? serviceId, string name, string kind,
        string targetHost, int targetPort, string portName, bool enabled, CancellationToken cancellationToken = default)
    {
        RequireHighRisk();
        RequireDeviceControl();
        var parsedKind = ParseSharedServiceKind(kind);
        var service = new SharedDeviceService
        {
            Id = string.IsNullOrWhiteSpace(serviceId) ? Guid.NewGuid().ToString("N") : serviceId.Trim(),
            Name = name?.Trim() ?? string.Empty,
            Kind = parsedKind,
            TargetHost = targetHost?.Trim() ?? string.Empty,
            TargetPort = targetPort,
            PortName = portName?.Trim().ToUpperInvariant() ?? string.Empty,
            Enabled = enabled
        };
        service.Validate();
        return OnUiAsync(() =>
        {
            _model.Connections.SaveService(service);
            return ToDeviceService(service, string.Empty, string.Empty);
        });
    }

    public Task<McpDeviceService> DeleteDeviceServiceAsync(string serviceId, CancellationToken cancellationToken = default)
    {
        RequireHighRisk();
        RequireDeviceControl();
        if (string.IsNullOrWhiteSpace(serviceId)) throw new ArgumentException("service_id is required.");
        return OnUiAsync(() =>
        {
            var center = _model.Connections;
            var service = center.LocalServices.FirstOrDefault(item =>
                string.Equals(item.Id, serviceId.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new McpException("DEVICE_SERVICE_NOT_FOUND: The local shared service no longer exists.");
            center.RemoveService(service);
            if (center.LocalServices.Any(item => string.Equals(item.Id, service.Id, StringComparison.OrdinalIgnoreCase)))
                throw new McpException("DEVICE_SERVICE_DELETE_FAILED: The shared service is still present.");
            return ToDeviceService(service, string.Empty, string.Empty);
        });
    }

    public Task<IReadOnlyList<McpVirtualSerialPair>> ListVirtualSerialPairsAsync(
        CancellationToken cancellationToken = default)
    {
        RequireHighRisk();
        RequireDeviceControl();
        return Task.Run<IReadOnlyList<McpVirtualSerialPair>>(() => Com0ComEndpoint.ScanPairs()
            .Select(pair => new McpVirtualSerialPair(pair.PublicPort, pair.BridgePort, pair.PhysicalBridgePort,
                pair.Problem.Length == 0, pair.Problem))
            .ToArray(), cancellationToken);
    }
    public Task<McpLogPage> ReadLogsAsync(long afterSequence, int limit, string? category, string? kind,
        string? search, CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        return OnUiAsync(() =>
        {
            var take = Math.Clamp(limit, 1, 1000);
            var cursor = Math.Max(0, afterSequence);
            var lastSequence = _model.Logs.FirstOrDefault()?.Sequence ?? 0;
            var normalizedCategory = category?.Trim();
            var normalizedKind = kind?.Trim();
            var normalizedSearch = search?.Trim();
            var matches = _model.Logs
                .Where(row => row.Sequence > cursor)
                .Where(row => string.IsNullOrWhiteSpace(normalizedCategory)
                    || string.Equals(row.Category, normalizedCategory, StringComparison.OrdinalIgnoreCase))
                .Where(row => string.IsNullOrWhiteSpace(normalizedKind)
                    || string.Equals(row.Kind.ToString(), normalizedKind, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(row.KindLabel, normalizedKind, StringComparison.OrdinalIgnoreCase))
                .Where(row => string.IsNullOrWhiteSpace(normalizedSearch)
                    || row.FullText.Contains(normalizedSearch, StringComparison.OrdinalIgnoreCase))
                .OrderBy(row => row.Sequence)
                .ToArray();
            var page = matches.Take(take).Select(ToLogEntry).ToArray();
            var next = page.Length > 0 ? page[^1].Sequence : lastSequence;
            return new McpLogPage(next, lastSequence, matches.Length > page.Length, page);
        });
    }

    public Task<McpLogClearResult> ClearLogsAsync(CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        return OnUiAsync(() =>
        {
            var removed = _model.Logs.Count;
            _model.Logs.Clear();
            return new McpLogClearResult(removed, 0);
        });
    }

    public Task<IReadOnlyList<McpRemoteProfile>> ListRemoteProfilesAsync(CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        return OnUiAsync<IReadOnlyList<McpRemoteProfile>>(() =>
        {
            var workspace = _model.RemoteDebug
                ?? throw new McpException("REMOTE_WORKSPACE_UNAVAILABLE: The remote workspace is not mounted.");
            return workspace.Profiles.Select(profile => ToRemoteProfile(profile,
                workspace.IsProfileOpenForAutomation(profile.Name))).ToArray();
        });
    }

    public Task<McpRemoteProfile> SaveRemoteProfileAsync(string name, string protocol, string host, int port,
        string username, bool acceptUnknownHostKey, string authenticationMode, string privateKeyPath,
        string s3Region, string s3Bucket, string? existingName, CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        return OnUiAsync(() =>
        {
            var workspace = _model.RemoteDebug
                ?? throw new McpException("REMOTE_WORKSPACE_UNAVAILABLE: The remote workspace is not mounted.");
            var parsedProtocol = ParseRemoteProtocol(protocol);
            var normalizedName = RequireVisibleText(name, 64, "name");
            var normalizedHost = (host ?? string.Empty).Trim();
            var normalizedUsername = (username ?? string.Empty).Trim();
            if (normalizedHost.Length > 255 || normalizedHost.Any(char.IsControl))
                throw new ArgumentException("host must be at most 255 visible characters.");
            if (normalizedUsername.Length > 255 || normalizedUsername.Any(char.IsControl))
                throw new ArgumentException("username must be at most 255 visible characters.");
            if (port == 0) port = RemoteProfileEditorViewModel.DefaultPort(parsedProtocol);
            if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));

            var parsedAuthentication = ParseAuthenticationMode(authenticationMode);
            var normalizedKeyPath = (privateKeyPath ?? string.Empty).Trim();
            if (parsedProtocol == RemoteProtocol.Ssh && parsedAuthentication == RemoteAuthenticationMode.PrivateKey)
            {
                if (normalizedKeyPath.Length == 0 || !File.Exists(normalizedKeyPath))
                    throw new McpException("SSH_KEY_NOT_FOUND: The selected private-key file does not exist.");
                workspace.AddSshKey(Path.GetFullPath(normalizedKeyPath));
            }
            else
            {
                normalizedKeyPath = string.Empty;
            }

            if (parsedProtocol != RemoteProtocol.S3 && normalizedHost.Length == 0)
                throw new ArgumentException("host is required for non-S3 profiles.");
            var normalizedRegion = (s3Region ?? string.Empty).Trim();
            if (normalizedRegion.Length is < 1 or > 64 || normalizedRegion.Any(char.IsControl))
                throw new ArgumentException("s3_region must contain 1-64 visible characters.");
            var normalizedBucket = (s3Bucket ?? string.Empty).Trim();
            if (normalizedBucket.Length > 255 || normalizedBucket.Any(char.IsControl))
                throw new ArgumentException("s3_bucket must be at most 255 visible characters.");

            var draft = new RemoteConnectionProfile
            {
                Name = normalizedName,
                Protocol = parsedProtocol,
                Host = normalizedHost,
                Port = port,
                Username = normalizedUsername,
                AcceptUnknownHostKey = acceptUnknownHostKey,
                AuthenticationMode = parsedAuthentication,
                PrivateKeyPath = normalizedKeyPath,
                S3Region = normalizedRegion,
                S3Bucket = normalizedBucket
            };
            var saved = workspace.SaveProfileForAutomation(draft, existingName);
            return ToRemoteProfile(saved, workspace.IsProfileOpenForAutomation(saved.Name));
        });
    }

    public Task<McpRemoteProfile> DeleteRemoteProfileAsync(string name, CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        return OnUiAsync(() =>
        {
            var workspace = _model.RemoteDebug
                ?? throw new McpException("REMOTE_WORKSPACE_UNAVAILABLE: The remote workspace is not mounted.");
            var wasOpen = workspace.IsProfileOpenForAutomation(name);
            var removed = workspace.DeleteProfileForAutomation(name);
            return ToRemoteProfile(removed, wasOpen);
        });
    }

    public Task<McpCredentialPromptResult> PromptRemoteCredentialAsync(string name, string credentialKind,
        CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        cancellationToken.ThrowIfCancellationRequested();
        return OnUiAsync(() =>
        {
            var workspace = _model.RemoteDebug
                ?? throw new McpException("REMOTE_WORKSPACE_UNAVAILABLE: The remote workspace is not mounted.");
            var profile = workspace.Profiles.FirstOrDefault(item =>
                string.Equals(item.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new McpException("REMOTE_PROFILE_NOT_FOUND: The saved remote profile no longer exists.");
            var kind = (credentialKind ?? "auto").Trim().ToLowerInvariant();
            if (kind == "auto")
                kind = profile.Protocol == RemoteProtocol.S3 ? "s3"
                    : profile.AuthenticationMode == RemoteAuthenticationMode.PrivateKey ? "private_key_passphrase"
                    : "password";
            if (kind is not ("password" or "private_key_passphrase" or "s3"))
                throw new ArgumentException("credential_kind must be auto, password, private_key_passphrase or s3.");
            if (kind == "s3" && profile.Protocol != RemoteProtocol.S3)
                throw new ArgumentException("S3 credentials are only valid for S3 profiles.");
            if (kind != "s3" && profile.Protocol == RemoteProtocol.S3)
                throw new ArgumentException("Use credential_kind=s3 for S3 profiles.");
            var dialog = new RemoteCredentialPromptWindow(profile, kind)
            {
                Owner = Application.Current?.MainWindow is { IsVisible: true } owner ? owner : null
            };
            if (dialog.ShowDialog() != true)
                return new McpCredentialPromptResult(profile.Name, kind, false, "用户取消了凭据输入。");
            if (kind == "s3")
            {
                profile.S3AccessKeyId = dialog.AccessKeyId;
                profile.S3SecretAccessKey = dialog.Secret;
            }
            else if (kind == "private_key_passphrase")
            {
                profile.PrivateKeyPassphrase = dialog.Secret;
            }
            else
            {
                profile.Password = dialog.Secret;
            }
            return new McpCredentialPromptResult(profile.Name, kind, true,
                "凭据已放入当前进程内，未通过 MCP 返回，也未写入配置文件。");
        });
    }

    public Task<IReadOnlyList<string>> ListSshKeysAsync(CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        return OnUiAsync<IReadOnlyList<string>>(() =>
            (_model.RemoteDebug ?? throw new McpException("REMOTE_WORKSPACE_UNAVAILABLE: The remote workspace is not mounted."))
            .SshKeys.ToArray());
    }

    public Task<McpSshKeyChange> AddSshKeyAsync(string path, CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        return OnUiAsync(() =>
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("path is required.");
            var fullPath = Path.GetFullPath(path.Trim());
            if (!File.Exists(fullPath)) throw new McpException("SSH_KEY_NOT_FOUND: The private-key file does not exist.");
            var workspace = _model.RemoteDebug
                ?? throw new McpException("REMOTE_WORKSPACE_UNAVAILABLE: The remote workspace is not mounted.");
            workspace.AddSshKey(fullPath);
            return new McpSshKeyChange(fullPath, true);
        });
    }

    public Task<McpSshKeyChange> RemoveSshKeyAsync(string path, CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        return OnUiAsync(() =>
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("path is required.");
            var fullPath = Path.GetFullPath(path.Trim());
            var workspace = _model.RemoteDebug
                ?? throw new McpException("REMOTE_WORKSPACE_UNAVAILABLE: The remote workspace is not mounted.");
            var existing = workspace.SshKeys.FirstOrDefault(item =>
                string.Equals(item, fullPath, StringComparison.OrdinalIgnoreCase));
            if (existing is not null) workspace.RemoveSshKey(existing);
            return new McpSshKeyChange(fullPath, false);
        });
    }

    public Task<IReadOnlyList<McpStcpTunnel>> ListStcpTunnelsAsync(CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        return OnUiAsync<IReadOnlyList<McpStcpTunnel>>(() =>
            _model.AppSettings.GetStcpTunnels().Select(profile => ToStcpTunnel(profile, HasStcpSecret(profile))).ToArray());
    }

    public Task<McpStcpTunnelSaveResult> SaveStcpTunnelAsync(string? profileId, string name, string role,
        string serverAddress, int serverPort, string serviceName, string targetHost, int targetPort,
        int localPort, int maxBytesPerSecond, bool enabled, string? secret,
        CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        return OnUiAsync(() =>
        {
            Guid id;
            StcpTunnelProfile? existing = null;
            if (string.IsNullOrWhiteSpace(profileId))
            {
                id = Guid.NewGuid();
            }
            else
            {
                if (!Guid.TryParse(profileId.Trim(), out id))
                    throw new ArgumentException("profile_id must be a GUID.");
                existing = _model.AppSettings.GetStcpTunnels().FirstOrDefault(item => item.Id == id)
                    ?? throw new McpException("STCP_PROFILE_NOT_FOUND: The saved STCP profile no longer exists.");
            }

            var credentialTarget = existing?.CredentialTarget;
            if (string.IsNullOrWhiteSpace(credentialTarget)) credentialTarget = StcpTunnelProfile.CreateCredentialTarget(id);
            var suppliedSecret = secret ?? string.Empty;
            var existingSecret = existing is null ? null : StcpCredentialStore.Read(existing.CredentialTarget);
            string? generatedSecret = null;
            var effectiveSecret = suppliedSecret.Length > 0 ? suppliedSecret : existingSecret;
            if (string.IsNullOrEmpty(effectiveSecret))
            {
                effectiveSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                    .TrimEnd('=').Replace('+', '-').Replace('/', '_');
                generatedSecret = effectiveSecret;
            }

            var profile = new StcpTunnelProfile
            {
                Id = id,
                Name = RequireVisibleText(name, 64, "name"),
                Role = ParseStcpRole(role),
                ServerAddress = RequireVisibleText(serverAddress, 255, "server_address"),
                ServerPort = serverPort,
                ServiceName = RequireVisibleText(serviceName, 64, "service_name"),
                TargetHost = (targetHost ?? string.Empty).Trim(),
                TargetPort = targetPort,
                LocalPort = localPort,
                MaxBytesPerSecond = maxBytesPerSecond,
                Enabled = enabled,
                CredentialTarget = credentialTarget
            };
            profile.Validate();
            StcpProtocol.Validate(profile.ToDefinition(effectiveSecret));
            var created = existing is null;
            try
            {
                StcpCredentialStore.Save(credentialTarget, effectiveSecret);
                _model.AppSettings.SaveStcpTunnel(profile);
            }
            catch
            {
                if (created) { try { StcpCredentialStore.Delete(credentialTarget); } catch { } }
                throw;
            }
            return new McpStcpTunnelSaveResult(ToStcpTunnel(profile, true), created, generatedSecret);
        });
    }

    public Task<McpStcpTunnel> DeleteStcpTunnelAsync(string profileId, CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        return OnUiAsync(() =>
        {
            if (!Guid.TryParse(profileId?.Trim(), out var id)) throw new ArgumentException("profile_id must be a GUID.");
            var profile = _model.AppSettings.GetStcpTunnels().FirstOrDefault(item => item.Id == id)
                ?? throw new McpException("STCP_PROFILE_NOT_FOUND: The saved STCP profile no longer exists.");
            var hadSecret = HasStcpSecret(profile);
            StcpCredentialStore.Delete(profile.CredentialTarget);
            _model.AppSettings.DeleteStcpTunnel(id);
            return ToStcpTunnel(profile, hadSecret);
        });
    }

    public Task<McpConfigurationExportResult> ExportConfigurationAsync(string path, bool overwrite,
        CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("path is required.");
        var fullPath = Path.GetFullPath(path.Trim());
        var parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent))
            throw new McpException("CONFIGURATION_DIRECTORY_NOT_FOUND: The export destination directory does not exist.");
        if (File.Exists(fullPath) && !overwrite)
            throw new McpException("CONFIGURATION_EXISTS: The destination file already exists; pass overwrite=true to replace it.");

        return OnUiAsync(() =>
        {
            var remote = _model.RemoteDebug?.Profiles ?? [];
            var network = _model.GetNetworkPresets();
            var serialBridge = _model.GetSerialBridgePresets();
            var stcp = _model.AppSettings.GetStcpTunnels();
            var debug = _model.AppSettings.GetDebugPresets();
            var bytes = ConfigurationTransferService.Export(remote, network, serialBridge, stcp, debug);
            WriteAtomicFile(fullPath, bytes);
            return new McpConfigurationExportResult(fullPath, bytes.Length, remote.Count, network.Count,
                serialBridge.Count, stcp.Count, debug.Count);
        });
    }

    public Task<McpConfigurationImportResult> ImportConfigurationAsync(string path,
        CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("path is required.");
        var fullPath = Path.GetFullPath(path.Trim());
        if (!File.Exists(fullPath)) throw new McpException("CONFIGURATION_NOT_FOUND: The configuration file does not exist.");
        var length = new FileInfo(fullPath).Length;
        if (length is <= 0 or > ConfigurationTransferService.MaximumFileBytes)
            throw new McpException("CONFIGURATION_TOO_LARGE: The configuration file is empty or exceeds 1 MiB.");
        var imported = ConfigurationTransferService.Import(File.ReadAllBytes(fullPath));
        return OnUiAsync(() =>
        {
            var merged = _model.ImportConfiguration(imported);
            return new McpConfigurationImportResult(fullPath, imported.RemoteProfiles.Count,
                imported.NetworkPresets.Count, imported.SerialBridgePresets.Count, imported.StcpTunnels.Count,
                imported.DebugPresets.Count, merged.Added, merged.Skipped);
        });
    }

    public Task<IReadOnlyList<McpNetworkPreset>> ListNetworkPresetsAsync(CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        return OnUiAsync<IReadOnlyList<McpNetworkPreset>>(() =>
            _model.GetNetworkPresets().Select(ToNetworkPreset).ToArray());
    }

    public Task<McpNetworkPreset> SaveNetworkPresetAsync(string? presetId, string name, string protocol, string mode,
        string localHost, int localPort, string clientLocalAddress, string remoteHost, int remotePort,
        bool autoReconnect, bool treatAsHttp, string mqttTopic, string mqttUsername, bool mqttUseTls,
        CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        var id = ParseOptionalGuid(presetId);
        var preset = new NetworkConnectionPreset
        {
            Id = id ?? Guid.NewGuid(),
            Name = RequireVisibleText(name, 64, "name"),
            Protocol = ParseTransportProtocol(protocol),
            Mode = ParseTransportMode(mode),
            LocalHost = RequireVisibleText(localHost, 255, "local_host"),
            LocalPort = localPort,
            ClientLocalAddress = clientLocalAddress?.Trim() ?? string.Empty,
            RemoteHost = RequireVisibleText(remoteHost, 255, "remote_host"),
            RemotePort = remotePort,
            AutoReconnect = autoReconnect,
            TreatAsHttp = treatAsHttp,
            MqttTopic = mqttTopic?.Trim() ?? string.Empty,
            MqttUsername = mqttUsername?.Trim() ?? string.Empty,
            MqttUseTls = mqttUseTls
        };
        return OnUiAsync(() =>
        {
            _model.SaveNetworkPreset(preset);
            return ToNetworkPreset(preset);
        });
    }

    public Task<McpNetworkPreset> DeleteNetworkPresetAsync(string presetId, CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        if (!Guid.TryParse(presetId?.Trim(), out var id)) throw new ArgumentException("preset_id must be a GUID.");
        return OnUiAsync(() =>
        {
            var preset = _model.GetNetworkPresets().FirstOrDefault(item => item.Id == id)
                ?? throw new McpException("NETWORK_PRESET_NOT_FOUND: The saved network preset no longer exists.");
            _model.DeleteNetworkPreset(id);
            return ToNetworkPreset(preset);
        });
    }

    public Task<IReadOnlyList<McpSerialBridgePreset>> ListSerialBridgePresetsAsync(
        CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        return OnUiAsync<IReadOnlyList<McpSerialBridgePreset>>(() =>
            _model.GetSerialBridgePresets().Select(ToSerialBridgePreset).ToArray());
    }

    public Task<McpSerialBridgePreset> SaveSerialBridgePresetAsync(string? presetId, string name, string host,
        int port, CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        var preset = new SerialBridgeClientPreset
        {
            Id = ParseOptionalGuid(presetId) ?? Guid.NewGuid(),
            Name = RequireVisibleText(name, 64, "name"),
            Host = RequireVisibleText(host, 255, "host"),
            Port = port
        };
        return OnUiAsync(() =>
        {
            _model.SaveSerialBridgePreset(preset);
            return ToSerialBridgePreset(preset);
        });
    }

    public Task<McpSerialBridgePreset> DeleteSerialBridgePresetAsync(string presetId,
        CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        if (!Guid.TryParse(presetId?.Trim(), out var id)) throw new ArgumentException("preset_id must be a GUID.");
        return OnUiAsync(() =>
        {
            var preset = _model.GetSerialBridgePresets().FirstOrDefault(item => item.Id == id)
                ?? throw new McpException("SERIAL_BRIDGE_PRESET_NOT_FOUND: The saved serial bridge preset no longer exists.");
            _model.DeleteSerialBridgePreset(id);
            return ToSerialBridgePreset(preset);
        });
    }

    public Task<IReadOnlyList<McpDebugPreset>> ListDebugPresetsAsync(CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        return OnUiAsync<IReadOnlyList<McpDebugPreset>>(() =>
            _model.AppSettings.GetDebugPresets().Select(ToDebugPreset).ToArray());
    }

    public Task<McpDebugPreset> SaveDebugPresetAsync(string? presetId, string name, string transport, string host,
        int port, string portName, int baudRate, int dataBits, string parity, string stopBits, string flowControl,
        string localHost, int localPort, int timeoutMilliseconds, CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        var endpoint = BuildDebugEndpoint(transport, host, port, portName, baudRate, dataBits, parity, stopBits,
            flowControl) with
        {
            LocalHost = localHost?.Trim() ?? "0.0.0.0",
            LocalPort = localPort,
            TimeoutMilliseconds = timeoutMilliseconds
        };
        DebugConnectionPreset.Validate(endpoint, allowUnconfiguredSerial: false);
        var preset = new DebugConnectionPreset
        {
            Id = ParseOptionalGuid(presetId) ?? Guid.NewGuid(),
            Name = RequireVisibleText(name, 64, "name"),
            Endpoint = endpoint
        };
        return OnUiAsync(() =>
        {
            _model.AppSettings.SaveDebugPreset(preset);
            return ToDebugPreset(preset);
        });
    }

    public Task<McpDebugPreset> DeleteDebugPresetAsync(string presetId, CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        if (!Guid.TryParse(presetId?.Trim(), out var id)) throw new ArgumentException("preset_id must be a GUID.");
        return OnUiAsync(() =>
        {
            var preset = _model.AppSettings.GetDebugPresets().FirstOrDefault(item => item.Id == id)
                ?? throw new McpException("DEBUG_PRESET_NOT_FOUND: The saved debug preset no longer exists.");
            _model.AppSettings.DeleteDebugPreset(id);
            return ToDebugPreset(preset);
        });
    }

    public Task<IReadOnlyList<McpRecordingSource>> ListRecordingSourcesAsync(CancellationToken cancellationToken = default)
    {
        RequireRecordingTools();
        return OnUiAsync<IReadOnlyList<McpRecordingSource>>(() => _tracked.Values
            .Where(session => session.Kind is "serial" or "transport")
            .Select(session => new McpRecordingSource(session.SessionId, session.ToInfo().Title, session.Kind))
            .OrderBy(source => source.Title, StringComparer.CurrentCultureIgnoreCase).ToArray());
    }

    public async Task<McpRecordingTask> StartRecordingAsync(string sessionId, string path, bool overwrite,
        string? requestId, CancellationToken cancellationToken = default)
    {
        RequireRecordingTools();
        var fullPath = NormalizeRecordingOutputPath(path, overwrite);
        var source = await OnUiAsync(() =>
        {
            if (!_tracked.TryGetValue(sessionId ?? string.Empty, out var tracked) || tracked.Kind is not ("serial" or "transport"))
                throw new McpException("RECORDING_SOURCE_NOT_FOUND: The live serial or network session no longer exists.");
            return (tracked.Terminal, tracked.ToInfo().Title, tracked.SessionId);
        });
        var requestKey = RecordingRequestKey("recording_start", requestId);
        lock (_recordingStartSync)
        {
            if (requestKey is not null && _recordingRequests.TryGetValue(requestKey, out var existingId)
                && _recordingTasks.TryGetValue(existingId, out var existing)) return ToRecordingTask(existing);
            var taskId = Guid.NewGuid().ToString("N");
            var entry = new RecordingTaskEntry(taskId, "record", source.SessionId, source.Title, fullPath)
                { Buffer = source.Terminal };
            entry.Writer = new TrafficRecordingWriter(new FileStream(entry.TemporaryPath, FileMode.CreateNew,
                FileAccess.Write, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.WriteThrough), source.Title);
            entry.CaptureHandler = (timestamp, received, data) => CaptureRecording(entry, timestamp, received, data);
            entry.Buffer.TrafficCaptured += entry.CaptureHandler;
            _recordingTasks[taskId] = entry; _recordingTaskOrder.Enqueue(taskId); RememberRecordingRequest(requestKey, taskId);
            entry.Work = ObserveRecordingAsync(entry);
            return ToRecordingTask(entry);
        }
    }

    public async Task<McpRecordingTask> StopRecordingAsync(string taskId, CancellationToken cancellationToken = default)
    {
        RequireRecordingTools();
        var entry = FindRecordingTask(taskId);
        if (entry.Operation != "record") throw new McpException("RECORDING_OPERATION_INVALID: Only a recording task can be stopped.");
        DetachRecordingSource(entry);
        if (entry.Writer is { } writer && entry.State == "recording")
        {
            entry.State = "stopping"; entry.Detail = "正在完成录制文件。"; await writer.DisposeAsync();
        }
        await AwaitRecordingWorkAsync(entry);
        return ToRecordingTask(entry);
    }

    public Task<McpRecordingTask> GetRecordingStatusAsync(string taskId, CancellationToken cancellationToken = default)
    {
        RequireRecordingTools();
        return Task.FromResult(ToRecordingTask(FindRecordingTask(taskId)));
    }

    public async Task<McpRecordingInfo> InspectRecordingAsync(string path, CancellationToken cancellationToken = default)
    {
        RequireRecordingTools();
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("path is required.");
        var fullPath = Path.GetFullPath(path.Trim());
        if (!File.Exists(fullPath)) throw new McpException("RECORDING_NOT_FOUND: The .edbgtrace file does not exist.");
        await using var file = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var recording = await TrafficRecordingFile.LoadAsync(file, cancellationToken);
        return new McpRecordingInfo(fullPath, recording.Source, recording.Records.Count,
            recording.Records.Sum(record => (long)record.Data.Length),
            recording.Records.Count == 0 ? null : recording.Records[0].Timestamp,
            recording.Records.Count == 0 ? null : recording.Records[^1].Timestamp);
    }

    public async Task<McpRecordingTask> ExportRecordingSourceAsync(string sessionId, string path, bool overwrite,
        string? requestId, CancellationToken cancellationToken = default)
    {
        RequireRecordingTools();
        var fullPath = NormalizeRecordingOutputPath(path, overwrite);
        var source = await OnUiAsync(() =>
        {
            if (!_tracked.TryGetValue(sessionId ?? string.Empty, out var tracked) || tracked.Kind is not ("serial" or "transport"))
                throw new McpException("RECORDING_SOURCE_NOT_FOUND: The live serial or network session no longer exists.");
            return (Records: tracked.Terminal.Entries.Select(entry => new TrafficRecord(entry.Timestamp,
                entry.IsReceived, entry.Data.ToArray())).ToArray(), tracked.ToInfo().Title, tracked.SessionId);
        });
        var requestKey = RecordingRequestKey("recording_export", requestId);
        lock (_recordingStartSync)
        {
            if (requestKey is not null && _recordingRequests.TryGetValue(requestKey, out var existingId)
                && _recordingTasks.TryGetValue(existingId, out var existing)) return ToRecordingTask(existing);
            var taskId = Guid.NewGuid().ToString("N");
            var entry = new RecordingTaskEntry(taskId, "export", source.SessionId, source.Title, fullPath)
                { State = "running", Detail = "正在导出会话历史。" };
            _recordingTasks[taskId] = entry; _recordingTaskOrder.Enqueue(taskId); RememberRecordingRequest(requestKey, taskId);
            entry.Work = ExportRecordingCoreAsync(entry, source.Records);
            return ToRecordingTask(entry);
        }
    }

    public async Task<McpRecordingTask> ReplayRecordingAsync(string path, string? targetSessionId, double speed,
        string? requestId, CancellationToken cancellationToken = default)
    {
        RequireRecordingTools();
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("path is required.");
        if (!double.IsFinite(speed) || speed is < 0.1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(speed), "speed must be between 0.1 and 100.");
        var fullPath = Path.GetFullPath(path.Trim());
        if (!File.Exists(fullPath)) throw new McpException("RECORDING_NOT_FOUND: The .edbgtrace file does not exist.");
        SerialSessionViewModel? target = null;
        if (!string.IsNullOrWhiteSpace(targetSessionId))
            target = await OnUiAsync(() => _tracked.TryGetValue(targetSessionId.Trim(), out var tracked)
                ? tracked.Owner as SerialSessionViewModel : null)
                ?? throw new McpException("RECORDING_TARGET_NOT_SERIAL: The target session is not a live serial tab.");
        var requestKey = RecordingRequestKey("recording_replay", requestId);
        lock (_recordingStartSync)
        {
            if (requestKey is not null && _recordingRequests.TryGetValue(requestKey, out var existingId)
                && _recordingTasks.TryGetValue(existingId, out var existing)) return ToRecordingTask(existing);
            var taskId = Guid.NewGuid().ToString("N");
            var entry = new RecordingTaskEntry(taskId, "replay", targetSessionId ?? string.Empty,
                Path.GetFileName(fullPath), fullPath) { State = "loading", Detail = "正在读取录制文件。" };
            _recordingTasks[taskId] = entry; _recordingTaskOrder.Enqueue(taskId); RememberRecordingRequest(requestKey, taskId);
            entry.Work = ReplayRecordingCoreAsync(entry, target, speed);
            return ToRecordingTask(entry);
        }
    }

    public async Task<McpRecordingTask> CancelRecordingTaskAsync(string taskId,
        CancellationToken cancellationToken = default)
    {
        RequireRecordingTools();
        var entry = FindRecordingTask(taskId);
        if (entry.State is "completed" or "failed" or "canceled") return ToRecordingTask(entry);
        entry.State = "canceling"; entry.Detail = "正在取消并清理任务。"; entry.Cancellation.Cancel();
        DetachRecordingSource(entry);
        if (entry.Writer is { } writer) await writer.DisposeAsync();
        await AwaitRecordingWorkAsync(entry);
        entry.State = "canceled"; entry.UpdatedAt = DateTimeOffset.UtcNow;
        return ToRecordingTask(entry);
    }

    public Task<McpBinarySessionInfo> OpenBinaryFileAsync(string path, CancellationToken cancellationToken = default)
    {
        RequireBinaryEditor();
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("path is required.");
        var fullPath = Path.GetFullPath(path.Trim());
        if (!File.Exists(fullPath)) throw new McpException("BINARY_FILE_NOT_FOUND: The selected file does not exist.");
        return OnUiAsync(async () =>
        {
            var sessionId = Guid.NewGuid().ToString("N");
            var window = new BinaryEditorWindow();
            window.Closed += (_, _) => { _binarySessions.TryRemove(sessionId, out var removed); removed?.Gate.Dispose(); };
            window.Show();
            try
            {
                await window.OpenForAutomationAsync(fullPath, cancellationToken);
                var session = new BinaryAutomationSession(sessionId, window);
                _binarySessions[sessionId] = session;
                return ToBinaryInfo(session);
            }
            catch
            {
                await window.CloseForAutomationAsync();
                window.Close();
                throw;
            }
        });
    }

    public Task<McpBinarySessionInfo> GetBinaryStatusAsync(string sessionId,
        CancellationToken cancellationToken = default)
    {
        RequireBinaryEditor();
        return OnUiAsync(() => ToBinaryInfo(FindBinary(sessionId)));
    }

    public async Task<McpBinaryReadResult> ReadBinaryAsync(string sessionId, long offset, int length,
        CancellationToken cancellationToken = default)
    {
        RequireBinaryEditor();
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (length is < 1 or > 65536) throw new ArgumentOutOfRangeException(nameof(length), "length must be 1-65536.");
        var session = FindBinary(sessionId);
        await session.Gate.WaitAsync(cancellationToken);
        try
        {
            var bytes = await OnUiAsync(() => session.Window.ReadForAutomationAsync(offset, length, cancellationToken));
            return new McpBinaryReadResult(sessionId, offset, bytes.Length, Convert.ToBase64String(bytes),
                Convert.ToHexString(bytes));
        }
        finally { session.Gate.Release(); }
    }

    public async Task<McpBinarySearchResult> SearchBinaryAsync(string sessionId, string pattern, string encoding,
        long start, CancellationToken cancellationToken = default)
    {
        RequireBinaryEditor();
        var bytes = DecodeAutomationBytes(pattern, encoding, 256, allowEmpty: false);
        if (start < 0) throw new ArgumentOutOfRangeException(nameof(start));
        var session = FindBinary(sessionId);
        await session.Gate.WaitAsync(cancellationToken);
        try
        {
            var found = await OnUiAsync(() => session.Window.FindForAutomationAsync(bytes, start, cancellationToken));
            return new McpBinarySearchResult(sessionId, found, found >= 0);
        }
        finally { session.Gate.Release(); }
    }

    public async Task<McpBinarySessionInfo> ReplaceBinaryAsync(string sessionId, long offset, string data,
        string encoding, CancellationToken cancellationToken = default)
    {
        RequireBinaryEditor();
        var bytes = DecodeAutomationBytes(data, encoding, 256, allowEmpty: false);
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        var session = FindBinary(sessionId);
        await session.Gate.WaitAsync(cancellationToken);
        try
        {
            await OnUiTaskAsync(() => session.Window.ReplaceForAutomationAsync(offset, bytes, cancellationToken));
            return await OnUiAsync(() => ToBinaryInfo(session));
        }
        finally { session.Gate.Release(); }
    }

    public async Task<McpBinarySessionInfo> UndoBinaryAsync(string sessionId,
        CancellationToken cancellationToken = default)
    {
        RequireBinaryEditor();
        var session = FindBinary(sessionId);
        await session.Gate.WaitAsync(cancellationToken);
        try
        {
            await OnUiTaskAsync(() => session.Window.UndoForAutomationAsync());
            return await OnUiAsync(() => ToBinaryInfo(session));
        }
        finally { session.Gate.Release(); }
    }

    public async Task<McpBinarySessionInfo> RedoBinaryAsync(string sessionId,
        CancellationToken cancellationToken = default)
    {
        RequireBinaryEditor();
        var session = FindBinary(sessionId);
        await session.Gate.WaitAsync(cancellationToken);
        try
        {
            await OnUiTaskAsync(() => session.Window.RedoForAutomationAsync());
            return await OnUiAsync(() => ToBinaryInfo(session));
        }
        finally { session.Gate.Release(); }
    }

    public async Task<McpBinaryMutationResult> SaveBinaryAsync(string sessionId, string? path,
        CancellationToken cancellationToken = default)
    {
        RequireBinaryEditor();
        var session = FindBinary(sessionId);
        var target = string.IsNullOrWhiteSpace(path)
            ? await OnUiAsync(() => session.Window.AutomationFilePath)
            : NormalizeOutputPath(path, "path");
        await session.Gate.WaitAsync(cancellationToken);
        try
        {
            var modified = await OnUiAsync(() => session.Window.AutomationModifiedBytes);
            await OnUiTaskAsync(() => session.Window.SaveForAutomationAsync(target, cancellationToken));
            return new McpBinaryMutationResult(sessionId, "save", 0, modified, true, target);
        }
        finally { session.Gate.Release(); }
    }

    public async Task CloseBinaryAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        RequireBinaryEditor();
        if (!_binarySessions.TryRemove(sessionId, out var session)) return;
        await session.Gate.WaitAsync(cancellationToken);
        try
        {
            await OnUiTaskAsync(async () =>
            {
                await session.Window.CloseForAutomationAsync();
                session.Window.Close();
            });
        }
        finally
        {
            session.Gate.Release();
            session.Gate.Dispose();
        }
    }

    public Task<McpTlsArtifactResult> GenerateTlsKeyAsync(string algorithm, string privateKeyPath,
        string publicKeyPath, bool overwrite, CancellationToken cancellationToken = default)
    {
        RequireTlsCertificateTools();
        var privatePath = PrepareTlsOutputPath(privateKeyPath, overwrite);
        var publicPath = PrepareTlsOutputPath(publicKeyPath, overwrite);
        if (string.Equals(privatePath, publicPath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Private-key and public-key paths must differ.");
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = CertificateCryptoService.GenerateKey(ParseCertificateAlgorithm(algorithm));
            WriteTextAtomically(privatePath, key.PrivateKeyPem);
            WriteTextAtomically(publicPath, key.PublicKeyPem);
            return new McpTlsArtifactResult("generate_key", string.Empty, privatePath, publicPath,
                string.Empty, string.Empty, null);
        }, cancellationToken);
    }

    public Task<McpTlsArtifactResult> GenerateTlsCsrAsync(string algorithm, string subject,
        IReadOnlyList<string> subjectAlternativeNames, string csrPath, string privateKeyPath,
        string publicKeyPath, bool overwrite, CancellationToken cancellationToken = default)
    {
        RequireTlsCertificateTools();
        var csr = PrepareTlsOutputPath(csrPath, overwrite);
        var privatePath = PrepareTlsOutputPath(privateKeyPath, overwrite);
        var publicPath = PrepareTlsOutputPath(publicKeyPath, overwrite);
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var artifact = CertificateCryptoService.CreateSigningRequest(ParseCertificateAlgorithm(algorithm),
                subject ?? string.Empty, subjectAlternativeNames ?? []);
            WriteTextAtomically(csr, artifact.RequestPem);
            WriteTextAtomically(privatePath, artifact.Key.PrivateKeyPem);
            WriteTextAtomically(publicPath, artifact.Key.PublicKeyPem);
            return new McpTlsArtifactResult("generate_csr", string.Empty, privatePath, publicPath, csr,
                string.Empty, null);
        }, cancellationToken);
    }

    public Task<McpTlsArtifactResult> GenerateTlsCertificateAsync(string algorithm, string subject,
        IReadOnlyList<string> subjectAlternativeNames, int validDays, bool certificateAuthority,
        bool serverAuthentication, bool clientAuthentication, string certificatePath,
        string privateKeyPath, string publicKeyPath, bool overwrite, CancellationToken cancellationToken = default)
    {
        RequireTlsCertificateTools();
        var certificate = PrepareTlsOutputPath(certificatePath, overwrite);
        var privatePath = PrepareTlsOutputPath(privateKeyPath, overwrite);
        var publicPath = PrepareTlsOutputPath(publicKeyPath, overwrite);
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var artifact = CertificateCryptoService.CreateSelfSigned(ParseCertificateAlgorithm(algorithm),
                subject ?? string.Empty, subjectAlternativeNames ?? [], validDays, certificateAuthority,
                serverAuthentication, clientAuthentication);
            WriteTextAtomically(certificate, artifact.CertificatePem);
            WriteTextAtomically(privatePath, artifact.Key.PrivateKeyPem);
            WriteTextAtomically(publicPath, artifact.Key.PublicKeyPem);
            return new McpTlsArtifactResult("generate_certificate", certificate, privatePath, publicPath,
                string.Empty, string.Empty, null);
        }, cancellationToken);
    }

    public Task<McpTlsArtifactResult> IssueTlsCertificateAsync(string csrPath, string caCertificatePath,
        string caPrivateKeyPath, int validDays, string outputPath, bool overwrite,
        CancellationToken cancellationToken = default)
    {
        RequireTlsCertificateTools();
        var csrPathFull = RequireExistingFilePath(csrPath, "csr_path");
        var caCertificateFull = RequireExistingFilePath(caCertificatePath, "ca_certificate_path");
        var caKeyFull = RequireExistingFilePath(caPrivateKeyPath, "ca_private_key_path");
        var output = PrepareTlsOutputPath(outputPath, overwrite);
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var requestPem = File.ReadAllText(csrPathFull);
            var requestDer = CertificateCryptoService.ReadPem(requestPem, "CERTIFICATE REQUEST");
            var caDer = CertificateCryptoService.ReadCertificate(caCertificateFull);
            var caKeyPem = File.ReadAllText(caKeyFull);
            var issuedDer = CertificateCryptoService.IssueCertificate(requestDer, caDer, caKeyPem, validDays);
            WriteTextAtomically(output, CertificateCryptoService.ToPem("CERTIFICATE", issuedDer));
            return new McpTlsArtifactResult("issue_certificate", output, string.Empty, string.Empty,
                string.Empty, string.Empty, null);
        }, cancellationToken);
    }

    public Task<McpTlsCertificateInfo> InspectTlsCertificateAsync(string path,
        CancellationToken cancellationToken = default)
    {
        RequireTlsCertificateTools();
        var fullPath = RequireExistingFilePath(path, "path");
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var details = CertificateCryptoService.InspectCertificate(CertificateCryptoService.ReadCertificate(fullPath));
            return new McpTlsCertificateInfo(fullPath, details.Subject, details.Issuer, details.SerialNumber,
                details.NotBefore, details.NotAfter, details.SignatureAlgorithm, details.PublicKeyAlgorithm,
                details.PublicKeySize, details.SubjectAlternativeNames, details.KeyUsage,
                details.ExtendedKeyUsage, details.Sha256, details.IsCertificateAuthority);
        }, cancellationToken);
    }

    public Task<McpTlsArtifactResult> ImportTlsPkcs12Async(string path, string password,
        string certificatePath, string privateKeyPath, bool overwrite, CancellationToken cancellationToken = default)
    {
        RequireTlsCertificateTools();
        var input = RequireExistingFilePath(path, "path");
        var certificate = PrepareTlsOutputPath(certificatePath, overwrite);
        var privatePath = PrepareTlsOutputPath(privateKeyPath, overwrite);
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var imported = CertificateCryptoService.ImportPkcs12(CertificateCryptoService.ReadFile(input),
                password ?? string.Empty);
            WriteTextAtomically(certificate, imported.CertificatePem);
            WriteTextAtomically(privatePath, imported.PrivateKeyPem);
            return new McpTlsArtifactResult("import_pkcs12", certificate, privatePath, string.Empty,
                string.Empty, string.Empty, null);
        }, cancellationToken);
    }

    public Task<McpTlsArtifactResult> ExportTlsPkcs12Async(string certificatePath, string privateKeyPath,
        string? password, string outputPath, bool overwrite, CancellationToken cancellationToken = default)
    {
        RequireTlsCertificateTools();
        var certificate = RequireExistingFilePath(certificatePath, "certificate_path");
        var privatePath = RequireExistingFilePath(privateKeyPath, "private_key_path");
        var output = PrepareTlsOutputPath(outputPath, overwrite);
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var effectivePassword = string.IsNullOrEmpty(password)
                ? Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).TrimEnd('=')
                    .Replace('+', '-').Replace('/', '_')
                : password;
            var certificateDer = CertificateCryptoService.ReadCertificate(certificate);
            var privateKeyPem = File.ReadAllText(privatePath);
            var bytes = CertificateCryptoService.ExportPkcs12(certificateDer, privateKeyPem, effectivePassword);
            WriteAtomicFile(output, bytes);
            return new McpTlsArtifactResult("export_pkcs12", string.Empty, string.Empty, string.Empty,
                string.Empty, output, string.IsNullOrEmpty(password) ? effectivePassword : null);
        }, cancellationToken);
    }

    public Task<IReadOnlyList<McpTerminalProfile>> ListTerminalProfilesAsync(CancellationToken cancellationToken = default) => OnUiAsync<IReadOnlyList<McpTerminalProfile>>(() =>
    {
        var profiles = new List<McpTerminalProfile>
        {
            new("local", "local", string.Empty, 0, string.Empty, true)
        };
        if (_model.RemoteDebug is { } remote)
        {
            profiles.AddRange(remote.Profiles
                .Where(profile => profile.Protocol is RemoteProtocol.Ssh or RemoteProtocol.Telnet)
                .Select(profile => new McpTerminalProfile(profile.Name, profile.Protocol.ToString().ToLowerInvariant(),
                    profile.Host, profile.Port, profile.Username, false)));
        }
        return profiles;
    });
    public Task<IReadOnlyList<McpDesktopProfile>> ListDesktopProfilesAsync(CancellationToken cancellationToken = default) => OnUiAsync<IReadOnlyList<McpDesktopProfile>>(() =>
    {
        if (_model.RemoteDebug is not { } remote) return [];
        var open = remote.DesktopSessions.Where(session => !session.IsDisposed).ToArray();
        return remote.Profiles.Where(profile => profile.Protocol == RemoteProtocol.Vnc)
            .Select(profile =>
            {
                var session = open.FirstOrDefault(item => string.Equals(item.Profile.Name, profile.Name, StringComparison.OrdinalIgnoreCase));
                return new McpDesktopProfile(profile.Name, "vnc", profile.Host, profile.Port, session is not null, session?.IsConnected == true);
            }).ToArray();
    });

    public async Task<McpSessionInfo> OpenDesktopAsync(string profileName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(profileName)) throw new ArgumentException("profile_name is required.");
        if (!_settings.AllowDesktopScreenshots && !_settings.AllowDesktopInput)
            throw new InvalidOperationException("Desktop screenshot and input capabilities are both disabled in MCP settings.");
        var desktop = await OnUiAsync(async () =>
        {
            var remote = _model.RemoteDebug ?? throw new InvalidOperationException("远程调试工作区不可用。");
            return await remote.OpenDesktopProfileForAutomationAsync(profileName.Trim(), cancellationToken);
        });
        return await OnUiAsync(() => ToDesktopSessionInfo(desktop));
    }

    public async Task<McpDesktopScreenshot> CaptureDesktopScreenshotAsync(string sessionId, long afterFrameSequence,
        int waitMs, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowDesktopScreenshots) throw new InvalidOperationException("Desktop screenshots are disabled in MCP settings.");
        var automation = await OnUiAsync(() => FindDesktopAutomation(sessionId));
        var capture = await automation.CaptureAsync(Math.Max(0, afterFrameSequence), Math.Clamp(waitMs, 0, 30000), cancellationToken);
        return new McpDesktopScreenshot(sessionId, automation.Protocol, capture.Width, capture.Height,
            capture.FrameSequence, "image/png", capture.PngBytes);
    }

    public async Task<McpDesktopInputResult> DesktopPointerAsync(string sessionId, int x, int y, string action,
        string button, int amount, string? requestId, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowDesktopInput) throw new InvalidOperationException("Desktop input is disabled in MCP settings.");
        return await DesktopInputOnceAsync(sessionId, requestId, async () =>
        {
            var automation = await OnUiAsync(() => FindDesktopAutomation(sessionId));
            await automation.PointerAsync(x, y, action, button, amount, cancellationToken);
            return new McpDesktopInputResult(sessionId, $"pointer:{action}", automation.FrameSequence, requestId, false);
        });
    }

    public async Task<McpDesktopInputResult> DesktopKeyAsync(string sessionId, string key, string action,
        string? requestId, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowDesktopInput) throw new InvalidOperationException("Desktop input is disabled in MCP settings.");
        return await DesktopInputOnceAsync(sessionId, requestId, async () =>
        {
            var automation = await OnUiAsync(() => FindDesktopAutomation(sessionId));
            await automation.KeyAsync(key, action, cancellationToken);
            return new McpDesktopInputResult(sessionId, $"key:{action}", automation.FrameSequence, requestId, false);
        });
    }

    public async Task<McpDesktopInputResult> DesktopHotkeyAsync(string sessionId, IReadOnlyList<string> keys,
        string? requestId, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowDesktopInput) throw new InvalidOperationException("Desktop input is disabled in MCP settings.");
        return await DesktopInputOnceAsync(sessionId, requestId, async () =>
        {
            var automation = await OnUiAsync(() => FindDesktopAutomation(sessionId));
            await automation.HotkeyAsync(keys, cancellationToken);
            return new McpDesktopInputResult(sessionId, "hotkey", automation.FrameSequence, requestId, false);
        });
    }

    public async Task<McpDesktopInputResult> DesktopTextAsync(string sessionId, string text, string? requestId,
        CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowDesktopInput) throw new InvalidOperationException("Desktop input is disabled in MCP settings.");
        return await DesktopInputOnceAsync(sessionId, requestId, async () =>
        {
            var automation = await OnUiAsync(() => FindDesktopAutomation(sessionId));
            await automation.TextAsync(text, cancellationToken);
            return new McpDesktopInputResult(sessionId, "text", automation.FrameSequence, requestId, false);
        });
    }

    public async Task CloseDesktopAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var desktop = await OnUiAsync(() => FindDesktop(sessionId));
        await OnUiAsync(() => _model.RemoteDebug!.CloseDesktop(desktop));
    }
    public Task<IReadOnlyList<McpSerialPortInfo>> ListSerialPortsAsync(CancellationToken cancellationToken = default) => OnUiAsync<IReadOnlyList<McpSerialPortInfo>>(() =>
        _model.SerialPorts.Select(row => new McpSerialPortInfo(row.PortName, row.DisplayName, row.Description,
            row.Manufacturer, row.IsAvailable, row.IsShared, _model.IsSerialPortInUse(row.PortName))).ToArray());

    public async Task<McpSessionInfo> OpenSerialAsync(string portName, int baudRate, int dataBits, string parity,
        string stopBits, string flowControl, bool dtr, bool rts, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(portName)) throw new ArgumentException("port_name is required.");
        if (baudRate is < 50 or > 4_000_000) throw new ArgumentOutOfRangeException(nameof(baudRate));
        if (dataBits is < 5 or > 8) throw new ArgumentOutOfRangeException(nameof(dataBits));
        var settings = new SerialPortSettings
        {
            PortName = portName.Trim(),
            BaudRate = baudRate,
            DataBits = dataBits,
            Parity = ParseParity(parity),
            StopBits = ParseStopBits(stopBits),
            Handshake = ParseFlowControl(flowControl),
            DtrEnable = dtr,
            RtsEnable = rts
        };
        var session = await OnUiAsync(async () =>
        {
            var created = _model.AddSerialSession();
            try { await created.OpenForAutomationAsync(settings, cancellationToken); return created; }
            catch (InvalidOperationException ex) when (ex.Message.StartsWith("PORT_BUSY", StringComparison.Ordinal))
            {
                await _model.CloseSerialSessionAsync(created);
                throw new McpException(ex.Message);
            }
            catch { await _model.CloseSerialSessionAsync(created); throw; }
        });
        await EnsureTrackedAsync();
        return _tracked[session.AutomationId].ToInfo();
    }

    public async Task<McpSerialForceOpenResult> ForceOpenSerialAsync(string portName, int baudRate, int dataBits,
        string parity, string stopBits, string flowControl, bool dtr, bool rts,
        CancellationToken cancellationToken = default)
    {
        RequireHighRisk();
        if (string.IsNullOrWhiteSpace(portName)) throw new ArgumentException("port_name is required.");
        if (baudRate is < 50 or > 4_000_000) throw new ArgumentOutOfRangeException(nameof(baudRate));
        if (dataBits is < 5 or > 8) throw new ArgumentOutOfRangeException(nameof(dataBits));
        var settings = new SerialPortSettings
        {
            PortName = portName.Trim(),
            BaudRate = baudRate,
            DataBits = dataBits,
            Parity = ParseParity(parity),
            StopBits = ParseStopBits(stopBits),
            Handshake = ParseFlowControl(flowControl),
            DtrEnable = dtr,
            RtsEnable = rts
        };
        var operation = await OnUiAsync(async () =>
        {
            var created = _model.AddSerialSession();
            try
            {
                created.RefreshPorts(_model.SerialPorts.ToArray());
                var port = created.FindPort(settings.PortName)
                    ?? throw new McpException($"SERIAL_PORT_NOT_FOUND: Serial port '{settings.PortName}' is not present.");
                if (!port.IsAvailable) throw new McpException($"SERIAL_PORT_OFFLINE: Serial port '{settings.PortName}' is offline.");
                if (!_model.CanRecoverSerialPort(port))
                    throw new McpException("PORT_BUSY: The serial port is already shared, remotely published, or owned by this application.");
                using var attempt = await _model.SerialPortAccessRecovery.InspectAsync(settings.PortName, cancellationToken);
                var owners = attempt.Owners.Select(owner => new McpSerialOwner(owner.ProcessId, owner.ProcessName, owner.HandleCount)).ToArray();
                if (owners.Length == 0)
                    throw new McpException("SERIAL_OWNER_NOT_FOUND: No releasable foreign handle owner was found. Try a normal serial_open first.");
                var release = await attempt.ReleaseAsync(cancellationToken);
                if (release.Errors.Count > 0)
                    throw new McpException("SERIAL_RELEASE_PARTIAL: " + string.Join(" | ", release.Errors));
                await created.OpenForAutomationAsync(settings, cancellationToken);
                return (Session: created, Owners: owners, ReleasedHandles: release.ReleasedHandles);
            }
            catch
            {
                await _model.CloseSerialSessionAsync(created);
                throw;
            }
        });
        await EnsureTrackedAsync();
        return new McpSerialForceOpenResult(_tracked[operation.Session.AutomationId].ToInfo(), operation.Owners,
            operation.ReleasedHandles, []);
    }
    public async Task<McpReadPage> ReadSerialAsync(string sessionId, long afterSequence, int maxBytes, int waitMs, CancellationToken cancellationToken = default)
    {
        await EnsureTrackedAsync();
        var tracked = FindTracked(sessionId, "serial");
        return await tracked.Buffer.ReadAsync(sessionId, afterSequence, maxBytes, waitMs, tracked.State, cancellationToken);
    }

    public async Task<McpWriteResult> WriteSerialAsync(string sessionId, string data, string encoding, bool appendCrLf, string? requestId, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowSerialWrites) throw new InvalidOperationException("Serial writes are disabled in MCP settings.");
        var bytes = DecodePayload(data, encoding, appendCrLf);
        var tracked = await FindTrackedAsync(sessionId, "serial");
        return await WriteOnceAsync(sessionId, requestId, () => WriteThroughUiAsync(tracked, () => FindSerial(sessionId).WriteAutomationAsync(bytes, cancellationToken), bytes, requestId, cancellationToken));
    }

    public async Task SetSerialControlLinesAsync(string sessionId, bool dtr, bool rts, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowSerialWrites) throw new InvalidOperationException("Serial control-line changes are disabled in MCP settings.");
        var session = await OnUiAsync(() => FindSerial(sessionId));
        await session.SetControlLinesAutomationAsync(dtr, rts, cancellationToken);
    }

    public async Task CloseSerialAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var session = await OnUiAsync(() => FindSerial(sessionId));
        await OnUiTaskAsync(() => _model.CloseSerialSessionAsync(session));
        RemoveTracked(sessionId);
    }
    public async Task<McpSessionInfo> OpenTransportAsync(string protocol, string mode, string localHost, int localPort,
        string remoteHost, int remotePort, bool autoReconnect, bool lockFirstUdpPeer, CancellationToken cancellationToken = default)
    {
        var transportProtocol = ParseProtocol(protocol);
        var transportMode = ParseMode(mode);
        var vm = await OnUiAsync(async () =>
        {
            var options = new TransportOptions
            {
                Protocol = transportProtocol,
                Mode = transportMode,
                LocalHost = string.IsNullOrWhiteSpace(localHost) ? "127.0.0.1" : localHost.Trim(),
                LocalPort = localPort is >= 0 and <= 65535 ? localPort : 0,
                RemoteHost = string.IsNullOrWhiteSpace(remoteHost) ? "127.0.0.1" : remoteHost.Trim(),
                RemotePort = remotePort is >= 1 and <= 65535 ? remotePort : 9000,
                AutoReconnect = autoReconnect,
                LockFirstUdpPeer = lockFirstUdpPeer,
                MqttTopic = "embeddesk"
            };
            var created = _model.AddNetworkSession(options);
            try { await created.StartAsync(cancellationToken); return created; }
            catch { await _model.RemoveNetworkSessionAsync(created); throw; }
        });
        await EnsureTrackedAsync();
        return _tracked[vm.AutomationId].ToInfo();
    }

    public async Task<McpSessionInfo> OpenMqttAsync(string host, int port, string clientId, string username, string password,
        bool useTls, string caCertificatePath, string clientCertificatePath, string clientCertificatePassword,
        IReadOnlyList<McpMqttSubscription> subscriptions, string publishTopic, int qualityOfService, bool retain,
        bool cleanSession, int keepAliveSeconds, int protocolVersion, string willTopic, string willPayload,
        int willQualityOfService, bool willRetain, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("host is required.");
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (qualityOfService is < 0 or > 2 || willQualityOfService is < 0 or > 2)
            throw new ArgumentOutOfRangeException(nameof(qualityOfService), "MQTT QoS must be 0, 1 or 2.");
        if (protocolVersion is not (4 or 5)) throw new ArgumentOutOfRangeException(nameof(protocolVersion));
        var normalizedSubscriptions = (subscriptions ?? []).Where(item => !string.IsNullOrWhiteSpace(item.Topic))
            .Select(item => new McpMqttSubscription(item.Topic.Trim(), item.QualityOfService)).ToArray();
        if (normalizedSubscriptions.Length == 0) throw new ArgumentException("At least one subscription topic is required.");
        if (normalizedSubscriptions.Any(item => item.QualityOfService is < 0 or > 2))
            throw new ArgumentOutOfRangeException(nameof(subscriptions), "MQTT QoS must be 0, 1 or 2.");
        var caPath = NormalizeOptionalExistingFile(caCertificatePath, "ca_certificate_path");
        var clientCertPath = NormalizeOptionalExistingFile(clientCertificatePath, "client_certificate_path");
        var vm = await OnUiAsync(async () =>
        {
            var options = new TransportOptions
            {
                Protocol = TransportProtocol.Mqtt,
                Mode = TransportMode.Client,
                LocalHost = "127.0.0.1",
                LocalPort = 0,
                RemoteHost = host.Trim(),
                RemotePort = port,
                AutoReconnect = true,
                MqttClientId = clientId?.Trim() ?? string.Empty,
                MqttUsername = username ?? string.Empty,
                MqttPassword = password ?? string.Empty,
                MqttUseTls = useTls,
                MqttTopic = normalizedSubscriptions[0].Topic,
                MqttSubscribeTopics = normalizedSubscriptions.Select(item => item.Topic).ToArray(),
                MqttPublishTopic = string.IsNullOrWhiteSpace(publishTopic) ? normalizedSubscriptions[0].Topic : publishTopic.Trim(),
                MqttQualityOfService = qualityOfService,
                MqttRetain = retain,
                MqttCleanSession = cleanSession,
                MqttKeepAliveSeconds = keepAliveSeconds,
                MqttProtocolVersion = protocolVersion,
                MqttCaCertificatePath = caPath,
                MqttClientCertificatePath = clientCertPath,
                MqttClientCertificatePassword = clientCertificatePassword ?? string.Empty,
                MqttWillTopic = willTopic?.Trim() ?? string.Empty,
                MqttWillPayload = willPayload ?? string.Empty,
                MqttWillQualityOfService = willQualityOfService,
                MqttWillRetain = willRetain
            };
            var created = _model.AddNetworkSession(options);
            try { await created.StartAsync(cancellationToken); return created; }
            catch { await _model.RemoveNetworkSessionAsync(created); throw; }
        });
        await EnsureTrackedAsync();
        return _tracked[vm.AutomationId].ToInfo();
    }

    public Task<IReadOnlyList<McpMqttSubscription>> ListMqttSubscriptionsAsync(string sessionId,
        CancellationToken cancellationToken = default)
    {
        var mqtt = FindMqtt(sessionId);
        return Task.FromResult<IReadOnlyList<McpMqttSubscription>>(mqtt.Subscriptions
            .Select(item => new McpMqttSubscription(item.Topic, item.QualityOfService)).ToArray());
    }

    public async Task<IReadOnlyList<McpMqttSubscription>> SubscribeMqttAsync(string sessionId,
        IReadOnlyList<McpMqttSubscription> subscriptions, CancellationToken cancellationToken = default)
    {
        var mqtt = FindMqtt(sessionId);
        var normalized = (subscriptions ?? []).Select(item => new MqttSubscription(item.Topic?.Trim() ?? string.Empty,
            item.QualityOfService)).ToArray();
        await mqtt.SubscribeAsync(normalized, cancellationToken);
        return await ListMqttSubscriptionsAsync(sessionId, cancellationToken);
    }

    public async Task<IReadOnlyList<McpMqttSubscription>> UnsubscribeMqttAsync(string sessionId,
        IReadOnlyList<string> topics, CancellationToken cancellationToken = default)
    {
        var mqtt = FindMqtt(sessionId);
        await mqtt.UnsubscribeAsync(topics ?? [], cancellationToken);
        return await ListMqttSubscriptionsAsync(sessionId, cancellationToken);
    }

    public async Task<McpMqttPublishResult> PublishMqttAsync(string sessionId, string topic, string data,
        string encoding, int qualityOfService, bool retain, string? requestId,
        CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowTransportWrites) throw new InvalidOperationException("Network transport writes are disabled in MCP settings.");
        if (string.IsNullOrWhiteSpace(topic)) throw new ArgumentException("topic is required.");
        if (qualityOfService is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(qualityOfService));
        var mqtt = FindMqtt(sessionId);
        var bytes = DecodePayload(data, encoding, appendCrLf: false);
        return await PublishMqttOnceAsync(sessionId, requestId, async () =>
        {
            await mqtt.PublishAsync(topic.Trim(), bytes, qualityOfService, retain, cancellationToken);
            return new McpMqttPublishResult(sessionId, topic.Trim(), qualityOfService, retain, bytes.Length, requestId, false);
        });
    }
    public async Task<McpReadPage> ReadTransportAsync(string sessionId, long afterSequence, int maxBytes, int waitMs, CancellationToken cancellationToken = default)
    {
        await EnsureTrackedAsync();
        var tracked = FindTracked(sessionId, "transport");
        return await tracked.Buffer.ReadAsync(sessionId, afterSequence, maxBytes, waitMs, tracked.State, cancellationToken);
    }

    public async Task<McpWriteResult> WriteTransportAsync(string sessionId, string data, string encoding, string? remoteEndpoint, string? requestId, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowTransportWrites) throw new InvalidOperationException("Network transport writes are disabled in MCP settings.");
        var bytes = DecodePayload(data, encoding, appendCrLf: false);
        var tracked = await FindTrackedAsync(sessionId, "transport");
        return await WriteOnceAsync(sessionId, requestId, () => WriteThroughUiAsync(tracked, () => FindTransport(sessionId).WriteAutomationAsync(bytes, remoteEndpoint, cancellationToken), bytes, requestId, cancellationToken));
    }

    public async Task CloseTransportAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var session = await OnUiAsync(() => FindTransport(sessionId));
        await OnUiTaskAsync(() => _model.RemoveNetworkSessionAsync(session));
        RemoveTracked(sessionId);
    }

    public async Task<McpSessionInfo> OpenTerminalAsync(string profileName, CancellationToken cancellationToken = default)
    {
        var name = profileName?.Trim() ?? string.Empty;
        if (name.Length == 0) throw new ArgumentException("profile_name is required.");
        if (name.Equals("local", StringComparison.OrdinalIgnoreCase))
        {
            var shell = await OnUiAsync(() => _model.RemoteDebug?.AddLocalShell(autoStart: true)
                ?? throw new InvalidOperationException("本地终端工作区不可用。"));
            await EnsureTrackedAsync();
            return _tracked[shell.AutomationId].ToInfo();
        }
        var session = await OnUiAsync(() => _model.RemoteDebug?.OpenProfileForAutomationAsync(name, cancellationToken)
            ?? throw new InvalidOperationException("远程调试工作区不可用。"));
        await EnsureTrackedAsync();
        return _tracked[session.AutomationId].ToInfo();
    }

    public async Task<McpReadPage> ReadTerminalAsync(string sessionId, long afterSequence, int maxBytes, int waitMs, CancellationToken cancellationToken = default)
    {
        await EnsureTrackedAsync();
        var tracked = FindTracked(sessionId, "terminal");
        return await tracked.Buffer.ReadAsync(sessionId, afterSequence, maxBytes, waitMs, tracked.State, cancellationToken);
    }

    public async Task<McpWriteResult> WriteTerminalAsync(string sessionId, string text, bool appendNewLine, string? requestId, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowTerminalWrites) throw new InvalidOperationException("Terminal writes are disabled in MCP settings.");
        var payload = appendNewLine ? text + "\r" : text;
        var bytes = Encoding.UTF8.GetBytes(payload);
        var tracked = await FindTrackedAsync(sessionId, "terminal");
        if (tracked.Owner is LocalShellViewModel local)
            return await WriteOnceAsync(sessionId, requestId, () => WriteThroughUiAsync(tracked, () => local.SendAsync(payload), bytes, requestId, cancellationToken, manualTx: true));
        return await WriteOnceAsync(sessionId, requestId, () => WriteThroughUiAsync(tracked, () => FindRemote(sessionId).SendTerminalInputAsync(payload), bytes, requestId, cancellationToken));
    }

    public async Task ResizeTerminalAsync(string sessionId, int columns, int rows, CancellationToken cancellationToken = default)
    {
        var session = await OnUiAsync(() => FindTerminalOwner(sessionId));
        if (session is LocalShellViewModel local) await OnUiTaskAsync(() => local.ResizeAsync(columns, rows));
        else await OnUiTaskAsync(() => ((RemoteWorkspaceViewModel)session).ResizeTerminalAsync(columns, rows));
    }

    public async Task CloseTerminalAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        var owner = await OnUiAsync(() => FindTerminalOwner(sessionId));
        if (owner is LocalShellViewModel local) await OnUiTaskAsync(() => _model.RemoteDebug!.CloseLocalShellAsync(local));
        else await OnUiTaskAsync(() => _model.RemoteDebug!.CloseSessionForAutomationAsync((RemoteWorkspaceViewModel)owner));
        RemoveTracked(sessionId);
    }

    public async Task<McpRemoteCommandResult> ExecuteRemoteCommandAsync(string sessionId, string command, int timeoutMs, int maxOutputBytes, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowRemoteExec) throw new InvalidOperationException("Remote command execution is disabled in MCP settings.");
        var session = await OnUiAsync(() => FindRemote(sessionId));
        var result = await session.ExecuteCommandForAutomationAsync(command, TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 1000, 300000)), maxOutputBytes, cancellationToken);
        return new McpRemoteCommandResult(sessionId, result.ExitCode, result.Stdout, result.Stderr, result.StdoutTruncated, result.StderrTruncated, result.ElapsedMilliseconds);
    }

    public async Task<IReadOnlyList<McpRemoteFileEntry>> ListRemoteFilesAsync(string sessionId, string path, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowRemoteFiles) throw new InvalidOperationException("Remote files are disabled in MCP settings.");
        var session = await OnUiAsync(() => FindRemote(sessionId).Session ?? throw new InvalidOperationException("远程会话尚未创建。"));
        var entries = await session.ListDirectoryAsync(path, cancellationToken);
        return entries.Select(entry => new McpRemoteFileEntry(entry.Name, entry.FullPath, entry.IsDirectory, entry.Size, entry.Modified, entry.Permissions)).ToArray();
    }

    public async Task<McpRemoteTextFile> ReadRemoteTextFileAsync(string sessionId, string path, int maxBytes, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowRemoteFiles) throw new InvalidOperationException("Remote files are disabled in MCP settings.");
        maxBytes = Math.Clamp(maxBytes, 1024, 4 * 1024 * 1024);
        var session = await OnUiAsync(() => FindRemote(sessionId).Session ?? throw new InvalidOperationException("远程会话尚未创建。"));
        var temp = Path.Combine(Path.GetTempPath(), $"embeddesk-mcp-{Guid.NewGuid():N}.txt");
        try
        {
            await session.DownloadPreviewAsync(path, temp, maxBytes, cancellationToken);
            var info = new FileInfo(temp);
            if (!info.Exists) throw new IOException("远程文件未生成预览缓存。");
            var text = await File.ReadAllTextAsync(temp, Encoding.UTF8, cancellationToken);
            return new McpRemoteTextFile(sessionId, path, text, info.Length, info.Length >= maxBytes);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public async Task<McpRemoteFileWriteResult> WriteRemoteTextFileAsync(string sessionId, string path, string text,
        string encoding, bool overwrite, string? requestId, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowRemoteFileWrites) throw new InvalidOperationException("Remote file writes are disabled in MCP settings.");
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("path is required.");
        var bytes = DecodePayload(text, encoding, appendCrLf: false);
        if (bytes.Length > 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(text), "Remote file data is limited to 1 MiB per call.");
        var (parent, name) = SplitRemotePath(path);
        var session = await OnUiAsync(() => FindRemote(sessionId).Session ?? throw new InvalidOperationException("远程会话尚未创建。"));
        return await WriteRemoteFileOnceAsync(sessionId, requestId, async () =>
        {
            if (!overwrite && await FindRemoteEntryAsync(session, parent, name, cancellationToken) is not null)
                throw new McpException($"REMOTE_FILE_EXISTS: Remote path '{path}' already exists. Set overwrite=true to replace it.");
            var temp = Path.Combine(Path.GetTempPath(), $"embeddesk-mcp-{Guid.NewGuid():N}.upload");
            try
            {
                await File.WriteAllBytesAsync(temp, bytes, cancellationToken);
                await session.UploadFileAsync(temp, path.Trim(), cancellationToken);
                return new McpRemoteFileWriteResult(sessionId, path.Trim(), bytes.Length, requestId, false);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        });
    }

    public async Task<McpRemoteDirectoryResult> CreateRemoteDirectoryAsync(string sessionId, string path, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowRemoteFileWrites) throw new InvalidOperationException("Remote file writes are disabled in MCP settings.");
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("path is required.");
        var (parent, name) = SplitRemotePath(path);
        var session = await OnUiAsync(() => FindRemote(sessionId).Session ?? throw new InvalidOperationException("远程会话尚未创建。"));
        if (await FindRemoteEntryAsync(session, parent, name, cancellationToken) is { } existing)
        {
            if (existing.IsDirectory) return new McpRemoteDirectoryResult(sessionId, path.Trim(), false);
            throw new McpException($"REMOTE_PATH_CONFLICT: Remote path '{path}' already exists as a file.");
        }
        await session.CreateDirectoryAsync(path.Trim(), cancellationToken);
        return new McpRemoteDirectoryResult(sessionId, path.Trim(), true);
    }

    public async Task<McpRemoteTransferTask> StartRemoteFileUploadAsync(string sessionId, string localPath,
        string remotePath, bool overwrite, string? requestId, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowRemoteFiles || !_settings.AllowRemoteFileWrites)
            throw new McpException("REMOTE_FILE_WRITES_DISABLED: Remote file read and write capabilities are required.");
        if (TryGetReplayedRemoteFileTask("upload", requestId, out var replayedUpload)) return replayedUpload;
        if (string.IsNullOrWhiteSpace(localPath)) throw new ArgumentException("local_path is required.");
        var fullLocalPath = Path.GetFullPath(localPath.Trim());
        if (!File.Exists(fullLocalPath)) throw new McpException("REMOTE_UPLOAD_SOURCE_NOT_FOUND: The local upload source does not exist.");
        var normalizedRemote = NormalizeRemoteMutationPath(remotePath);
        var remote = await OnUiAsync(() => FindRemote(sessionId));
        var session = remote.Session ?? throw new McpException("SESSION_CLOSED: The SSH session no longer exists.");
        var (parent, name) = SplitRemotePath(normalizedRemote);
        if (!overwrite && await FindRemoteEntryAsync(session, parent, name, cancellationToken) is not null)
            throw new McpException("REMOTE_FILE_EXISTS: The remote destination already exists. Set overwrite=true to replace it.");
        var total = new FileInfo(fullLocalPath).Length;
        return StartRemoteFileTask("upload", sessionId, normalizedRemote, fullLocalPath, requestId, total,
            (progress, token) => session.UploadFileAsync(fullLocalPath, normalizedRemote, progress, token));
    }

    public async Task<McpRemoteTransferTask> StartRemoteFileDownloadAsync(string sessionId, string remotePath,
        string localPath, bool overwrite, string? requestId, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowRemoteFiles)
            throw new McpException("REMOTE_FILES_DISABLED: Remote file reading is disabled in MCP settings.");
        if (TryGetReplayedRemoteFileTask("download", requestId, out var replayedDownload)) return replayedDownload;
        if (string.IsNullOrWhiteSpace(localPath)) throw new ArgumentException("local_path is required.");
        var fullLocalPath = Path.GetFullPath(localPath.Trim());
        var localDirectory = Path.GetDirectoryName(fullLocalPath);
        if (string.IsNullOrWhiteSpace(localDirectory) || !Directory.Exists(localDirectory))
            throw new McpException("REMOTE_DOWNLOAD_DIRECTORY_NOT_FOUND: The local destination directory does not exist.");
        if (!overwrite && File.Exists(fullLocalPath))
            throw new McpException("REMOTE_LOCAL_FILE_EXISTS: The local destination already exists. Set overwrite=true to replace it.");
        var normalizedRemote = NormalizeRemoteMutationPath(remotePath);
        var remote = await OnUiAsync(() => FindRemote(sessionId));
        var session = remote.Session ?? throw new McpException("SESSION_CLOSED: The SSH session no longer exists.");
        var (parent, name) = SplitRemotePath(normalizedRemote);
        var entry = await FindRemoteEntryAsync(session, parent, name, cancellationToken)
            ?? throw new McpException("REMOTE_FILE_NOT_FOUND: The remote file does not exist.");
        if (entry.IsDirectory) throw new McpException("REMOTE_PATH_CONFLICT: The remote path is a directory.");
        var temporary = Path.Combine(localDirectory, $".embeddesk-{Guid.NewGuid():N}.download");
        return StartRemoteFileTask("download", sessionId, normalizedRemote, fullLocalPath, requestId, entry.Size,
            async (progress, token) =>
            {
                try
                {
                    await session.DownloadFileAsync(normalizedRemote, temporary, progress, token);
                    File.Move(temporary, fullLocalPath, overwrite);
                }
                finally
                {
                    try { if (File.Exists(temporary)) File.Delete(temporary); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            });
    }

    public Task<McpRemoteTransferTask> GetRemoteFileTaskStatusAsync(string taskId,
        CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowRemoteFiles) throw new McpException("REMOTE_FILES_DISABLED: Remote file reading is disabled in MCP settings.");
        if (string.IsNullOrWhiteSpace(taskId)) throw new ArgumentException("task_id is required.");
        if (!_remoteFileTasks.TryGetValue(taskId.Trim(), out var task))
            throw new McpException("REMOTE_FILE_TASK_NOT_FOUND: The SSH transfer task no longer exists.");
        return Task.FromResult(SnapshotRemoteFileTask(task));
    }

    public Task<McpRemoteTransferTask> CancelRemoteFileTaskAsync(string taskId,
        CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowRemoteFiles) throw new McpException("REMOTE_FILES_DISABLED: Remote file reading is disabled in MCP settings.");
        if (string.IsNullOrWhiteSpace(taskId)) throw new ArgumentException("task_id is required.");
        if (!_remoteFileTasks.TryGetValue(taskId.Trim(), out var task))
            throw new McpException("REMOTE_FILE_TASK_NOT_FOUND: The SSH transfer task no longer exists.");
        lock (task.Sync)
        {
            if (task.State is "completed" or "canceled" or "failed") return Task.FromResult(SnapshotRemoteFileTask(task));
            task.State = "canceling";
            task.UpdatedAt = DateTimeOffset.UtcNow;
            task.Cancellation.Cancel();
        }
        return Task.FromResult(SnapshotRemoteFileTask(task));
    }

    private bool TryGetReplayedRemoteFileTask(string direction, string? requestId, out McpRemoteTransferTask result)
    {
        result = null!;
        if (string.IsNullOrWhiteSpace(requestId)) return false;
        var key = direction + "\0" + requestId.Trim();
        if (!_remoteFileTaskRequests.TryGetValue(key, out var taskId)
            || !_remoteFileTasks.TryGetValue(taskId, out var task)) return false;
        result = SnapshotRemoteFileTask(task) with { Replayed = true };
        return true;
    }
    private McpRemoteTransferTask StartRemoteFileTask(string direction, string sessionId, string remotePath,
        string localPath, string? requestId, long totalBytes,
        Func<IProgress<long>, CancellationToken, Task> action)
    {
        lock (_remoteFileTaskStartSync)
        {
            var requestKey = string.IsNullOrWhiteSpace(requestId) ? null : direction + "\0" + requestId.Trim();
            if (requestKey is not null && _remoteFileTaskRequests.TryGetValue(requestKey, out var existingId)
                && _remoteFileTasks.TryGetValue(existingId, out var existing))
                return SnapshotRemoteFileTask(existing) with { Replayed = true };
            var task = new RemoteFileTaskEntry("ssh-transfer-" + Guid.NewGuid().ToString("N"), direction,
                sessionId, remotePath, localPath, totalBytes);
            _remoteFileTasks[task.TaskId] = task;
            _remoteFileTaskOrder.Enqueue(task.TaskId);
            if (requestKey is not null) _remoteFileTaskRequests[requestKey] = task.TaskId;
            task.Work = Task.Run(() => RunRemoteFileTaskAsync(task, action));
            PruneRemoteFileTasks();
            return SnapshotRemoteFileTask(task);
        }
    }

    private static async Task RunRemoteFileTaskAsync(RemoteFileTaskEntry task,
        Func<IProgress<long>, CancellationToken, Task> action)
    {
        lock (task.Sync) { task.State = "running"; task.UpdatedAt = DateTimeOffset.UtcNow; }
        var progress = new ActionProgress<long>(value =>
        {
            lock (task.Sync)
            {
                task.BytesTransferred = Math.Max(0, value);
                task.UpdatedAt = DateTimeOffset.UtcNow;
            }
        });
        try
        {
            await action(progress, task.Cancellation.Token);
            lock (task.Sync)
            {
                if (task.TotalBytes <= 0) task.TotalBytes = task.BytesTransferred;
                task.State = "completed";
                task.Detail = "传输完成";
                task.UpdatedAt = DateTimeOffset.UtcNow;
            }
        }
        catch (OperationCanceledException) when (task.Cancellation.IsCancellationRequested)
        {
            lock (task.Sync) { task.State = "canceled"; task.Detail = "传输已取消"; task.UpdatedAt = DateTimeOffset.UtcNow; }
        }
        catch (Exception ex)
        {
            lock (task.Sync) { task.State = "failed"; task.Error = ex.Message; task.UpdatedAt = DateTimeOffset.UtcNow; }
        }
    }

    private static McpRemoteTransferTask SnapshotRemoteFileTask(RemoteFileTaskEntry task)
    {
        lock (task.Sync)
        {
            var percent = task.TotalBytes > 0
                ? (int)Math.Clamp(task.BytesTransferred * 100d / task.TotalBytes, 0, 100)
                : 0;
            return new McpRemoteTransferTask(task.TaskId, task.Direction, task.State, task.SessionId,
                task.RemotePath, task.LocalPath, task.BytesTransferred, task.TotalBytes, percent,
                task.Error.Length > 0 ? task.Error : task.Detail, task.StartedAt, task.UpdatedAt, false);
        }
    }

    private void PruneRemoteFileTasks()
    {
        if (_remoteFileTasks.Count <= 128) return;
        var remove = _remoteFileTasks.Values.Where(task =>
        {
            lock (task.Sync) return task.State is "completed" or "canceled" or "failed";
        }).OrderBy(task => task.StartedAt).Take(_remoteFileTasks.Count - 128).ToArray();
        foreach (var task in remove)
        {
            _remoteFileTasks.TryRemove(task.TaskId, out _);
            foreach (var request in _remoteFileTaskRequests.Where(pair => pair.Value == task.TaskId).ToArray())
                _remoteFileTaskRequests.TryRemove(request.Key, out _);
            task.Cancellation.Dispose();
        }
        while (_remoteFileTaskOrder.TryDequeue(out var id) && !_remoteFileTasks.ContainsKey(id)) { }
    }
    public Task<IReadOnlyList<McpMappingRuleInfo>> ListMappingsAsync(CancellationToken cancellationToken = default)
    {
        RequireHighRisk();
        RequireDeviceControl();
        return OnUiAsync<IReadOnlyList<McpMappingRuleInfo>>(() => _model.Connections.MappingRules.Select(ToMappingInfo).ToArray());
    }

    public async Task<McpMappingRuleInfo> SetMappingAsync(string deviceId, string serviceId, string kind,
        int localPort, string virtualPort, string bridgePort, bool enabled,
        CancellationToken cancellationToken = default)
    {
        RequireHighRisk();
        RequireDeviceControl();
        var expectedKind = ParseSharedServiceKind(kind);
        if (expectedKind == SharedServiceKind.Serial)
        {
            virtualPort = virtualPort?.Trim().ToUpperInvariant() ?? string.Empty;
            bridgePort = bridgePort?.Trim() ?? string.Empty;
            if (localPort != 0) throw new ArgumentException("local_port must be 0 for a serial mapping.");
            if (!Com0ComEndpoint.IsComName(virtualPort) || bridgePort is not { Length: > 0 and <= 32 }
                || !bridgePort.All(char.IsAsciiLetterOrDigit)
                || string.Equals(virtualPort, bridgePort, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("serial mappings require a valid virtual_port and bridge_port from device_virtual_serial_pairs.");
        }
        else
        {
            if (localPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(localPort));
        }

        return await OnUiAsync(async () =>
        {
            var center = _model.Connections;
            var service = center.RemoteServices.FirstOrDefault(item =>
                string.Equals(item.DeviceId, deviceId?.Trim(), StringComparison.OrdinalIgnoreCase)
                && string.Equals(item.Service.Id, serviceId?.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new McpException("MAPPING_SERVICE_NOT_FOUND: The remote service is offline or its IDs do not match.");
            if (service.Service.Kind != expectedKind)
                throw new McpException("MAPPING_KIND_MISMATCH: kind does not match the published remote service.");

            var existing = expectedKind == SharedServiceKind.Serial
                ? center.MappingRules.FirstOrDefault(rule => rule.Rule.DeviceId == service.DeviceId
                    && rule.Rule.ServiceId == service.Service.Id && rule.Rule.Kind == expectedKind
                    && string.Equals(rule.Rule.VirtualPort, virtualPort, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(rule.Rule.BridgePort, bridgePort, StringComparison.OrdinalIgnoreCase))
                : center.MappingRules.FirstOrDefault(rule => rule.Rule.DeviceId == service.DeviceId
                    && rule.Rule.ServiceId == service.Service.Id && rule.Rule.Kind == expectedKind
                    && rule.Rule.LocalPort == localPort);

            if (!enabled)
            {
                if (existing is null) throw new McpException("MAPPING_NOT_FOUND: No matching saved mapping rule exists.");
                await center.DisableRuleAsync(existing);
                if (existing.MappingId is not null)
                    throw new McpException("MAPPING_DISABLE_FAILED: " + (center.Error.Length == 0 ? "The mapping is still active." : center.Error));
                return ToMappingInfo(existing);
            }

            if (existing?.MappingId is not null) return ToMappingInfo(existing);
            var mapped = expectedKind == SharedServiceKind.Serial
                ? await center.MapVirtualSerialAsync(service, new VirtualSerialPair(virtualPort, bridgePort, string.Empty, string.Empty))
                : await center.MapAsync(service, localPort);
            if (!mapped)
                throw new McpException("MAPPING_FAILED: " + (center.Error.Length == 0 ? "The mapping could not be enabled." : center.Error));

            var rule = expectedKind == SharedServiceKind.Serial
                ? center.MappingRules.FirstOrDefault(item => item.Rule.DeviceId == service.DeviceId
                    && item.Rule.ServiceId == service.Service.Id && item.Rule.Kind == expectedKind
                    && string.Equals(item.Rule.VirtualPort, virtualPort, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(item.Rule.BridgePort, bridgePort, StringComparison.OrdinalIgnoreCase))
                : center.MappingRules.FirstOrDefault(item => item.Rule.DeviceId == service.DeviceId
                    && item.Rule.ServiceId == service.Service.Id && item.Rule.Kind == expectedKind
                    && item.Rule.LocalPort == localPort);
            return rule is not null
                ? ToMappingInfo(rule)
                : throw new McpException("MAPPING_FAILED: The mapping rule was not returned by the connection center.");
        });
    }
    public async Task DeleteMappingAsync(string ruleId, CancellationToken cancellationToken = default)
    {
        RequireHighRisk();
        RequireDeviceControl();
        if (string.IsNullOrWhiteSpace(ruleId)) throw new ArgumentException("rule_id is required.");
        await OnUiTaskAsync(async () =>
        {
            var center = _model.Connections;
            var rule = center.MappingRules.FirstOrDefault(item => string.Equals(item.Rule.Id, ruleId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (rule is null) return;
            await center.DeleteRuleAsync(rule);
            if (center.MappingRules.Contains(rule))
                throw new McpException("MAPPING_DELETE_FAILED: " + (center.Error.Length == 0 ? "The mapping rule is still present." : center.Error));
        });
    }
    public Task<McpHostsStatus> GetHostsStatusAsync(CancellationToken cancellationToken = default)
    {
        RequireHighRisk();
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var managed = _hosts.ReadManagedBlock();
            return new McpHostsStatus(managed.Present, managed.Rules.Select(ToHostsRule).ToArray());
        }, cancellationToken);
    }

    public Task<McpHostsProfiles> ListHostsProfilesAsync(CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var store = new HostsManagerSettingsStore(_settingsDirectory);
            return ToHostsProfiles(store.Load());
        }, cancellationToken);
    }

    public Task<McpHostsProfiles> SaveHostsProfileAsync(string name, IReadOnlyList<McpHostsRule> rules,
        bool select, CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        ArgumentNullException.ThrowIfNull(rules);
        var normalizedName = RequireVisibleText(name, 64, "name");
        var mappings = rules.Select(rule => new HostsMapping
        {
            Enabled = rule.Enabled,
            Domain = rule?.Domain ?? string.Empty,
            Address = rule?.Address ?? string.Empty,
            Comment = rule?.Comment ?? string.Empty
        }).ToArray();
        _ = HostsMapping.Validate(mappings);
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var store = new HostsManagerSettingsStore(_settingsDirectory);
            var settings = store.Load();
            var profiles = settings.Profiles.ToList();
            var index = profiles.FindIndex(profile => string.Equals(profile.Name, normalizedName, StringComparison.OrdinalIgnoreCase));
            var saved = new HostsProfile { Name = normalizedName, Rules = mappings };
            if (index < 0)
            {
                if (profiles.Count >= 50) throw new McpException("HOSTS_PROFILE_LIMIT: At most 50 Hosts profiles can be saved.");
                profiles.Add(saved);
                index = profiles.Count - 1;
            }
            else
            {
                profiles[index] = saved;
            }
            var selected = select ? index : Math.Clamp(settings.SelectedProfile, 0, profiles.Count - 1);
            var updated = new HostsManagerSettings { SelectedProfile = selected, Profiles = profiles.ToArray() };
            store.Save(updated);
            return ToHostsProfiles(updated);
        }, cancellationToken);
    }

    public Task<McpHostsProfiles> DeleteHostsProfileAsync(string name, CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        var normalizedName = RequireVisibleText(name, 64, "name");
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var store = new HostsManagerSettingsStore(_settingsDirectory);
            var settings = store.Load();
            var profiles = settings.Profiles.ToList();
            if (profiles.Count <= 1)
                throw new McpException("HOSTS_PROFILE_REQUIRED: At least one Hosts profile must remain.");
            var index = profiles.FindIndex(profile => string.Equals(profile.Name, normalizedName, StringComparison.OrdinalIgnoreCase));
            if (index < 0) throw new McpException("HOSTS_PROFILE_NOT_FOUND: The Hosts profile no longer exists.");
            profiles.RemoveAt(index);
            var selected = settings.SelectedProfile;
            if (index < selected) selected--;
            selected = Math.Clamp(selected, 0, profiles.Count - 1);
            var updated = new HostsManagerSettings { SelectedProfile = selected, Profiles = profiles.ToArray() };
            store.Save(updated);
            return ToHostsProfiles(updated);
        }, cancellationToken);
    }

    public Task<McpHostsConfigurationResult> ExportHostsProfilesAsync(string path, bool overwrite,
        CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        var fullPath = NormalizeOutputPath(path, "path");
        if (File.Exists(fullPath) && !overwrite)
            throw new McpException("HOSTS_CONFIGURATION_EXISTS: The destination file already exists; pass overwrite=true to replace it.");
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var store = new HostsManagerSettingsStore(_settingsDirectory);
            var settings = store.Load();
            var bytes = HostsManagerSettingsStore.Serialize(settings);
            WriteAtomicFile(fullPath, bytes);
            return new McpHostsConfigurationResult(fullPath, settings.Profiles.Length,
                settings.Profiles.Sum(profile => profile.Rules.Length));
        }, cancellationToken);
    }

    public Task<McpHostsConfigurationResult> ImportHostsProfilesAsync(string path,
        CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("path is required.");
        var fullPath = Path.GetFullPath(path.Trim());
        if (!File.Exists(fullPath)) throw new McpException("HOSTS_CONFIGURATION_NOT_FOUND: The Hosts profile file does not exist.");
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var settings = HostsManagerSettingsStore.Parse(HostsManagerSettingsStore.ReadBounded(fullPath));
            var store = new HostsManagerSettingsStore(_settingsDirectory);
            _ = store.Load();
            store.Save(settings);
            return new McpHostsConfigurationResult(fullPath, settings.Profiles.Length,
                settings.Profiles.Sum(profile => profile.Rules.Length));
        }, cancellationToken);
    }

    public Task<IReadOnlyList<McpHostsBackup>> ListHostsBackupsAsync(CancellationToken cancellationToken = default)
    {
        RequireAppManagement();
        return Task.Run<IReadOnlyList<McpHostsBackup>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = new HostsManagerSettingsStore(_settingsDirectory).BackupDirectory;
            if (!Directory.Exists(directory)) return [];
            return Directory.EnumerateFiles(directory, "hosts-*.bak", SearchOption.TopDirectoryOnly)
                .Select(path => new FileInfo(path))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Take(200)
                .Select(file => new McpHostsBackup(file.FullName, file.Name,
                    new DateTimeOffset(file.LastWriteTimeUtc), file.Length))
                .ToArray();
        }, cancellationToken);
    }

    public async Task<McpHostsApplyResult> ApplyHostsAsync(IReadOnlyList<McpHostsRule> rules, string? requestId,
        CancellationToken cancellationToken = default)
    {
        RequireHighRisk();
        ArgumentNullException.ThrowIfNull(rules);
        var mappings = rules.Select(rule => new HostsMapping
        {
            Enabled = rule.Enabled,
            Domain = rule.Domain,
            Address = rule.Address,
            Comment = rule.Comment ?? string.Empty
        }).ToArray();
        _ = HostsMapping.Validate(mappings);
        return await ExecuteHighRiskOnceAsync("hosts_apply", requestId, () => Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = _hosts.Read();
            var replacement = HostsFileService.CreateManagedContent(snapshot, mappings);
            var backup = _hosts.Apply(snapshot, replacement, new HostsManagerSettingsStore(_settingsDirectory).BackupDirectory);
            _ = HostsFileService.FlushDnsCache();
            return new McpHostsApplyResult(mappings.Count(rule => rule.Enabled), backup, requestId, false);
        }, cancellationToken));
    }

    public async Task<McpHostsApplyResult> RemoveHostsAsync(string? requestId, CancellationToken cancellationToken = default)
    {
        RequireHighRisk();
        return await ExecuteHighRiskOnceAsync("hosts_remove", requestId, () => Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = _hosts.Read();
            var replacement = HostsFileService.CreateManagedContent(snapshot, []);
            var backup = _hosts.Apply(snapshot, replacement, new HostsManagerSettingsStore(_settingsDirectory).BackupDirectory);
            _ = HostsFileService.FlushDnsCache();
            return new McpHostsApplyResult(0, backup, requestId, false);
        }, cancellationToken));
    }
    public async Task<McpHostsRestoreResult> RestoreHostsBackupAsync(string path,
        CancellationToken cancellationToken = default)
    {
        RequireHighRisk();
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("path is required.");
        var directory = Path.GetFullPath(new HostsManagerSettingsStore(_settingsDirectory).BackupDirectory);
        var fullPath = Path.GetFullPath(path.Trim());
        var prefix = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new McpException("HOSTS_BACKUP_PATH_INVALID: Only files in the EmbedDesk Hosts backup directory can be restored.");
        if (!File.Exists(fullPath)) throw new McpException("HOSTS_BACKUP_NOT_FOUND: The selected Hosts backup no longer exists.");
        var bytes = HostsManagerSettingsStore.ReadBounded(fullPath);
        _ = HostsFileService.Decode(bytes);
        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = _hosts.Read();
            var safetyBackup = _hosts.Apply(snapshot, bytes, directory);
            var flushed = HostsFileService.FlushDnsCache();
            return new McpHostsRestoreResult(fullPath, safetyBackup, flushed);
        }, cancellationToken);
    }

    public async Task<McpRemotePathResult> DeleteRemotePathAsync(string sessionId, string path, bool directory,
        string? requestId, CancellationToken cancellationToken = default)
    {
        RequireHighRisk();
        if (!_settings.AllowRemoteFileWrites) throw new InvalidOperationException("Remote file writes are disabled in MCP settings.");
        var normalized = NormalizeRemoteMutationPath(path);
        var session = await OnUiAsync(() => FindRemote(sessionId).Session ?? throw new InvalidOperationException("远程会话尚未创建。"));
        return await ExecuteHighRiskOnceAsync("remote_fs_delete:" + sessionId, requestId, async () =>
        {
            await session.DeleteAsync(normalized, directory, cancellationToken);
            return new McpRemotePathResult(sessionId, "delete", normalized, null, requestId, false);
        });
    }

    public async Task<McpRemotePathResult> RenameRemotePathAsync(string sessionId, string sourcePath, string destinationPath,
        string? requestId, CancellationToken cancellationToken = default)
    {
        RequireHighRisk();
        if (!_settings.AllowRemoteFileWrites) throw new InvalidOperationException("Remote file writes are disabled in MCP settings.");
        var source = NormalizeRemoteMutationPath(sourcePath);
        var destination = NormalizeRemoteMutationPath(destinationPath);
        if (string.Equals(source, destination, StringComparison.Ordinal)) throw new ArgumentException("source_path and destination_path must differ.");
        var session = await OnUiAsync(() => FindRemote(sessionId).Session ?? throw new InvalidOperationException("远程会话尚未创建。"));
        return await ExecuteHighRiskOnceAsync("remote_fs_rename:" + sessionId, requestId, async () =>
        {
            await session.RenameAsync(source, destination, cancellationToken);
            return new McpRemotePathResult(sessionId, "rename", source, destination, requestId, false);
        });
    }
    public Task<IReadOnlyList<McpMediaDisk>> ListRemovableMediaAsync(CancellationToken cancellationToken = default)
    {
        RequireHighRisk();
        return ListRemovableMediaCoreAsync(cancellationToken);
    }

    public async Task<McpMediaWriteResult> WriteRemovableMediaImageAsync(string imagePath, int diskIndex,
        string expectedUniqueId, string? requestId, CancellationToken cancellationToken = default)
    {
        RequireHighRisk();
        if (string.IsNullOrWhiteSpace(imagePath)) throw new ArgumentException("image_path is required.");
        if (string.IsNullOrWhiteSpace(expectedUniqueId)) throw new ArgumentException("expected_unique_id is required.");
        var fullPath = Path.GetFullPath(imagePath.Trim());
        var image = new FileInfo(fullPath);
        if (!image.Exists || image.Length <= 0) throw new McpException("MEDIA_IMAGE_NOT_FOUND: The image file does not exist or is empty.");
        return await ExecuteHighRiskOnceAsync("media_write_image:" + diskIndex.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + expectedUniqueId.Trim() + ":" + fullPath, requestId, async () =>
        {
            var target = await FindRemovableMediaAsync(diskIndex, expectedUniqueId, cancellationToken);
            string sha256;
            await using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true))
                sha256 = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
            await RemovableMediaService.WriteImageAsync(fullPath, target, null, cancellationToken);
            return new McpMediaWriteResult(target.Index, target.DevicePath, fullPath, image.Length, sha256, true, requestId, false);
        });
    }

    public async Task<McpMediaFormatResult> FormatRemovableMediaAsync(int diskIndex, string expectedUniqueId,
        string label, string? requestId, CancellationToken cancellationToken = default)
    {
        RequireHighRisk();
        if (string.IsNullOrWhiteSpace(expectedUniqueId)) throw new ArgumentException("expected_unique_id is required.");
        var normalizedLabel = (label ?? string.Empty).Trim().ToUpperInvariant();
        if (normalizedLabel.Length is < 1 or > 11 || normalizedLabel.Any(char.IsControl))
            throw new ArgumentException("label must contain 1-11 visible characters.");
        return await ExecuteHighRiskOnceAsync("media_format_fat32:" + diskIndex.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + expectedUniqueId.Trim(), requestId, async () =>
        {
            var target = await FindRemovableMediaAsync(diskIndex, expectedUniqueId, cancellationToken);
            await RemovableMediaService.FormatFat32Async(target, normalizedLabel, null, cancellationToken);
            return new McpMediaFormatResult(target.Index, target.DevicePath, normalizedLabel, target.Size, requestId, false);
        });
    }
    public async Task<McpIperf3Result> RunIperf3Async(string host, int port, int seconds, bool reverse, bool udp,
        int blockBytes, long bandwidthBps, int timeoutMs, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowIperf3) throw new InvalidOperationException("iperf3 is disabled in MCP settings.");
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("host is required.");
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var options = new Iperf3Options(Math.Clamp(seconds, 1, 300), reverse, udp, blockBytes, bandwidthBps);
        options.Validate();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Math.Clamp(timeoutMs, 5000, 600000));
        var result = await Iperf3Client.RunAsync(host.Trim(), port, options, null, timeout.Token);
        return ToIperf3Result(host.Trim(), port, udp, result);
    }

    public async Task<McpSessionInfo> StartIperf3ServerAsync(string listenAddress, int port, string? requestId,
        CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowIperf3) throw new InvalidOperationException("iperf3 is disabled in MCP settings.");
        if (!IPAddress.TryParse(listenAddress?.Trim(), out var address) || !IsLocalListenAddress(address))
            throw new ArgumentException("listen_address must be a local IPv4/IPv6 address, 0.0.0.0 or ::.");
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var replay = _iperfServers.Values.FirstOrDefault(handle => !string.IsNullOrWhiteSpace(requestId)
            && string.Equals(handle.RequestId, requestId.Trim(), StringComparison.Ordinal));
        if (replay is not null) return replay.ToSessionInfo();
        if (_iperfServers.Values.Any(handle => handle.Port == port))
            throw new McpException($"IPERF3_ENDPOINT_BUSY: An MCP iperf3 server already listens on port {port}.");
        var sessionId = "iperf3-" + Guid.NewGuid().ToString("N");
        var handle = new Iperf3ServerHandle(sessionId, address, port, requestId?.Trim());
        if (!_iperfServers.TryAdd(sessionId, handle)) throw new McpException("IPERF3_SERVER_START_FAILED: Session id collision.");
        handle.Start();
        try { await handle.Ready.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken); }
        catch
        {
            _iperfServers.TryRemove(sessionId, out _);
            await handle.StopAsync();
            throw;
        }
        return handle.ToSessionInfo();
    }

    public Task<McpIperf3ServerStatus> GetIperf3ServerStatusAsync(string sessionId,
        CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowIperf3) throw new InvalidOperationException("iperf3 is disabled in MCP settings.");
        if (!_iperfServers.TryGetValue(sessionId, out var handle))
            throw new McpException($"SESSION_CLOSED: iperf3 server '{sessionId}' no longer exists.");
        return Task.FromResult(handle.ToStatus());
    }

    public async Task StopIperf3ServerAsync(string sessionId, string? requestId,
        CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowIperf3) throw new InvalidOperationException("iperf3 is disabled in MCP settings.");
        if (!_iperfServers.TryRemove(sessionId, out var handle))
        {
            if (!string.IsNullOrWhiteSpace(requestId)) return;
            throw new McpException($"SESSION_CLOSED: iperf3 server '{sessionId}' no longer exists.");
        }
        await handle.StopAsync();
    }
    public Task<IReadOnlyList<McpNetworkRange>> ListNetworkRangesAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<McpNetworkRange>>(() => LocalNetworkDiscoveryService.GetRanges().Select(range =>
            new McpNetworkRange(range.Name, range.LocalAddress, range.Network, range.FirstHost, range.LastHost,
                range.PrefixLength, range.AddressCount)).ToArray(), cancellationToken);

    public async Task<McpNetworkDiscoveryResult> DiscoverNetworkAsync(string localAddress, int concurrency,
        CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowNetworkDiscovery) throw new InvalidOperationException("Network discovery is disabled in MCP settings.");
        var result = await LocalNetworkDiscoveryService.DiscoverAsync(localAddress, concurrency, null, cancellationToken);
        return new McpNetworkDiscoveryResult(result.LocalAddress, result.Range, result.Scanned, result.Online,
            result.Devices.Select(device => new McpDiscoveredDevice(device.Status, device.Address, device.HostName,
                device.MacAddress, device.LatencyMilliseconds)).ToArray());
    }

    public async Task<McpNatResult> DetectNatAsync(IReadOnlyList<string> servers, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowNetworkDiscovery) throw new InvalidOperationException("NAT detection is disabled in MCP settings.");
        var selected = servers is { Count: > 0 } ? servers : NatDetector.DefaultServers;
        if (selected.Count > 16) throw new ArgumentException("servers is limited to 16 entries.");
        var report = await new NatDetector().DetectAsync(selected, null, cancellationToken);
        return new McpNatResult(report.Label, report.Evidence, report.Exits.Select(exit => new McpNatExit(
            exit.PublicIp, exit.Kind.ToString().ToLowerInvariant(), exit.Label, exit.Evidence,
            exit.Nodes, exit.Ports, exit.LocalEndpoint)).ToArray());
    }

    public async Task<IReadOnlyList<McpUpnpDevice>> DiscoverUpnpAsync(string searchTarget, int durationMs,
        CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowNetworkDiscovery) throw new InvalidOperationException("UPnP discovery is disabled in MCP settings.");
        var devices = await UpnpDiscoveryService.DiscoverAsync(searchTarget, durationMs, cancellationToken);
        return devices.Select(device => new McpUpnpDevice(device.Type, device.Location, device.Server, device.Endpoint)).ToArray();
    }

    public async Task<McpLocalSystemInfo> GetLocalSystemInfoAsync(CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowSystemInfo) throw new InvalidOperationException("Local system information is disabled in MCP settings.");
        var info = await LocalSystemInfoService.CaptureAsync(cancellationToken);
        return new McpLocalSystemInfo(info.MachineName, info.CpuName, info.LogicalProcessorCount, info.CpuUsagePercent,
            info.TotalMemoryBytes, info.AvailableMemoryBytes, info.OperatingSystem, info.Architecture,
            info.DotNetVersion, info.UptimeMilliseconds, info.SerialPorts,
            info.Adapters.Select(adapter => new McpLocalAdapter(adapter.Name, adapter.Description, adapter.Status,
                adapter.MacAddress, adapter.Addresses, adapter.Gateways, adapter.DnsServers)).ToArray(),
            info.Disks.Select(disk => new McpLocalDisk(disk.Name, disk.DriveType, disk.Format,
                disk.TotalBytes, disk.AvailableBytes, disk.VolumeLabel)).ToArray());
    }
    public async Task<McpProbeResult> ProbePingAsync(string host, int? tcpPort, string addressFamily, string? localAddress, int packetSize, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowActiveProbes) throw new InvalidOperationException("Active network probes are disabled in MCP settings.");
        var family = Enum.TryParse<NetworkProbeAddressFamily>(addressFamily, true, out var parsed) ? parsed : NetworkProbeAddressFamily.Any;
        var result = await new NetworkProbe().ProbeAsync(new NetworkProbeTarget(host.Trim(), tcpPort, family, localAddress, Math.Clamp(packetSize, 0, 65500)), cancellationToken);
        return new McpProbeResult(tcpPort is null ? "ping" : "tcp", host, result.Outcome == NetworkProbeOutcome.Success, result.Milliseconds, result.Detail, result.Outcome.ToString());
    }

    public async Task<McpPortScanResult> ScanTcpPortsAsync(string host, string ports, int timeoutMs, int concurrency,
        string addressFamily, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowActiveProbes) throw new InvalidOperationException("Active network probes are disabled in MCP settings.");
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("host is required.");
        var parsedPorts = TcpPortChecker.ParsePorts(ports);
        var family = ParseAddressFamily(addressFamily);
        var results = await TcpPortChecker.CheckAsync(host.Trim(), parsedPorts, Math.Clamp(timeoutMs, 100, 60000),
            Math.Clamp(concurrency, 1, 64), family, token: cancellationToken);
        var open = results.Where(result => result.Status == "开放")
            .Select(result => new McpPortCheck(result.Address, result.Port, result.ElapsedMilliseconds, result.Detail))
            .ToArray();
        return new McpPortScanResult(host.Trim(), results.Count, open.Length, open);
    }

    public async Task<McpTraceResult> TraceRouteAsync(string host, string addressFamily, int maxHops, int timeoutMs,
        bool resolveNames, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowActiveProbes) throw new InvalidOperationException("Active network probes are disabled in MCP settings.");
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("host is required.");
        maxHops = Math.Clamp(maxHops, 1, 64);
        timeoutMs = Math.Clamp(timeoutMs, 100, 10000);
        var family = ParseAddressFamily(addressFamily);
        using var resolveLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        resolveLifetime.CancelAfter(Math.Max(timeoutMs, 5000));
        IPAddress[] addresses;
        try { addresses = await Dns.GetHostAddressesAsync(host.Trim(), resolveLifetime.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new TimeoutException("Host name resolution timed out."); }
        var destination = addresses.Where(address => family switch
        {
            AddressFamily.InterNetwork => address.AddressFamily == AddressFamily.InterNetwork,
            AddressFamily.InterNetworkV6 => address.AddressFamily == AddressFamily.InterNetworkV6,
            _ => true
        }).OrderBy(address => address.AddressFamily != AddressFamily.InterNetwork).FirstOrDefault()
            ?? throw new ArgumentException("The host has no address in the selected address family.");
        if (destination.Equals(IPAddress.Any) || destination.Equals(IPAddress.IPv6Any) ||
            destination.IsIPv6Multicast || destination.AddressFamily == AddressFamily.InterNetwork && destination.GetAddressBytes()[0] >= 224)
            throw new ArgumentException("A unicast destination is required.");

        var hops = new List<McpTraceHop>();
        using var ping = new Ping();
        for (var hop = 1; hop <= maxHops; hop++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var started = Stopwatch.GetTimestamp();
            var reply = await ping.SendPingAsync(destination, TimeSpan.FromMilliseconds(timeoutMs), new byte[64],
                new PingOptions(hop, false), cancellationToken);
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var address = reply.Address is null || reply.Address.Equals(IPAddress.Any) || reply.Address.Equals(IPAddress.IPv6Any)
                ? string.Empty : reply.Address.ToString();
            var hostName = string.Empty;
            if (resolveNames && address.Length > 0)
            {
                try { hostName = (await Dns.GetHostEntryAsync(reply.Address!).WaitAsync(TimeSpan.FromMilliseconds(800), cancellationToken)).HostName; }
                catch (Exception ex) when (ex is SocketException or TimeoutException or ArgumentException) { }
            }
            var status = reply.Status switch
            {
                IPStatus.Success => "reached",
                IPStatus.TtlExpired or IPStatus.TimeExceeded => "ttl-expired",
                IPStatus.TimedOut => "timeout",
                _ => reply.Status.ToString().ToLowerInvariant()
            };
            hops.Add(new McpTraceHop(hop, address.Length == 0 ? "*" : address, hostName,
                address.Length == 0 ? null : elapsed, status));
            if (reply.Status == IPStatus.Success) return new McpTraceResult(host.Trim(), destination.ToString(), maxHops, true, hops);
            if (reply.Status is not (IPStatus.TtlExpired or IPStatus.TimeExceeded or IPStatus.TimedOut))
                return new McpTraceResult(host.Trim(), destination.ToString(), maxHops, false, hops);
        }
        return new McpTraceResult(host.Trim(), destination.ToString(), maxHops, false, hops);
    }
    public async Task<McpDnsResult> QueryDnsAsync(string query, string recordType, string server, int port, bool useTcp, bool useHttps, int timeoutMs, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowActiveProbes) throw new InvalidOperationException("Active network probes are disabled in MCP settings.");
        if (string.IsNullOrWhiteSpace(query)) throw new ArgumentException("query is required.");
        var type = DnsLookupClient.ParseType(recordType);
        var serverText = server.Trim();
        var httpsEndpoint = useHttps ? new Uri(serverText.Contains("://", StringComparison.Ordinal) ? serverText : $"https://{serverText}/dns-query") : null;
        var addressHost = httpsEndpoint?.Host ?? serverText;
        var address = IPAddress.TryParse(addressHost, out var parsed) ? parsed : (await Dns.GetHostAddressesAsync(addressHost, cancellationToken)).FirstOrDefault()
            ?? throw new ArgumentException("DNS server could not be resolved.");
        var endpoint = new IPEndPoint(address, port is >= 1 and <= 65535 ? port : 53);
        var result = await new DnsLookupClient().QueryAsync(new DnsLookupOptions(query.Trim(), type, endpoint)
        {
            UseTcp = useTcp,
            HttpsEndpoint = httpsEndpoint,
            TimeoutMilliseconds = Math.Clamp(timeoutMs, 100, 60000),
            Retries = 1
        }, cancellationToken);
        return new McpDnsResult(result.Question, result.Type, result.Server, result.Transport, result.Status, result.ElapsedMilliseconds,
            result.Records.Select(record => new McpDnsRecord(record.Section, record.Name, record.Type, record.Class, record.Ttl, record.Value)).ToArray());
    }

    public async Task<McpTlsResult> InspectTlsAsync(string host, int port, string? serverName, int timeoutMs, bool checkRevocation, CancellationToken cancellationToken = default)
    {
        if (!_settings.AllowActiveProbes) throw new InvalidOperationException("Active network probes are disabled in MCP settings.");
        var report = await TlsCertificateInspector.InspectAsync(host, port, string.IsNullOrWhiteSpace(serverName) ? host : serverName,
            Math.Clamp(timeoutMs, 100, 60000), checkRevocation, cancellationToken);
        return new McpTlsResult(report.Host, report.Port, report.ServerName, report.IsTrusted, report.Protocol, report.Cipher,
            report.Subject, report.Issuer, report.NotBefore, report.NotAfter, report.AlternativeNames, report.Sha256, report.ElapsedMilliseconds);
    }

    private DesktopSessionViewModel FindDesktop(string sessionId) => _model.RemoteDebug?.DesktopSessions.FirstOrDefault(item =>
        !item.IsDisposed && string.Equals(item.AutomationId, sessionId, StringComparison.Ordinal))
        ?? throw new McpException($"SESSION_CLOSED: Desktop session '{sessionId}' no longer exists.");

    private IDesktopAutomationSession FindDesktopAutomation(string sessionId)
    {
        var desktop = FindDesktop(sessionId);
        if (desktop.AutomationSession is { } automation && automation.IsConnected) return automation;
        throw new McpException($"DESKTOP_SESSION_CLOSED: Desktop session '{sessionId}' is not connected.");
    }

    private McpSessionInfo ToDesktopSessionInfo(DesktopSessionViewModel desktop)
    {
        var automation = desktop.AutomationSession;
        var connected = desktop.IsConnected && automation?.IsConnected == true;
        return new McpSessionInfo(desktop.AutomationId, "desktop", desktop.ConnectionStatus, desktop.TabTitle,
            $"{desktop.ProtocolLabel} · {desktop.Endpoint}", automation?.FrameSequence ?? 0,
            connected && _settings.AllowDesktopScreenshots, connected && _settings.AllowDesktopInput);
    }

    private async Task<McpDesktopInputResult> DesktopInputOnceAsync(string sessionId, string? requestId,
        Func<Task<McpDesktopInputResult>> operation)
    {
        if (string.IsNullOrWhiteSpace(requestId)) return await operation();
        var key = sessionId + "\0" + requestId.Trim();
        if (_completedDesktopInputs.TryGetValue(key, out var completed)) return completed with { Replayed = true };
        var lazy = _pendingDesktopInputs.GetOrAdd(key, ignored => new Lazy<Task<McpDesktopInputResult>>(async () =>
        {
            try
            {
                var result = await operation();
                _completedDesktopInputs[key] = result;
                _completedDesktopInputOrder.Enqueue(key);
                while (_completedDesktopInputs.Count > 1024 && _completedDesktopInputOrder.TryDequeue(out var oldest))
                    _completedDesktopInputs.TryRemove(oldest, out _);
                return result;
            }
            finally { _pendingDesktopInputs.TryRemove(key, out _); }
        }, LazyThreadSafetyMode.ExecutionAndPublication));
        return await lazy.Value;
    }
    private static bool IsLocalListenAddress(IPAddress address)
    {
        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || IPAddress.IsLoopback(address)) return true;
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(item => item.OperationalStatus == OperationalStatus.Up)
            .SelectMany(item => item.GetIPProperties().UnicastAddresses)
            .Any(item => item.Address.Equals(address));
    }

    private static McpIperf3UdpStatistics? ToIperf3Udp(Iperf3UdpStatistics? statistics) => statistics is null ? null :
        new McpIperf3UdpStatistics(statistics.LossPercent, statistics.Packets, statistics.LostPackets,
            statistics.OutOfOrderPackets, statistics.JitterMilliseconds);

    private static McpIperf3Result ToIperf3Result(string host, int port, bool udp, Iperf3Result result) => new(
        host, port, udp ? "udp" : "tcp", result.LocalBytes, result.PeerBytes, result.LocalSeconds,
        result.PeerSeconds, result.LocalBitsPerSecond, result.PeerBitsPerSecond, result.LocalSender,
        ToIperf3Udp(result.LocalUdp), ToIperf3Udp(result.PeerUdp));
    private void RequireS3()
    {
        if (!_settings.AllowS3)
            throw new McpException("S3_DISABLED: Enable S3 object storage in EmbedDesk MCP settings before using this tool.");
    }

    private async Task<S3ConnectionContext> GetS3ContextAsync(string profileName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(profileName)) throw new ArgumentException("profile_name is required.");
        var profile = await OnUiAsync(() =>
        {
            var remote = _model.RemoteDebug ?? throw new McpException("S3_PROFILE_NOT_FOUND: The remote workspace is unavailable.");
            var matches = remote.Profiles.Where(item => item.Protocol == RemoteProtocol.S3
                && string.Equals(item.Name, profileName.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length == 0) throw new McpException("S3_PROFILE_NOT_FOUND: No saved S3 profile matches profile_name.");
            if (matches.Length > 1) throw new McpException("S3_PROFILE_AMBIGUOUS: Multiple saved S3 profiles use this name.");
            var selected = matches[0];
            return new S3ProfileSnapshot(selected.Name, selected.Host, selected.S3Region, selected.S3AccessKeyId,
                selected.S3SecretAccessKey, selected.S3CredentialTarget);
        });
        cancellationToken.ThrowIfCancellationRequested();
        StoredS3Credential? credential;
        try
        {
            credential = !string.IsNullOrEmpty(profile.SecretAccessKey)
                ? new StoredS3Credential(profile.AccessKeyId, profile.SecretAccessKey)
                : string.IsNullOrWhiteSpace(profile.CredentialTarget) ? null : S3CredentialStore.Read(profile.CredentialTarget);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new McpException("S3_CREDENTIAL_READ_FAILED: " + ex.Message);
        }
        if (credential is null || string.IsNullOrWhiteSpace(credential.AccessKeyId) || string.IsNullOrEmpty(credential.SecretAccessKey))
            throw new McpException("S3_CREDENTIAL_NOT_FOUND: Configure S3 credentials in the saved profile before using MCP.");
        return new S3ConnectionContext(profile.Name, profile.Endpoint, profile.Region,
            new S3Credentials(credential.AccessKeyId, credential.SecretAccessKey));
    }

    private static S3ObjectStorageClient CreateS3Client(S3ConnectionContext context) =>
        new(context.Endpoint, context.Region, context.Credentials);

    private McpS3TaskInfo StartS3Task(string operation, S3ConnectionContext context, string bucket, string key,
        string localPath, string? requestId,
        Func<S3ObjectStorageClient, IProgress<S3TransferProgress>, CancellationToken, Task> action)
    {
        lock (_s3StartSync)
        {
            var requestKey = string.IsNullOrWhiteSpace(requestId) ? null : operation + "\0" + requestId.Trim();
            if (requestKey is not null && _s3TaskRequests.TryGetValue(requestKey, out var existingId)
                && _s3Tasks.TryGetValue(existingId, out var existing))
                return SnapshotS3Task(existing) with { Replayed = true };

            var task = new S3TransferEntry("s3-task-" + Guid.NewGuid().ToString("N"), operation,
                context.ProfileName, bucket, key, localPath);
            _s3Tasks[task.TaskId] = task;
            _s3TaskOrder.Enqueue(task.TaskId);
            if (requestKey is not null) _s3TaskRequests[requestKey] = task.TaskId;
            var client = CreateS3Client(context);
            task.Work = Task.Run(() => RunS3TaskAsync(task, client, action));
            PruneS3Tasks();
            return SnapshotS3Task(task);
        }
    }

    private static async Task RunS3TaskAsync(S3TransferEntry task, S3ObjectStorageClient client,
        Func<S3ObjectStorageClient, IProgress<S3TransferProgress>, CancellationToken, Task> action)
    {
        lock (task.Sync)
        {
            task.State = "running";
            task.UpdatedAt = DateTimeOffset.UtcNow;
        }
        var progress = new S3ProgressReporter(value =>
        {
            lock (task.Sync)
            {
                task.BytesTransferred = Math.Max(0, value.BytesTransferred);
                task.TotalBytes = Math.Max(0, value.TotalBytes);
                task.UpdatedAt = DateTimeOffset.UtcNow;
            }
        });
        try
        {
            await action(client, progress, task.Cancellation.Token);
            lock (task.Sync)
            {
                if (task.TotalBytes <= 0 && task.BytesTransferred > 0) task.TotalBytes = task.BytesTransferred;
                task.State = "completed";
                task.UpdatedAt = DateTimeOffset.UtcNow;
            }
        }
        catch (OperationCanceledException) when (task.Cancellation.IsCancellationRequested)
        {
            lock (task.Sync) { task.State = "canceled"; task.UpdatedAt = DateTimeOffset.UtcNow; }
        }
        catch (Exception ex)
        {
            lock (task.Sync) { task.State = "failed"; task.Error = ex.Message; task.UpdatedAt = DateTimeOffset.UtcNow; }
        }
        finally
        {
            client.Dispose();
        }
    }

    private static McpS3TaskInfo SnapshotS3Task(S3TransferEntry task)
    {
        lock (task.Sync)
        {
            var percent = task.TotalBytes > 0
                ? (int)Math.Clamp(task.BytesTransferred * 100d / task.TotalBytes, 0, 100)
                : 0;
            return new McpS3TaskInfo(task.TaskId, task.Operation, task.State, task.ProfileName, task.Bucket,
                task.Key, task.LocalPath, task.BytesTransferred, task.TotalBytes, percent, task.Error,
                task.StartedAt, task.UpdatedAt, false);
        }
    }

    private void PruneS3Tasks()
    {
        if (_s3Tasks.Count <= 256) return;
        var remove = _s3Tasks.Values.Where(task =>
        {
            lock (task.Sync) return task.State is "completed" or "canceled" or "failed";
        }).OrderBy(task => task.StartedAt).Take(_s3Tasks.Count - 256).ToArray();
        foreach (var task in remove)
        {
            _s3Tasks.TryRemove(task.TaskId, out _);
            foreach (var request in _s3TaskRequests.Where(pair => pair.Value == task.TaskId).ToArray())
                _s3TaskRequests.TryRemove(request.Key, out _);
            task.Cancellation.Dispose();
        }
        while (_s3TaskOrder.TryDequeue(out var id) && !_s3Tasks.ContainsKey(id)) { }
    }

    private static string RequireS3Text(string value, string name, int maximumLength)
    {
        var normalized = (value ?? string.Empty).Trim();
        if (normalized.Length is 0 || normalized.Length > maximumLength || normalized.Any(char.IsControl))
            throw new ArgumentException($"{name} is required and must be at most {maximumLength} characters without control characters.");
        return normalized;
    }

    private static string NormalizeS3Key(string key)
    {
        var normalized = (key ?? string.Empty).Trim();
        if (normalized.Length is 0 or > 1024 || normalized.Any(char.IsControl))
            throw new ArgumentException("key is required and must be at most 1024 characters without control characters.");
        return normalized;
    }

    private static string NormalizeLocalTaskPath(string path, bool forUpload)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("local_path is required.");
        var full = Path.GetFullPath(path.Trim());
        if (full.Any(char.IsControl)) throw new ArgumentException("local_path contains control characters.");
        if (forUpload)
        {
            if (!File.Exists(full)) throw new McpException("S3_LOCAL_FILE_NOT_FOUND: The upload source does not exist.");
        }
        else
        {
            if (Directory.Exists(full)) throw new McpException("S3_LOCAL_PATH_CONFLICT: local_path identifies a directory.");
            var parent = Path.GetDirectoryName(full);
            if (string.IsNullOrWhiteSpace(parent)) throw new ArgumentException("local_path must include a file name.");
            Directory.CreateDirectory(parent);
        }
        return full;
    }

    private sealed record DebugAutomationSession(string SessionId, string Kind, DebugSessionTab Tab)
    {
        internal PidDebugView PidView => (PidDebugView)Tab.Owner;
        internal CameraDebugView CameraView => (CameraDebugView)Tab.Owner;
    }
    private sealed class RemoteFileTaskEntry(string taskId, string direction, string sessionId, string remotePath,
        string localPath, long totalBytes)
    {
        internal object Sync { get; } = new();
        internal string TaskId { get; } = taskId;
        internal string Direction { get; } = direction;
        internal string SessionId { get; } = sessionId;
        internal string RemotePath { get; } = remotePath;
        internal string LocalPath { get; } = localPath;
        internal string State { get; set; } = "queued";
        internal string Detail { get; set; } = "等待传输";
        internal string Error { get; set; } = string.Empty;
        internal long BytesTransferred { get; set; }
        internal long TotalBytes { get; set; } = totalBytes;
        internal DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        internal DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal Task Work { get; set; } = Task.CompletedTask;
    }
    private sealed class LanFileTaskEntry(string taskId, string direction, string address, string remotePath,
        string localPath, long totalBytes)
    {
        internal object Sync { get; } = new();
        internal string TaskId { get; } = taskId;
        internal string Direction { get; } = direction;
        internal string Address { get; } = address;
        internal string RemotePath { get; } = remotePath;
        internal string LocalPath { get; } = localPath;
        internal string State { get; set; } = "queued";
        internal string Detail { get; set; } = "等待传输";
        internal string Error { get; set; } = string.Empty;
        internal long BytesTransferred { get; set; }
        internal long TotalBytes { get; set; } = totalBytes;
        internal DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        internal DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal Task Work { get; set; } = Task.CompletedTask;
    }

    private sealed class ActionProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
    private sealed record S3ProfileSnapshot(string Name, string Endpoint, string Region, string AccessKeyId,
        string SecretAccessKey, string CredentialTarget);
    private sealed record S3ConnectionContext(string ProfileName, string Endpoint, string Region, S3Credentials Credentials);

    private sealed class S3TransferEntry(string taskId, string operation, string profileName, string bucket,
        string key, string localPath)
    {
        internal object Sync { get; } = new();
        internal string TaskId { get; } = taskId;
        internal string Operation { get; } = operation;
        internal string ProfileName { get; } = profileName;
        internal string Bucket { get; } = bucket;
        internal string Key { get; } = key;
        internal string LocalPath { get; } = localPath;
        internal string State { get; set; } = "queued";
        internal string Error { get; set; } = string.Empty;
        internal long BytesTransferred { get; set; }
        internal long TotalBytes { get; set; }
        internal DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        internal DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal Task Work { get; set; } = Task.CompletedTask;
    }

    private sealed class S3ProgressReporter(Action<S3TransferProgress> report) : IProgress<S3TransferProgress>
    {
        public void Report(S3TransferProgress value) => report(value);
    }
    private static string NormalizeRecordingOutputPath(string path, bool overwrite)
    {
        var fullPath = NormalizeOutputPath(path, "path");
        if (File.Exists(fullPath) && !overwrite)
            throw new McpException("RECORDING_EXISTS: The destination file already exists; pass overwrite=true to replace it.");
        return fullPath;
    }

    private static string? RecordingRequestKey(string operation, string? requestId) =>
        string.IsNullOrWhiteSpace(requestId) ? null : operation + ":" + requestId.Trim();

    private void RememberRecordingRequest(string? key, string taskId)
    {
        if (key is null) return;
        _recordingRequests[key] = taskId;
        while (_recordingTaskOrder.Count > 512 && _recordingTaskOrder.TryDequeue(out var oldId))
        {
            if (_recordingTasks.TryGetValue(oldId, out var old) && old.State is "completed" or "failed" or "canceled")
                _recordingTasks.TryRemove(oldId, out _);
        }
    }

    private static void CaptureRecording(RecordingTaskEntry entry, DateTimeOffset timestamp, bool received,
        ReadOnlyMemory<byte> data)
    {
        if (entry.Writer?.TryAppend(timestamp, received, data) != true) return;
        Interlocked.Add(ref entry.Bytes, data.Length); Interlocked.Increment(ref entry.Records);
        entry.UpdatedAt = DateTimeOffset.UtcNow;
    }

    private static void DetachRecordingSource(RecordingTaskEntry entry)
    {
        if (entry.Buffer is not null && entry.CaptureHandler is not null)
            entry.Buffer.TrafficCaptured -= entry.CaptureHandler;
        entry.CaptureHandler = null;
    }

    private async Task AwaitRecordingWorkAsync(RecordingTaskEntry entry)
    {
        try { await entry.Work; }
        catch (OperationCanceledException) { entry.State = "canceled"; }
        catch (Exception ex) { entry.State = "failed"; entry.Detail = ex.Message; }
    }

    private async Task ObserveRecordingAsync(RecordingTaskEntry entry)
    {
        try
        {
            await entry.Writer!.Completion;
            if (entry.Cancellation.IsCancellationRequested)
            {
                entry.State = "canceled"; entry.Detail = "录制已取消。"; TryDeleteFile(entry.TemporaryPath);
            }
            else if (entry.Writer.Failure is { } failure)
            {
                entry.State = "failed"; entry.Detail = failure.Message; TryDeleteFile(entry.TemporaryPath);
            }
            else
            {
                PublishTemporaryFile(entry.TemporaryPath, entry.Path);
                entry.State = "completed"; entry.Detail = "录制文件已保存。";
            }
        }
        catch (Exception ex)
        {
            entry.State = "failed"; entry.Detail = ex.Message; TryDeleteFile(entry.TemporaryPath);
        }
        finally { DetachRecordingSource(entry); entry.UpdatedAt = DateTimeOffset.UtcNow; }
    }

    private async Task ExportRecordingCoreAsync(RecordingTaskEntry entry, IReadOnlyList<TrafficRecord> records)
    {
        try
        {
            entry.Cancellation.Token.ThrowIfCancellationRequested();
            await using (var file = new FileStream(entry.TemporaryPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await TrafficRecordingFile.SaveAsync(file, new TrafficRecording(entry.Source, records),
                    entry.Cancellation.Token);
                await file.FlushAsync(entry.Cancellation.Token); file.Flush(true);
            }
            entry.Cancellation.Token.ThrowIfCancellationRequested();
            PublishTemporaryFile(entry.TemporaryPath, entry.Path);
            Interlocked.Exchange(ref entry.Bytes, records.Sum(record => (long)record.Data.Length));
            Interlocked.Exchange(ref entry.Records, records.Count);
            entry.State = "completed"; entry.Detail = "会话历史已导出。";
        }
        catch (OperationCanceledException) { entry.State = "canceled"; entry.Detail = "导出已取消。"; TryDeleteFile(entry.TemporaryPath); }
        catch (Exception ex) { entry.State = "failed"; entry.Detail = ex.Message; TryDeleteFile(entry.TemporaryPath); }
        finally { entry.UpdatedAt = DateTimeOffset.UtcNow; }
    }

    private async Task ReplayRecordingCoreAsync(RecordingTaskEntry entry, SerialSessionViewModel? target, double speed)
    {
        try
        {
            TrafficRecording recording;
            await using (var file = new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                recording = await TrafficRecordingFile.LoadAsync(file, entry.Cancellation.Token);
            Interlocked.Exchange(ref entry.Bytes, recording.Records.Sum(record => (long)record.Data.Length));
            Interlocked.Exchange(ref entry.Records, recording.Records.Count);
            entry.State = "running"; entry.Detail = target is null ? "正在按原始时间回放。" : "正在向串口重发 TX。";
            if (target is not null)
                await OnUiTaskAsync(() => target.ReplayRecordingAsync(recording.Records, speed, entry.Cancellation.Token));
            else
                await TrafficRecordingFile.ReplayAsync(recording.Records, speed, (_, token) =>
                {
                    token.ThrowIfCancellationRequested(); entry.UpdatedAt = DateTimeOffset.UtcNow; return Task.CompletedTask;
                }, entry.Cancellation.Token);
            entry.State = "completed"; entry.Detail = "回放完成。";
        }
        catch (OperationCanceledException) { entry.State = "canceled"; entry.Detail = "回放已取消。"; }
        catch (Exception ex) { entry.State = "failed"; entry.Detail = ex.Message; }
        finally { entry.UpdatedAt = DateTimeOffset.UtcNow; }
    }

    private static void PublishTemporaryFile(string temporaryPath, string path)
    {
        if (File.Exists(path)) File.Replace(temporaryPath, path, null);
        else File.Move(temporaryPath, path);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static McpRecordingTask ToRecordingTask(RecordingTaskEntry entry)
    {
        lock (entry.Sync)
            return new McpRecordingTask(entry.TaskId, entry.Operation, entry.State, entry.SourceSessionId,
                entry.Source, entry.Path, Interlocked.Read(ref entry.Bytes), Interlocked.Read(ref entry.Records),
                entry.Detail, entry.StartedAt, entry.UpdatedAt);
    }

    private static byte[] DecodeAutomationBytes(string value, string encoding, int maximumBytes, bool allowEmpty)
    {
        value ??= string.Empty;
        var format = (encoding ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "hex" => ByteFormat.Hex,
            "base64" or "b64" => ByteFormat.Base64,
            "utf8" or "utf-8" => ByteFormat.Utf8,
            "ascii" => ByteFormat.Ascii,
            "utf16le" or "utf-16le" => ByteFormat.Utf16Le,
            _ => throw new ArgumentException("encoding must be hex, base64, utf8, ascii or utf16le.")
        };
        var bytes = ByteUtilities.Decode(value, format);
        if ((!allowEmpty && bytes.Length == 0) || bytes.Length > maximumBytes)
            throw new ArgumentException($"Byte data must contain 1-{maximumBytes} bytes.");
        return bytes;
    }

    private static McpBinarySessionInfo ToBinaryInfo(BinaryAutomationSession session) => new(
        session.SessionId, session.Window.AutomationFilePath, session.Window.AutomationLength,
        session.Window.AutomationModifiedBytes, session.Window.AutomationCanUndo, session.Window.AutomationCanRedo);

    private static CertificateKeyAlgorithm ParseCertificateAlgorithm(string value) => value?.Trim().ToLowerInvariant() switch
    {
        "rsa2048" or "rsa-2048" => CertificateKeyAlgorithm.Rsa2048,
        "rsa3072" or "rsa-3072" => CertificateKeyAlgorithm.Rsa3072,
        "rsa4096" or "rsa-4096" => CertificateKeyAlgorithm.Rsa4096,
        "ecdsap256" or "p256" => CertificateKeyAlgorithm.EcdsaP256,
        "ecdsap384" or "p384" => CertificateKeyAlgorithm.EcdsaP384,
        "ecdsap521" or "p521" => CertificateKeyAlgorithm.EcdsaP521,
        "ed25519" => CertificateKeyAlgorithm.Ed25519,
        "ed448" => CertificateKeyAlgorithm.Ed448,
        "sm2" => CertificateKeyAlgorithm.Sm2,
        _ => throw new ArgumentException("algorithm must be rsa2048, rsa3072, rsa4096, ecdsap256, ecdsap384, ecdsap521, ed25519, ed448 or sm2.")
    };

    private static string PrepareTlsOutputPath(string path, bool overwrite)
    {
        var fullPath = NormalizeOutputPath(path, "path");
        if (File.Exists(fullPath) && !overwrite)
            throw new McpException("TLS_OUTPUT_EXISTS: The destination file already exists; pass overwrite=true to replace it.");
        return fullPath;
    }

    private static string RequireExistingFilePath(string path, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException($"{parameterName} is required.");
        var fullPath = Path.GetFullPath(path.Trim());
        if (!File.Exists(fullPath)) throw new McpException($"{parameterName.ToUpperInvariant()}_NOT_FOUND: The selected file does not exist.");
        return fullPath;
    }

    private static void WriteTextAtomically(string path, string value) =>
        WriteAtomicFile(path, new System.Text.UTF8Encoding(false).GetBytes(value));

    private void RequireTlsCertificateTools()
    {
        if (!_settings.AllowTlsCertificateTools)
            throw new McpException("TLS_CERTIFICATE_TOOLS_DISABLED: Enable TLS certificate tools in EmbedDesk MCP settings before using this tool.");
    }

    private void RequireRecordingTools()
    {
        if (!_settings.AllowRecordingTools)
            throw new McpException("RECORDING_DISABLED: Enable traffic recording tools in EmbedDesk MCP settings before using this tool.");
    }

    private void RequireBinaryEditor()
    {
        if (!_settings.AllowBinaryEditor)
            throw new McpException("BINARY_EDITOR_DISABLED: Enable binary editor tools in EmbedDesk MCP settings before using this tool.");
    }

    private RecordingTaskEntry FindRecordingTask(string taskId) =>
        _recordingTasks.TryGetValue(taskId ?? string.Empty, out var entry)
            ? entry
            : throw new McpException("RECORDING_TASK_NOT_FOUND: The recording or replay task no longer exists.");

    private BinaryAutomationSession FindBinary(string sessionId) =>
        _binarySessions.TryGetValue(sessionId ?? string.Empty, out var session)
            ? session
            : throw new McpException("BINARY_SESSION_NOT_FOUND: The binary editor tab is no longer open.");

    private void RequireAppManagement()
    {
        if (!_settings.AllowAppManagement)
            throw new McpException("APP_MANAGEMENT_DISABLED: Enable configuration, logs and tunnel management in EmbedDesk MCP settings before using this tool.");
    }

    private static McpLogEntry ToLogEntry(LogEntryViewModel row) => new(
        row.Sequence, row.Timestamp, row.Category, row.Message, row.Kind.ToString(), row.FullText);

    private static McpRemoteProfile ToRemoteProfile(RemoteConnectionProfile profile, bool isOpen)
    {
        var hasStoredCredential = false;
        if (!string.IsNullOrWhiteSpace(profile.S3CredentialTarget))
        {
            try { hasStoredCredential = S3CredentialStore.Read(profile.S3CredentialTarget) is not null; }
            catch (System.ComponentModel.Win32Exception) { }
        }
        return new McpRemoteProfile(profile.Name, profile.Protocol.ToString().ToLowerInvariant(), profile.Host,
            profile.Port, profile.Username, profile.AcceptUnknownHostKey,
            profile.AuthenticationMode.ToString().ToLowerInvariant(), profile.PrivateKeyPath,
            profile.S3Region, profile.S3Bucket, hasStoredCredential, isOpen);
    }

    private static RemoteProtocol ParseRemoteProtocol(string value) => value?.Trim().ToLowerInvariant() switch
    {
        "ssh" => RemoteProtocol.Ssh,
        "telnet" => RemoteProtocol.Telnet,
        "rdp" => RemoteProtocol.Rdp,
        "vnc" => RemoteProtocol.Vnc,
        "s3" => RemoteProtocol.S3,
        _ => throw new ArgumentException("protocol must be ssh, telnet, rdp, vnc or s3.")
    };

    private static RemoteAuthenticationMode ParseAuthenticationMode(string value) => value?.Trim().ToLowerInvariant() switch
    {
        "password" => RemoteAuthenticationMode.Password,
        "privatekey" or "private-key" or "key" => RemoteAuthenticationMode.PrivateKey,
        _ => throw new ArgumentException("authentication_mode must be password or private-key.")
    };

    private static StcpTunnelRole ParseStcpRole(string value) => value?.Trim().ToLowerInvariant() switch
    {
        "service" => StcpTunnelRole.Service,
        "visitor" => StcpTunnelRole.Visitor,
        _ => throw new ArgumentException("role must be service or visitor.")
    };

    private static string RequireVisibleText(string? value, int maximumLength, string parameterName)
    {
        var normalized = value?.Trim() ?? string.Empty;
        if (normalized.Length is 0 || normalized.Length > maximumLength || normalized.Any(char.IsControl))
            throw new ArgumentException($"{parameterName} must contain 1-{maximumLength} visible characters.");
        return normalized;
    }

    private static McpStcpTunnel ToStcpTunnel(StcpTunnelProfile profile, bool hasSecret) => new(
        profile.Id.ToString("D"), profile.Name, profile.Role.ToString().ToLowerInvariant(), profile.ServerAddress,
        profile.ServerPort, profile.ServiceName, profile.TargetHost, profile.TargetPort, profile.LocalPort,
        profile.MaxBytesPerSecond, profile.Enabled, hasSecret);

    private static bool HasStcpSecret(StcpTunnelProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.CredentialTarget)) return false;
        try { return StcpCredentialStore.Read(profile.CredentialTarget) is not null; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private static void WriteAtomicFile(string path, byte[] bytes)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private void RequireDeviceControl()
    {
        if (!_settings.AllowDeviceControl)
            throw new McpException("DEVICE_CONTROL_DISABLED: Enable connection-center control in EmbedDesk MCP settings before using this tool.");
    }

    private static McpDeviceActionResult ToDeviceActionResult(string action, ConnectionCenterViewModel center) =>
        new(action, center.IsOnline, center.Status, center.Peers.Count, center.Approvals.Count);

    private static McpDeviceService ToDeviceService(SharedDeviceService service, string deviceId, string sessionId,
        string? endpoint = null) =>
        new(service.Id, service.Name, service.ProtocolLabel, endpoint ?? service.Endpoint, service.Enabled, deviceId, sessionId);
    private void RequireHighRisk()
    {
        if (!_settings.AllowHighRiskOperations)
            throw new McpException("HIGH_RISK_DISABLED: Enable high-risk mode in EmbedDesk MCP settings before using this tool.");
    }

    private static McpMappingRuleInfo ToMappingInfo(PortMappingRuleViewModel rule) => new(
        rule.Rule.Id, rule.Rule.DeviceId, rule.Rule.ServiceId, rule.Rule.ServiceName,
        rule.Rule.Kind.ToString().ToLowerInvariant(), rule.Rule.LocalPort, rule.Rule.VirtualPort,
        rule.Rule.BridgePort, rule.MappingId is not null, rule.Status);

    private static McpHostsRule ToHostsRule(HostsMapping rule) =>
        new(rule.Enabled, rule.Domain, rule.Address, rule.Comment);

    private static McpHostsProfiles ToHostsProfiles(HostsManagerSettings settings) => new(
        settings.Profiles.Select((profile, index) => new McpHostsProfile(profile.Name,
            index == settings.SelectedProfile, profile.Rules.Select(ToHostsRule).ToArray())).ToArray(),
        settings.Profiles[settings.SelectedProfile].Name);

    private static McpNetworkPreset ToNetworkPreset(NetworkConnectionPreset preset) => new(
        preset.Id.ToString("D"), preset.Name, preset.Protocol.ToString().ToLowerInvariant(),
        preset.Mode.ToString().ToLowerInvariant(), preset.LocalHost, preset.LocalPort,
        preset.ClientLocalAddress, preset.RemoteHost, preset.RemotePort, preset.AutoReconnect,
        preset.TreatAsHttp, preset.MqttTopic, preset.MqttUsername, preset.MqttUseTls);

    private static McpSerialBridgePreset ToSerialBridgePreset(SerialBridgeClientPreset preset) => new(
        preset.Id.ToString("D"), preset.Name, preset.Host, preset.Port);

    private static McpDebugPreset ToDebugPreset(DebugConnectionPreset preset)
    {
        var endpoint = preset.Endpoint;
        var serial = endpoint.Serial;
        return new McpDebugPreset(preset.Id.ToString("D"), preset.Name,
            endpoint.Transport.ToString().ToLowerInvariant(), endpoint.Host, endpoint.Port,
            serial?.PortName ?? string.Empty, serial?.BaudRate ?? 0, serial?.DataBits ?? 0,
            serial is null ? string.Empty : serial.Parity.ToString().ToLowerInvariant(),
            serial is null ? string.Empty : serial.StopBits.ToString().ToLowerInvariant(),
            serial is null ? string.Empty : serial.Handshake.ToString().ToLowerInvariant(),
            endpoint.LocalHost, endpoint.LocalPort, endpoint.TimeoutMilliseconds);
    }

    private static Guid? ParseOptionalGuid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return Guid.TryParse(value.Trim(), out var id) ? id : throw new ArgumentException("preset_id must be a GUID.");
    }

    private static TransportProtocol ParseTransportProtocol(string value) => value?.Trim().ToLowerInvariant() switch
    {
        "tcp" => TransportProtocol.Tcp,
        "udp" => TransportProtocol.Udp,
        "mqtt" => TransportProtocol.Mqtt,
        _ => throw new ArgumentException("protocol must be tcp, udp or mqtt.")
    };

    private static TransportMode ParseTransportMode(string value) => value?.Trim().ToLowerInvariant() switch
    {
        "client" => TransportMode.Client,
        "server" => TransportMode.Server,
        _ => throw new ArgumentException("mode must be client or server.")
    };

    private static string NormalizeOutputPath(string path, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException($"{parameterName} is required.");
        var fullPath = Path.GetFullPath(path.Trim());
        var parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent))
            throw new McpException("OUTPUT_DIRECTORY_NOT_FOUND: The destination directory does not exist.");
        return fullPath;
    }

    private static SharedServiceKind ParseSharedServiceKind(string value) => value?.Trim().ToLowerInvariant() switch
    {
        "tcp" => SharedServiceKind.Tcp,
        "udp" => SharedServiceKind.Udp,
        "serial" => SharedServiceKind.Serial,
        _ => throw new ArgumentException("kind must be tcp, udp or serial.")
    };

    private static string NormalizeRemoteMutationPath(string path)
    {
        var normalized = (path ?? string.Empty).Trim();
        if (normalized.Length == 0 || normalized.Any(char.IsControl))
            throw new ArgumentException("path is required and must not contain control characters.");
        if (normalized.Length > 1) normalized = normalized.TrimEnd('/', '\\');
        if (normalized is "." or ".." or "/" or "\\" || normalized.Length == 0)
            throw new ArgumentException("path must identify a non-root file or directory.");
        return normalized;
    }

    private static Task<IReadOnlyList<McpMediaDisk>> ListRemovableMediaCoreAsync(CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            var disks = await RemovableMediaService.EnumerateAsync(cancellationToken);
            return (IReadOnlyList<McpMediaDisk>)disks.Select(disk => new McpMediaDisk(
                disk.Index, disk.Model, disk.Size, disk.UniqueId, disk.DevicePath)).ToArray();
        }, cancellationToken);

    private static async Task<RemovableMediaInfo> FindRemovableMediaAsync(int diskIndex, string expectedUniqueId,
        CancellationToken cancellationToken)
    {
        var disks = await RemovableMediaService.EnumerateAsync(cancellationToken);
        var target = disks.SingleOrDefault(disk => disk.Index == diskIndex)
            ?? throw new McpException($"MEDIA_DISK_NOT_FOUND: Removable disk {diskIndex} is not present or is not eligible.");
        if (!string.Equals(target.UniqueId, expectedUniqueId.Trim(), StringComparison.Ordinal))
            throw new McpException("MEDIA_IDENTITY_MISMATCH: The selected disk identity changed; refresh media_list and retry.");
        return target;
    }

    private async Task<T> ExecuteHighRiskOnceAsync<T>(string operation, string? requestId, Func<Task<T>> action)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(requestId)) return await action();
        var key = operation + "\0" + requestId.Trim();
        if (_completedHighRisk.TryGetValue(key, out var completed) && completed is T cached)
            return MarkHighRiskReplay(cached);
        var lazy = _pendingHighRisk.GetOrAdd(key, _ => new Lazy<Task<object>>(async () =>
        {
            try
            {
                var result = await action();
                _completedHighRisk[key] = result;
                _completedHighRiskOrder.Enqueue(key);
                while (_completedHighRisk.Count > 1024 && _completedHighRiskOrder.TryDequeue(out var oldest))
                    _completedHighRisk.TryRemove(oldest, out object? _);
                return result;
            }
            finally { _pendingHighRisk.TryRemove(key, out Lazy<Task<object>>? _); }
        }, LazyThreadSafetyMode.ExecutionAndPublication));
        var value = await lazy.Value;
        return (T)value;
    }

    private static T MarkHighRiskReplay<T>(T value) where T : class => value switch
    {
        McpHostsApplyResult result => (T)(object)(result with { Replayed = true }),
        McpRemotePathResult result => (T)(object)(result with { Replayed = true }),
        McpMediaWriteResult result => (T)(object)(result with { Replayed = true }),
        McpMediaFormatResult result => (T)(object)(result with { Replayed = true }),
        McpS3DeleteResult result => (T)(object)(result with { Replayed = true }),
        _ => value
    };
    private async Task<McpRemoteFileWriteResult> WriteRemoteFileOnceAsync(string sessionId, string? requestId,
        Func<Task<McpRemoteFileWriteResult>> operation)
    {
        if (string.IsNullOrWhiteSpace(requestId)) return await operation();
        var key = sessionId + "\0" + requestId.Trim();
        if (_completedFileWrites.TryGetValue(key, out var completed)) return completed with { Replayed = true };
        var lazy = _pendingFileWrites.GetOrAdd(key, ignored => new Lazy<Task<McpRemoteFileWriteResult>>(async () =>
        {
            try
            {
                var result = await operation();
                _completedFileWrites[key] = result;
                _completedFileWriteOrder.Enqueue(key);
                while (_completedFileWrites.Count > 1024 && _completedFileWriteOrder.TryDequeue(out var oldest))
                    _completedFileWrites.TryRemove(oldest, out _);
                return result;
            }
            finally { _pendingFileWrites.TryRemove(key, out _); }
        }, LazyThreadSafetyMode.ExecutionAndPublication));
        return await lazy.Value;
    }

    private static async Task<RemoteDirectoryEntry?> FindRemoteEntryAsync(IRemoteDebugSession session,
        string parent, string name, CancellationToken cancellationToken)
    {
        var entries = await session.ListDirectoryAsync(parent, cancellationToken);
        return entries.FirstOrDefault(entry => string.Equals(entry.Name, name, StringComparison.Ordinal));
    }

    private static (string Parent, string Name) SplitRemotePath(string path)
    {
        var trimmed = path.Trim();
        var normalized = trimmed.Length > 1 ? trimmed.TrimEnd('/', '\\') : trimmed;
        var separator = normalized.LastIndexOfAny(['/', '\\']);
        var name = separator < 0 ? normalized : normalized[(separator + 1)..];
        if (name.Length == 0 || name is "." or "..")
            throw new ArgumentException("path must identify a file or directory, not a parent directory.");
        var parent = separator < 0 ? "." : separator == 0 ? normalized[..1] : normalized[..separator];
        return (parent, name);
    }

    private static AddressFamily ParseAddressFamily(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "ipv4" or "4" => AddressFamily.InterNetwork,
        "ipv6" or "6" => AddressFamily.InterNetworkV6,
        _ => AddressFamily.Unspecified
    };
    private IMqttTransportSession FindMqtt(string sessionId)
    {
        var network = FindTransport(sessionId);
        return network.Session as IMqttTransportSession
            ?? throw new McpException("MQTT_SESSION_REQUIRED: The selected transport session is not MQTT.");
    }

    private static string NormalizeOptionalExistingFile(string path, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var full = Path.GetFullPath(path.Trim());
        if (!File.Exists(full)) throw new McpException($"MQTT_CERTIFICATE_NOT_FOUND: {parameterName} does not exist.");
        return full;
    }

    private async Task<McpMqttPublishResult> PublishMqttOnceAsync(string sessionId, string? requestId,
        Func<Task<McpMqttPublishResult>> operation)
    {
        if (string.IsNullOrWhiteSpace(requestId)) return await operation();
        var key = sessionId + "\0" + requestId.Trim();
        if (_completedMqttPublishes.TryGetValue(key, out var completed)) return completed with { Replayed = true };
        var lazy = _pendingMqttPublishes.GetOrAdd(key, ignored => new Lazy<Task<McpMqttPublishResult>>(async () =>
        {
            try
            {
                var result = await operation();
                _completedMqttPublishes[key] = result;
                _completedMqttPublishOrder.Enqueue(key);
                while (_completedMqttPublishes.Count > 1024 && _completedMqttPublishOrder.TryDequeue(out var oldest))
                    _completedMqttPublishes.TryRemove(oldest, out _);
                return result;
            }
            finally { _pendingMqttPublishes.TryRemove(key, out _); }
        }, LazyThreadSafetyMode.ExecutionAndPublication));
        return await lazy.Value;
    }
    private async Task<McpWriteResult> WriteOnceAsync(string sessionId, string? requestId, Func<Task<McpWriteResult>> operation)
    {
        if (string.IsNullOrWhiteSpace(requestId)) return await operation();
        var key = sessionId + "\0" + requestId.Trim();
        if (_completedWrites.TryGetValue(key, out var completed)) return completed with { Replayed = true };
        var lazy = _pendingWrites.GetOrAdd(key, ignored => new Lazy<Task<McpWriteResult>>(async () =>
        {
            try
            {
                var result = await operation();
                _completedWrites[key] = result;
                _completedWriteOrder.Enqueue(key);
                while (_completedWrites.Count > 1024 && _completedWriteOrder.TryDequeue(out var oldest)) _completedWrites.TryRemove(oldest, out _);
                return result;
            }
            finally { _pendingWrites.TryRemove(key, out _); }
        }, LazyThreadSafetyMode.ExecutionAndPublication));
        return await lazy.Value;
    }
    private async Task<McpWriteResult> WriteThroughUiAsync(TrackedSession tracked, Func<Task> write, byte[] bytes, string? requestId, CancellationToken cancellationToken, bool manualTx = false)
    {
        var registration = tracked.BeginWrite(bytes);
        try
        {
            await OnUiTaskAsync(write);
            if (manualTx) tracked.AppendManualTx(bytes, registration);
            var range = await registration.Completion.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
            return new McpWriteResult(tracked.SessionId, range.Start, range.Next, bytes.Length, requestId, false);
        }
        finally { tracked.CancelWrite(registration); }
    }

    private async Task EnsureTrackedAsync() => await OnUiAsync(() => { EnsureTrackedCoreOnUi(); });

    private void EnsureTrackedCoreOnUi()
    {
        var alive = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var session in _model.SerialSessions) alive[session.AutomationId] = session;
        foreach (var session in _model.Sessions) alive[session.AutomationId] = session;
        if (_model.RemoteDebug is { } remote)
        {
            foreach (var session in remote.Sessions) alive[session.AutomationId] = session;
            foreach (var shell in remote.LocalShells) alive[shell.AutomationId] = shell;
        }
        foreach (var pair in alive)
        {
            if (_tracked.ContainsKey(pair.Key)) continue;
            var terminal = pair.Value switch
            {
                SerialSessionViewModel s => s.Terminal,
                NetworkSessionViewModel s => s.Terminal,
                RemoteWorkspaceViewModel s => s.Terminal,
                LocalShellViewModel s => s.Terminal,
                _ => null
            };
            if (terminal is null) continue;
            var tracked = new TrackedSession(pair.Key, pair.Value, terminal);
            tracked.Attach();
            _tracked[pair.Key] = tracked;
        }
        foreach (var pair in _tracked.ToArray())
        {
            if (alive.ContainsKey(pair.Key)) continue;
            pair.Value.Detach();
            _tracked.TryRemove(pair.Key, out _);
        }
    }

    private List<TrackedSession> CollectTrackedSessions()
    {
        EnsureTrackedCoreOnUi();
        return _tracked.Values.OrderBy(item => item.SessionId, StringComparer.Ordinal).ToList();
    }

    private TrackedSession FindTracked(string sessionId, string kind)
    {
        if (!_tracked.TryGetValue(sessionId, out var tracked) || tracked.Kind != kind)
            throw new McpException($"SESSION_CLOSED: MCP session '{sessionId}' no longer exists or has a different type.");
        return tracked;
    }

    private async Task<TrackedSession> FindTrackedAsync(string sessionId, string kind)
    {
        await EnsureTrackedAsync();
        return FindTracked(sessionId, kind);
    }

    private SerialSessionViewModel FindSerial(string sessionId) => _model.SerialSessions.FirstOrDefault(item => item.AutomationId == sessionId)
        ?? throw new McpException($"SESSION_CLOSED: Serial session '{sessionId}' no longer exists.");
    private NetworkSessionViewModel FindTransport(string sessionId) => _model.Sessions.FirstOrDefault(item => item.AutomationId == sessionId)
        ?? throw new McpException($"SESSION_CLOSED: Transport session '{sessionId}' no longer exists.");
    private RemoteWorkspaceViewModel FindRemote(string sessionId) => _model.RemoteDebug?.Sessions.FirstOrDefault(item => item.AutomationId == sessionId)
        ?? throw new McpException($"SESSION_CLOSED: Terminal session '{sessionId}' no longer exists.");
    private object FindTerminalOwner(string sessionId) => _model.RemoteDebug?.Sessions.FirstOrDefault(item => item.AutomationId == sessionId)
        ?? (object?)_model.RemoteDebug?.LocalShells.FirstOrDefault(item => item.AutomationId == sessionId)
        ?? throw new McpException($"SESSION_CLOSED: Terminal session '{sessionId}' no longer exists.");

    private void RemoveTracked(string sessionId) { if (_tracked.TryRemove(sessionId, out var tracked)) tracked.Detach(); }

    private Task OnUiTaskAsync(Func<Task> action) => _dispatcher.CheckAccess() ? action() : _dispatcher.InvokeAsync(action).Task.Unwrap();
    private Task<T> OnUiAsync<T>(Func<T> action) => _dispatcher.CheckAccess() ? Task.FromResult(action()) : _dispatcher.InvokeAsync(action).Task;
    private Task<T> OnUiAsync<T>(Func<Task<T>> action) => _dispatcher.CheckAccess() ? action() : _dispatcher.InvokeAsync(action).Task.Unwrap();
    private Task OnUiAsync(Action action) { if (_dispatcher.CheckAccess()) { action(); return Task.CompletedTask; } return _dispatcher.InvokeAsync(action).Task; }
    private static byte[] DecodePayload(string data, string encoding, bool appendCrLf)
    {
        var bytes = (encoding ?? "utf8").Trim().ToLowerInvariant() switch
        {
            "utf8" or "utf-8" or "text" => Encoding.UTF8.GetBytes(data ?? string.Empty),
            "hex" => ParseHex(data ?? string.Empty),
            "base64" or "b64" => Convert.FromBase64String(data ?? string.Empty),
            _ => throw new ArgumentException("encoding must be utf8, hex or base64.")
        };
        return appendCrLf ? [.. bytes, (byte)'\r', (byte)'\n'] : bytes;
    }

    private static byte[] ParseHex(string text)
    {
        var normalized = text.Replace(" ", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
        if (normalized.Length % 2 != 0) throw new FormatException("hex data must contain pairs of hexadecimal digits.");
        return Convert.FromHexString(normalized);
    }

    private static System.IO.Ports.Parity ParseParity(string value) => value.Trim().ToLowerInvariant() switch
    {
        "none" or "n" => System.IO.Ports.Parity.None,
        "odd" or "o" => System.IO.Ports.Parity.Odd,
        "even" or "e" => System.IO.Ports.Parity.Even,
        "mark" or "m" => System.IO.Ports.Parity.Mark,
        "space" or "s" => System.IO.Ports.Parity.Space,
        _ => throw new ArgumentException("parity must be none, odd, even, mark or space.")
    };

    private static System.IO.Ports.StopBits ParseStopBits(string value) => value.Trim().ToLowerInvariant() switch
    {
        "one" or "1" => System.IO.Ports.StopBits.One,
        "onepointfive" or "1.5" => System.IO.Ports.StopBits.OnePointFive,
        "two" or "2" => System.IO.Ports.StopBits.Two,
        _ => throw new ArgumentException("stop_bits must be one, onePointFive or two.")
    };

    private static System.IO.Ports.Handshake ParseFlowControl(string value) => value.Trim().ToLowerInvariant() switch
    {
        "none" or "off" => System.IO.Ports.Handshake.None,
        "rtscts" or "rts/cts" or "requesttosend" => System.IO.Ports.Handshake.RequestToSend,
        "xonxoff" or "software" => System.IO.Ports.Handshake.XOnXOff,
        "rtscts+xonxoff" or "both" => System.IO.Ports.Handshake.RequestToSendXOnXOff,
        _ => throw new ArgumentException("flow_control must be none, rtscts, xonxoff or both.")
    };

    private static TransportProtocol ParseProtocol(string value) => value.Trim().ToLowerInvariant() switch
    {
        "tcp" => TransportProtocol.Tcp,
        "udp" => TransportProtocol.Udp,
        "mqtt" => TransportProtocol.Mqtt,
        _ => throw new ArgumentException("protocol must be tcp, udp or mqtt.")
    };

    private static TransportMode ParseMode(string value) => value.Trim().ToLowerInvariant() switch
    {
        "client" => TransportMode.Client,
        "server" => TransportMode.Server,
        _ => throw new ArgumentException("mode must be client or server.")
    };

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        var s3Tasks = _s3Tasks.Values.ToArray();
        foreach (var task in s3Tasks) task.Cancellation.Cancel();
        await Task.WhenAll(s3Tasks.Select(task => task.Work));
        foreach (var task in s3Tasks) task.Cancellation.Dispose();
        var lanTasks = _lanFileTasks.Values.ToArray();
        foreach (var task in lanTasks) task.Cancellation.Cancel();
        await Task.WhenAll(lanTasks.Select(task => task.Work));
        foreach (var task in lanTasks) task.Cancellation.Dispose();
        var sshFileTasks = _remoteFileTasks.Values.ToArray();
        foreach (var task in sshFileTasks) task.Cancellation.Cancel();
        await Task.WhenAll(sshFileTasks.Select(task => task.Work));
        foreach (var task in sshFileTasks) task.Cancellation.Dispose();
        var recordingTasks = _recordingTasks.Values.ToArray();
        foreach (var task in recordingTasks) { task.Cancellation.Cancel(); DetachRecordingSource(task); }
        foreach (var task in recordingTasks)
            if (task.Writer is { } writer) await writer.DisposeAsync();
        await Task.WhenAll(recordingTasks.Select(task => task.Work));
        foreach (var task in recordingTasks) task.Cancellation.Dispose();
        _recordingTasks.Clear();
        var binarySessions = _binarySessions.Values.ToArray();
        _binarySessions.Clear();
        foreach (var session in binarySessions)
        {
            await OnUiTaskAsync(async () => { await session.Window.CloseForAutomationAsync(); session.Window.Close(); });
            session.Gate.Dispose();
        }
        var servers = _iperfServers.Values.ToArray();
        _iperfServers.Clear();
        await Task.WhenAll(servers.Select(handle => handle.StopAsync()));
        if (_dispatcher.CheckAccess())
        {
            foreach (var tracked in _tracked.Values) tracked.Detach();
            _tracked.Clear();
        }
        else
        {
            _dispatcher.Invoke(() => { foreach (var tracked in _tracked.Values) tracked.Detach(); _tracked.Clear(); });
        }
    }

    private sealed class Iperf3ServerHandle(string sessionId, IPAddress address, int port, string? requestId)
    {
        private readonly object _sync = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task _worker = Task.CompletedTask;
        private string _state = "启动中";
        private string _message = "正在启动 iperf3 服务端…";
        private double? _progressSeconds;
        private long? _progressBytes;
        private double? _progressBitsPerSecond;
        private bool? _progressSender;
        private McpIperf3Result? _lastResult;

        public string SessionId { get; } = sessionId;
        public string Endpoint { get; } = address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]:{port}" : $"{address}:{port}";
        public int Port { get; } = port;
        public string? RequestId { get; } = requestId;
        public Task Ready => _ready.Task;

        public void Start()
        {
            _worker = Task.Run(async () =>
            {
                try
                {
                    await Iperf3Client.RunServerAsync(address, port,
                        new Progress<Iperf3Progress>(value =>
                        {
                            lock (_sync)
                            {
                                _state = "运行中"; _progressSeconds = value.Seconds; _progressBytes = value.Bytes;
                                _progressBitsPerSecond = value.BitsPerSecond; _progressSender = value.Sender;
                            }
                        }),
                        new Progress<string>(message =>
                        {
                            lock (_sync) { _message = message; if (message.Contains("正在监听", StringComparison.Ordinal)) _state = "运行中"; }
                            if (message.Contains("正在监听", StringComparison.Ordinal)) _ready.TrySetResult();
                        }),
                        new Progress<Iperf3Result>(result =>
                        {
                            lock (_sync) _lastResult = ToIperf3Result("server", port, result.LocalUdp is not null || result.PeerUdp is not null, result);
                        }),
                        _stop.Token);
                    lock (_sync) { _state = "已停止"; _message = "iperf3 服务端已停止。"; }
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                    lock (_sync) { _state = "已停止"; _message = "iperf3 服务端已停止。"; }
                }
                catch (Exception ex)
                {
                    lock (_sync) { _state = "失败"; _message = ex.GetBaseException().Message; }
                    _ready.TrySetException(ex);
                }
            });
        }

        public McpSessionInfo ToSessionInfo()
        {
            lock (_sync) return new McpSessionInfo(SessionId, "iperf3_server", _state, "iperf3 服务端",
                Endpoint, 0, true, true);
        }

        public McpIperf3ServerStatus ToStatus()
        {
            lock (_sync) return new McpIperf3ServerStatus(SessionId, _state, Endpoint, _message,
                _progressSeconds, _progressBytes, _progressBitsPerSecond, _progressSender, _lastResult);
        }

        public async Task StopAsync()
        {
            _stop.Cancel();
            try { await _worker.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
            finally { _stop.Dispose(); }
        }
    }
    private sealed class RecordingTaskEntry(string taskId, string operation, string sourceSessionId,
        string source, string path)
    {
        internal object Sync { get; } = new();
        internal string TaskId { get; } = taskId;
        internal string Operation { get; } = operation;
        internal string SourceSessionId { get; } = sourceSessionId;
        internal string Source { get; } = source;
        internal string Path { get; } = path;
        internal string TemporaryPath { get; } = path + ".tmp-" + Guid.NewGuid().ToString("N");
        internal TerminalBufferViewModel? Buffer { get; init; }
        internal TrafficRecordingWriter? Writer { get; set; }
        internal Action<DateTimeOffset, bool, ReadOnlyMemory<byte>>? CaptureHandler { get; set; }
        internal long Bytes;
        internal long Records;
        internal string State { get; set; } = "recording";
        internal string Detail { get; set; } = "正在录制原始收发数据。";
        internal DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        internal DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal Task Work { get; set; } = Task.CompletedTask;
    }

    private sealed class BinaryAutomationSession(string sessionId, BinaryEditorWindow window)
    {
        internal string SessionId { get; } = sessionId;
        internal BinaryEditorWindow Window { get; } = window;
        internal SemaphoreSlim Gate { get; } = new(1, 1);
    }

    private sealed class TrackedSession
    {
        private readonly object _writeGate = new();
        private WriteRegistration? _pending;
        private readonly IMqttTransportSession? _mqtt;
        public TrackedSession(string sessionId, object owner, TerminalBufferViewModel terminal)
        {
            SessionId = sessionId; Owner = owner; Terminal = terminal; Buffer = new();
            _mqtt = (owner as NetworkSessionViewModel)?.Session as IMqttTransportSession;
        }
        public string SessionId { get; }
        public object Owner { get; }
        public TerminalBufferViewModel Terminal { get; }
        public McpStreamBuffer Buffer { get; }
        public string Kind => Owner switch { SerialSessionViewModel => "serial", NetworkSessionViewModel => "transport", RemoteWorkspaceViewModel or LocalShellViewModel => "terminal", _ => "unknown" };
        public string State => Owner switch
        {
            SerialSessionViewModel serial => serial.Status,
            NetworkSessionViewModel network => network.State,
            RemoteWorkspaceViewModel remote => remote.ConnectionStatus,
            LocalShellViewModel shell => shell.IsRunning ? "已连接" : "未启动",
            _ => "unknown"
        };
        public void Attach()
        {
            if (_mqtt is not null)
            {
                _mqtt.MessageReceived += OnTransportMessage;
            }
            else
            {
                Terminal.TrafficCaptured += OnCaptured;
                foreach (var entry in Terminal.Entries) Buffer.Append(entry.Timestamp, entry.IsReceived, entry.Data);
            }
        }
        public void Detach()
        {
            if (_mqtt is not null) _mqtt.MessageReceived -= OnTransportMessage;
            else Terminal.TrafficCaptured -= OnCaptured;
        }
        public WriteRegistration BeginWrite(byte[] data) { var registration = new WriteRegistration(data); lock (_writeGate) _pending = registration; return registration; }
        public void AppendManualTx(byte[] data, WriteRegistration registration)
        {
            lock (_writeGate)
            {
                if (!ReferenceEquals(_pending, registration)) return;
                var range = Buffer.Append(DateTimeOffset.Now, false, data);
                registration.Completion.TrySetResult(range);
                _pending = null;
            }
        }
        public void CancelWrite(WriteRegistration registration) { lock (_writeGate) if (ReferenceEquals(_pending, registration)) _pending = null; }
        private void OnTransportMessage(object? sender, TransportMessage message)
        {
            if (message.Kind is not (TransportEventKind.Received or TransportEventKind.Sent)) return;
            var received = message.Kind == TransportEventKind.Received;
            lock (_writeGate)
            {
                if (message.Data.IsEmpty) return;
                var range = Buffer.Append(message.Timestamp, received, message.Data, message.RemoteEndPoint);
                if (!received && _pending is { } pending && message.Data.Span.SequenceEqual(pending.Data))
                {
                    pending.Completion.TrySetResult(range);
                    _pending = null;
                }
            }
        }
        private void OnCaptured(DateTimeOffset timestamp, bool received, ReadOnlyMemory<byte> data)
        {
            lock (_writeGate)
            {
                var range = Buffer.Append(timestamp, received, data);
                if (!received && _pending is { } pending && data.Span.SequenceEqual(pending.Data))
                {
                    pending.Completion.TrySetResult(range);
                    _pending = null;
                }
            }
        }
        public McpSessionInfo ToInfo()
        {
            var canRead = Owner is not LocalShellViewModel { IsRunning: false };
            var canWrite = Owner is SerialSessionViewModel { IsOpen: true } or NetworkSessionViewModel { CanSend: true } or RemoteWorkspaceViewModel { IsConnected: true } or LocalShellViewModel { IsRunning: true };
            return new McpSessionInfo(SessionId, Kind, State, Title, Detail, Buffer.LastSequence, canRead, canWrite);
        }
        private string Title => Owner switch { SerialSessionViewModel s => s.Title, NetworkSessionViewModel s => $"{s.Protocol} {s.Mode}", RemoteWorkspaceViewModel s => s.TabTitle, LocalShellViewModel s => s.TabTitle, _ => SessionId };
        private string Detail => Owner switch { SerialSessionViewModel s => s.SelectedSerialPort?.SelectionLabel ?? "未选择串口", NetworkSessionViewModel s => s.Detail, RemoteWorkspaceViewModel s => s.ConnectionDetail, LocalShellViewModel s => s.InitialDirectory, _ => string.Empty };
    }

    private sealed class WriteRegistration(byte[] data)
    {
        public byte[] Data { get; } = data;
        public TaskCompletionSource<(long Start, long Next)> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
