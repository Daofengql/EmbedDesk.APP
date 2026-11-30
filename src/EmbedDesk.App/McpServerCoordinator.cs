using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using EmbedDesk.App.Mcp;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Mcp;

namespace EmbedDesk.App;

/// <summary>Owns MCP lifecycle and keeps the bearer token in Windows Credential Manager.</summary>
public sealed class McpServerCoordinator : IAsyncDisposable
{
    internal const string CredentialTarget = "EmbedDesk/McpServerToken";
    private static readonly System.Text.Json.JsonSerializerOptions ClientConfigJsonOptions = new() { WriteIndented = true };
    private readonly MainWindowViewModel _model;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private McpServerHost? _host;
    private WpfMcpAutomationHost? _automation;
    private bool _disposed;

    public McpServerCoordinator(MainWindowViewModel model) => _model = model ?? throw new ArgumentNullException(nameof(model));

    public string? Endpoint { get; private set; }
    public string? LastError { get; private set; }
    public bool IsRunning => _host is not null;

    public async Task StartFromSettingsAsync()
    {
        var settings = _model.McpSettings;
        if (!settings.Enabled) return;
        try { await ApplySettingsAsync(settings); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception or SocketException)
        {
            LastError = ex.Message;
        }
    }

    public async Task ApplySettingsAsync(McpServerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings = settings.Clone();
        settings.Normalize();
        await _lifecycleGate.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await StopCoreAsync();
            Endpoint = null;
            LastError = null;
            if (!settings.Enabled) return;
            var token = EnsureToken();
            _automation = new WpfMcpAutomationHost(_model, settings);
            var host = new McpServerHost(_automation, settings, token);
            try
            {
                await host.StartAsync();
                _host = host;
                Endpoint = host.Endpoint;
            }
            catch (Exception ex) when (ex is HttpListenerException or SocketException or UnauthorizedAccessException or IOException or InvalidOperationException)
            {
                LastError = ex.Message;
                await host.DisposeAsync();
                await _automation.DisposeAsync();
                _automation = null;
            }
        }
        finally { _lifecycleGate.Release(); }
    }

    public async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync();
        try { await StopCoreAsync(); }
        finally { _lifecycleGate.Release(); }
    }

    private async Task StopCoreAsync()
    {
        var host = _host;
        _host = null;
        if (host is not null) await host.DisposeAsync();
        var automation = _automation;
        _automation = null;
        if (automation is not null) await automation.DisposeAsync();
        Endpoint = null;
    }

    public string GetOrCreateToken()
    {
        var token = WindowsCredentialStore.Read(CredentialTarget)?.Secret;
        if (!string.IsNullOrWhiteSpace(token)) return token;
        return ResetToken();
    }

    public string ResetToken()
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        WindowsCredentialStore.Save(CredentialTarget, token, string.Empty, "EmbedDesk MCP client token");
        return token;
    }

    public string CreateClientConfiguration(int? port = null)
    {
        var endpoint = Endpoint ?? $"http://127.0.0.1:{(port is >= 1024 and <= 65535 ? port.Value : _model.McpSettings.Port)}/mcp";
        var token = GetOrCreateToken();
        var config = new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["embeddesk"] = new
                {
                    type = "streamable-http",
                    url = endpoint,
                    headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token }
                }
            }
        };
        return System.Text.Json.JsonSerializer.Serialize(config, ClientConfigJsonOptions);
    }
    private string EnsureToken() => WindowsCredentialStore.Read(CredentialTarget)?.Secret is { Length: >= 32 } token ? token : ResetToken();

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAsync();
        _lifecycleGate.Dispose();
    }
}
