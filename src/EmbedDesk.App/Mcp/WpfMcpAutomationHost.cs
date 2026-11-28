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
using EmbedDesk.App.RemoteDesktop;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Connections;
using EmbedDesk.Infrastructure.Firmware;
using EmbedDesk.Infrastructure.Networking;
using EmbedDesk.Mcp;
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
    private readonly ConcurrentDictionary<string, McpRemoteFileWriteResult> _completedFileWrites = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<McpRemoteFileWriteResult>>> _pendingFileWrites = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _completedFileWriteOrder = new();
    private readonly ConcurrentDictionary<string, object> _completedHighRisk = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<object>>> _pendingHighRisk = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _completedHighRiskOrder = new();
    private readonly ConcurrentDictionary<string, McpDesktopInputResult> _completedDesktopInputs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<McpDesktopInputResult>>> _pendingDesktopInputs = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _completedDesktopInputOrder = new();
    private readonly ConcurrentDictionary<string, Iperf3ServerHandle> _iperfServers = new(StringComparer.Ordinal);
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
        return new McpAppStatus(
            true,
            typeof(WpfMcpAutomationHost).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
            $"http://127.0.0.1:{_settings.Port}/mcp",
            sessions.Count + desktopCount + iperfCount,
            new McpCapabilitySummary(true, _settings.AllowSerialWrites, true, _settings.AllowTransportWrites,
                true, _settings.AllowTerminalWrites, _settings.AllowRemoteExec, _settings.AllowActiveProbes, _settings.AllowRemoteFiles,
                _settings.AllowRemoteFileWrites, _settings.AllowHighRiskOperations, _settings.AllowDesktopScreenshots, _settings.AllowDesktopInput, _settings.AllowIperf3),
            _settings.AllowHighRiskOperations
                ? "Loopback-only, bearer-token protected. High-risk tools can bypass native confirmation for explicitly scoped operations."
                : "Loopback-only, bearer-token protected. Destructive device and media operations require high-risk mode.");
    });

    public Task<IReadOnlyList<McpSessionInfo>> ListSessionsAsync(CancellationToken cancellationToken = default) => OnUiAsync<IReadOnlyList<McpSessionInfo>>(() =>
    {
        var sessions = CollectTrackedSessions().Select(session => session.ToInfo()).ToList();
        if (_model.RemoteDebug is { } remote)
            sessions.AddRange(remote.DesktopSessions.Where(session => !session.IsDisposed).Select(ToDesktopSessionInfo));
        sessions.AddRange(_iperfServers.Values.Select(handle => handle.ToSessionInfo()));
        return sessions.OrderBy(session => session.SessionId, StringComparer.Ordinal).ToArray();
    });

    public Task<McpDeviceStatus> GetDeviceStatusAsync(CancellationToken cancellationToken = default) => OnUiAsync(() =>
    {
        var center = _model.Connections;
        return new McpDeviceStatus(
            center.IsOnline,
            center.Status,
            center.Approvals.Count,
            center.LocalServices.Select(service => new McpDeviceService(service.Id, service.Name, service.ProtocolLabel, service.Endpoint, service.Enabled, string.Empty, string.Empty)).ToArray(),
            center.RemoteServices.Select(service => new McpDeviceService(service.Service.Id, service.Service.Name, service.Service.ProtocolLabel, service.TargetEndpoint, service.Service.Enabled, service.DeviceId, service.SessionId)).ToArray(),
            center.Peers.Select(peer => new McpDevicePeer(peer.DeviceId, peer.IsOwner, peer.State, peer.Path, peer.SentBytes, peer.ReceivedBytes)).ToArray(),
            center.Mappings.Select(mapping => new McpDeviceMapping(mapping.ServiceName, mapping.LocalPort, mapping.Error.Length == 0 ? "运行中" : mapping.Error,
                mapping.SentBytes, mapping.ReceivedBytes, mapping.Error)).ToArray());
    });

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

    public Task<IReadOnlyList<McpMappingRuleInfo>> ListMappingsAsync(CancellationToken cancellationToken = default)
    {
        RequireHighRisk();
        return OnUiAsync<IReadOnlyList<McpMappingRuleInfo>>(() => _model.Connections.MappingRules.Select(ToMappingInfo).ToArray());
    }

    public async Task<McpMappingRuleInfo> SetMappingAsync(string deviceId, string serviceId, string kind, int localPort,
        bool enabled, CancellationToken cancellationToken = default)
    {
        RequireHighRisk();
        var expectedKind = ParseSharedServiceKind(kind);
        if (expectedKind == SharedServiceKind.Serial) throw new McpException("MAPPING_KIND_UNSUPPORTED: This MCP tool currently supports TCP and UDP mappings only.");
        if (localPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(localPort));
        return await OnUiAsync(async () =>
        {
            var center = _model.Connections;
            var service = center.RemoteServices.FirstOrDefault(item =>
                string.Equals(item.DeviceId, deviceId?.Trim(), StringComparison.OrdinalIgnoreCase)
                && string.Equals(item.Service.Id, serviceId?.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new McpException("MAPPING_SERVICE_NOT_FOUND: The remote service is offline or its IDs do not match.");
            if (service.Service.Kind != expectedKind)
                throw new McpException("MAPPING_KIND_MISMATCH: kind does not match the published remote service.");
            var existing = center.MappingRules.FirstOrDefault(rule =>
                rule.Rule.DeviceId == service.DeviceId && rule.Rule.ServiceId == service.Service.Id
                && rule.Rule.Kind == expectedKind && rule.Rule.LocalPort == localPort);
            if (!enabled)
            {
                if (existing is null) throw new McpException("MAPPING_NOT_FOUND: No matching saved mapping rule exists.");
                await center.DisableRuleAsync(existing);
                if (existing.MappingId is not null)
                    throw new McpException("MAPPING_DISABLE_FAILED: " + (center.Error.Length == 0 ? "The mapping is still active." : center.Error));
                return ToMappingInfo(existing);
            }
            if (existing?.MappingId is not null) return ToMappingInfo(existing);
            var mapped = await center.MapAsync(service, localPort);
            if (!mapped) throw new McpException("MAPPING_FAILED: " + (center.Error.Length == 0 ? "The mapping could not be enabled." : center.Error));
            var rule = center.MappingRules.FirstOrDefault(item =>
                item.Rule.DeviceId == service.DeviceId && item.Rule.ServiceId == service.Service.Id
                && item.Rule.Kind == expectedKind && item.Rule.LocalPort == localPort)
                ?? throw new McpException("MAPPING_FAILED: The mapping rule was not returned by the connection center.");
            return ToMappingInfo(rule);
        });
    }

    public async Task DeleteMappingAsync(string ruleId, CancellationToken cancellationToken = default)
    {
        RequireHighRisk();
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
    private sealed class TrackedSession
    {
        private readonly object _writeGate = new();
        private WriteRegistration? _pending;
        public TrackedSession(string sessionId, object owner, TerminalBufferViewModel terminal)
        {
            SessionId = sessionId; Owner = owner; Terminal = terminal; Buffer = new();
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
        public void Attach() { Terminal.TrafficCaptured += OnCaptured; foreach (var entry in Terminal.Entries) Buffer.Append(entry.Timestamp, entry.IsReceived, entry.Data); }
        public void Detach() => Terminal.TrafficCaptured -= OnCaptured;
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