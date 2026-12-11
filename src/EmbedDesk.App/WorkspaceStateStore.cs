using System.IO;
using System.Text.Json;
using EmbedDesk.App.Controls;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Diagnostics;

namespace EmbedDesk.App;

// Construct whitelisted copies: credentials, payloads and live state never belong here.
internal sealed class WorkspaceStateStore : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    private readonly object _gate = new();
    private readonly Timer _timer;
    private WorkspaceState _state = new();
    private bool _dirty, _disposed;
    internal string FilePath { get; }
    internal string? SaveError { get; private set; }

    internal WorkspaceStateStore(string? directory)
    {
        FilePath = Path.Combine(directory ?? AppDataPaths.SettingsDirectory, "workspace-tabs.json");
        try
        {
            if (File.Exists(FilePath) && new FileInfo(FilePath).Length <= 1024 * 1024)
            {
                var saved = JsonSerializer.Deserialize<WorkspaceState>(File.ReadAllText(FilePath), JsonOptions);
                if (saved?.Version == 1) _state = saved;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        _timer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
    }

    internal WorkspaceState Snapshot() { lock (_gate) return _state; }
    internal void SaveRemote(RemoteTabState[] tabs, int selectedIndex)
    {
        lock (_gate) Update(_state with { RemoteTabs = tabs, RemoteSelectedIndex = selectedIndex });
    }
    internal void SaveDebug(DebugTabState[] tabs, int selectedIndex)
    {
        lock (_gate) Update(_state with { DebugTabs = tabs, DebugSelectedIndex = selectedIndex });
    }
    private void Update(WorkspaceState state)
    {
        if (_disposed) return;
        _state = state;
        _dirty = true;
        _timer.Change(400, Timeout.Infinite);
    }
    internal void Flush()
    {
        lock (_gate)
        {
            if (!_dirty) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath + ".tmp", JsonSerializer.Serialize(_state, JsonOptions));
                File.Move(FilePath + ".tmp", FilePath, overwrite: true);
                _dirty = false;
                SaveError = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SaveError = ex.Message; }
        }
    }
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Dispose();
            Flush();
        }
    }
}

internal sealed record WorkspaceState
{
    public int Version { get; init; } = 1;
    // Null means never recorded; [] preserves a deliberately empty workspace.
    public RemoteTabState[]? RemoteTabs { get; init; }
    public int RemoteSelectedIndex { get; init; } = -1;
    public DebugTabState[]? DebugTabs { get; init; }
    public int DebugSelectedIndex { get; init; } = -1;
}

internal sealed record RemoteTabState
{
    public bool IsLocalShell { get; init; }
    public string CustomTitle { get; init; } = "";
    public string? Directory { get; init; }
    public RemoteTabProfile? Profile { get; init; }
    public bool IsDirectoryPaneExpanded { get; init; }
    // Null migrates workspaces saved before connection-list bindings existed.
    public bool? IsProfileLinked { get; init; }
}

internal sealed record RemoteTabProfile
{
    public string Name { get; init; } = "";
    public RemoteProtocol Protocol { get; init; }
    public string Host { get; init; } = "";
    public int Port { get; init; }
    public string Username { get; init; } = "";
    public bool AcceptUnknownHostKey { get; init; }
    public RemoteAuthenticationMode AuthenticationMode { get; init; }
    public string PrivateKeyPath { get; init; } = "";
    public string S3Region { get; init; } = "us-east-1";
    public string S3Bucket { get; init; } = "";
    public string S3CredentialTarget { get; init; } = "";
    public bool RememberS3Credentials { get; init; }
    internal static RemoteTabProfile Capture(RemoteConnectionProfile profile) => new()
    {
        Name = profile.Name, Protocol = profile.Protocol, Host = profile.Host, Port = profile.Port, Username = profile.Username,
        AcceptUnknownHostKey = profile.AcceptUnknownHostKey, AuthenticationMode = profile.AuthenticationMode, PrivateKeyPath = profile.PrivateKeyPath,
        S3Region = profile.S3Region, S3Bucket = profile.S3Bucket, RememberS3Credentials = profile.RememberS3Credentials,
        S3CredentialTarget = profile.RememberS3Credentials ? profile.S3CredentialTarget : ""
    };
    internal RemoteConnectionProfile Restore() => new()
    {
        Name = Name, Protocol = Protocol, Host = Host, Port = Port, Username = Username,
        AcceptUnknownHostKey = AcceptUnknownHostKey, AuthenticationMode = AuthenticationMode, PrivateKeyPath = PrivateKeyPath,
        S3Region = S3Region, S3Bucket = S3Bucket, RememberS3Credentials = RememberS3Credentials,
        S3CredentialTarget = RememberS3Credentials ? S3CredentialTarget : ""
    };
}

internal sealed record DebugTabState
{
    public DebugSessionKind Kind { get; init; }
    public string CustomTitle { get; init; } = "";
    public DebugToolEndpoint? Endpoint { get; init; }
    public TransportOptions? Network { get; init; }
    public bool ShellMode { get; init; }
    public HttpServerToolPreferences? HttpServer { get; init; }
    public BluetoothSessionConfig? Bluetooth { get; init; }
    internal static TransportOptions CaptureNetwork(TransportOptions source) => new()
    {
        Protocol = source.Protocol, Mode = source.Mode, LocalHost = source.LocalHost, LocalPort = source.LocalPort,
        ClientLocalAddress = source.ClientLocalAddress, RemoteHost = source.RemoteHost, RemotePort = source.RemotePort,
        ConnectTimeoutMilliseconds = source.ConnectTimeoutMilliseconds, LockFirstUdpPeer = source.LockFirstUdpPeer,
        AutoReconnect = source.AutoReconnect, ReconnectDelay = source.ReconnectDelay, ReceiveBufferSize = source.ReceiveBufferSize,
        TreatAsHttp = source.TreatAsHttp, UseCrLf = source.UseCrLf, MqttTopic = source.MqttTopic,
        MqttClientId = source.MqttClientId, MqttUsername = source.MqttUsername, MqttUseTls = source.MqttUseTls
    };
}
