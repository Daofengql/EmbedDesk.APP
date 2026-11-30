using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace EmbedDesk.Mcp;

/// <summary>
/// Loopback-only MCP Streamable HTTP host. Each POST is independent at the MCP
/// transport layer; EmbedDesk sessions provide the long-lived domain state.
/// </summary>
public sealed class McpServerHost : IAsyncDisposable
{
    private const int MaximumRequestBytes = 1024 * 1024;
    private readonly IMcpAutomationHost _automation;
    private readonly McpServerSettings _settings;
    private readonly string _token;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ConcurrentDictionary<long, Task> _requests = new();
    private readonly SemaphoreSlim _requestGate = new(16, 16);
    private readonly CancellationTokenSource _stopping = new();
    private HttpListener? _listener;
    private Task? _acceptLoop;
    private long _nextRequestId;
    private bool _disposed;

    public McpServerHost(IMcpAutomationHost automation, McpServerSettings settings, string token, ILoggerFactory? loggerFactory = null)
    {
        _automation = automation ?? throw new ArgumentNullException(nameof(automation));
        _settings = settings?.Clone() ?? throw new ArgumentNullException(nameof(settings));
        _settings.Normalize();
        if (string.IsNullOrWhiteSpace(token) || token.Length < 32) throw new ArgumentException("MCP token is missing or too short.", nameof(token));
        _token = token;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
    }

    public string Endpoint => $"http://127.0.0.1:{_settings.Port}/mcp";
    public bool IsRunning => _listener?.IsListening == true;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsRunning) return Task.CompletedTask;
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{_settings.Port}/");
        try
        {
            listener.Start();
        }
        catch
        {
            listener.Close();
            throw;
        }
        _listener = listener;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, _stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync().ConfigureAwait(false); }
            catch (HttpListenerException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception) when (cancellationToken.IsCancellationRequested) { break; }

            var id = Interlocked.Increment(ref _nextRequestId);
            var task = ProcessRequestAsync(context, cancellationToken);
            _requests[id] = task;
            _ = task.ContinueWith(completed => _requests.TryRemove(id, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private async Task ProcessRequestAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var request = context.Request;
            using var response = context.Response;
            SetSecurityHeaders(response);
            if (!IsLoopbackHost(request.Headers["Host"]))
            {
                await WriteJsonErrorAsync(response, HttpStatusCode.BadRequest, (int)McpErrorCode.InvalidRequest, "MCP only accepts a loopback Host header.", default, cancellationToken).ConfigureAwait(false);
                return;
            }
            if (!IsAllowedOrigin(request.Headers["Origin"]))
            {
                await WriteJsonErrorAsync(response, HttpStatusCode.Forbidden, (int)McpErrorCode.InvalidRequest, "Cross-origin MCP requests are not allowed.", default, cancellationToken).ConfigureAwait(false);
                return;
            }
            if (!HasValidToken(request.Headers["Authorization"]))
            {
                response.AddHeader("WWW-Authenticate", "Bearer");
                await WriteJsonErrorAsync(response, HttpStatusCode.Unauthorized, (int)McpErrorCode.InvalidRequest, "A valid EmbedDesk MCP bearer token is required.", default, cancellationToken).ConfigureAwait(false);
                return;
            }
            if (request.HttpMethod != "POST" || !string.Equals(request.Url?.AbsolutePath, "/mcp", StringComparison.OrdinalIgnoreCase))
            {
                response.StatusCode = (int)HttpStatusCode.MethodNotAllowed;
                response.AddHeader("Allow", "POST");
                return;
            }
            var accepts = request.Headers["Accept"] ?? string.Empty;
            if (!accepts.Contains("*/*", StringComparison.OrdinalIgnoreCase)
                && (!accepts.Contains("application/json", StringComparison.OrdinalIgnoreCase)
                    || !accepts.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase)))
            {
                await WriteJsonErrorAsync(response, HttpStatusCode.NotAcceptable, (int)McpErrorCode.InvalidRequest, "Client must accept application/json and text/event-stream.", default, cancellationToken).ConfigureAwait(false);
                return;
            }

            byte[] body;
            try { body = await ReadBodyAsync(request.InputStream, request.ContentLength64, cancellationToken).ConfigureAwait(false); }
            catch (InvalidDataException ex)
            {
                await WriteJsonErrorAsync(response, HttpStatusCode.RequestEntityTooLarge, (int)McpErrorCode.InvalidRequest, ex.Message, default, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                await WriteJsonErrorAsync(response, HttpStatusCode.RequestTimeout, (int)McpErrorCode.InvalidRequest, "Timed out reading MCP request body.", default, cancellationToken).ConfigureAwait(false);
                return;
            }

            JsonRpcMessage? message;
            try { message = JsonSerializer.Deserialize(body, GetMessageTypeInfo()); }
            catch (JsonException ex)
            {
                await WriteJsonErrorAsync(response, HttpStatusCode.BadRequest, (int)McpErrorCode.ParseError, "Invalid JSON-RPC message: " + ex.Message, default, cancellationToken).ConfigureAwait(false);
                return;
            }
            if (message is null)
            {
                await WriteJsonErrorAsync(response, HttpStatusCode.BadRequest, (int)McpErrorCode.InvalidRequest, "The request body did not contain a JSON-RPC message.", default, cancellationToken).ConfigureAwait(false);
                return;
            }

            var protocolVersion = request.Headers["MCP-Protocol-Version"];
            if (!string.IsNullOrWhiteSpace(protocolVersion))
            {
                message.Context ??= new JsonRpcMessageContext();
                message.Context.ProtocolVersion = protocolVersion;
            }

            response.ContentType = "text/event-stream";
            response.Headers["Cache-Control"] = "no-cache, no-store";
            response.Headers["Content-Encoding"] = "identity";
            response.Headers["X-Accel-Buffering"] = "no";
            response.SendChunked = true;
            response.KeepAlive = true;

            var transport = new StreamableHttpServerTransport(_loggerFactory) { Stateless = true };
            await using var server = McpServer.Create(transport, CreateServerOptions(), _loggerFactory, null);
            using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
            var runTask = server.RunAsync(requestLifetime.Token);
            var wroteResponse = await transport.HandlePostRequestAsync(message, response.OutputStream, requestLifetime.Token).ConfigureAwait(false);
            if (!wroteResponse)
            {
                response.ContentType = null;
                response.StatusCode = (int)HttpStatusCode.Accepted;
            }
            response.OutputStream.Close();
            requestLifetime.Cancel();
            await transport.DisposeAsync().ConfigureAwait(false);
            try { await runTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            try
            {
                if (context.Response.OutputStream.CanWrite)
                    await WriteJsonErrorAsync(context.Response, HttpStatusCode.InternalServerError, (int)McpErrorCode.InternalError, ex.Message, default, cancellationToken).ConfigureAwait(false);
            }
            catch { }
        }
        finally
        {
            try { context.Response.Close(); } catch { }
            _requestGate.Release();
        }
    }

    private ModelContextProtocol.Server.McpServerOptions CreateServerOptions() => new()
    {
        ServerInfo = new Implementation { Name = "EmbedDesk", Version = typeof(McpServerHost).Assembly.GetName().Version?.ToString(3) ?? "0.0.0" },
        ServerInstructions = "Use EmbedDesk tools instead of shell commands for COM, TCP/UDP and SSH sessions. " +
            "All live streams expose a monotonic sequence cursor. For SSH, terminal_write and terminal_read are independent full-duplex operations: " +
            "pass the write result's next_sequence to terminal_read so the write echo is skipped, or use wait_ms=0 for non-blocking polling. " +
            "Never assume a read waits for input that requires a later write. VNC desktop tools use remote pixel coordinates and return PNG screenshots; iperf3 exposes both one-shot client tests and managed local servers. High-risk tools are exposed only after the local user explicitly enables high-risk mode; use exact resource IDs and request_id where provided.",
        ToolCollection = new McpToolCatalog(_automation, _settings).Create()
    };

    private bool HasValidToken(string? authorization)
    {
        if (authorization is null || !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
        var supplied = Encoding.UTF8.GetBytes(authorization[7..].Trim());
        var expected = Encoding.UTF8.GetBytes(_token);
        return supplied.Length == expected.Length && CryptographicOperations.FixedTimeEquals(supplied, expected);
    }

    private bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return true;
        return host.Equals($"127.0.0.1:{_settings.Port}", StringComparison.OrdinalIgnoreCase)
            || host.Equals($"localhost:{_settings.Port}", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsAllowedOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin)) return true;
        return origin.Equals($"http://127.0.0.1:{_settings.Port}", StringComparison.OrdinalIgnoreCase)
            || origin.Equals($"http://localhost:{_settings.Port}", StringComparison.OrdinalIgnoreCase);
    }

    private static void SetSecurityHeaders(HttpListenerResponse response)
    {
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Cache-Control"] = "no-store";
    }

    private static async Task<byte[]> ReadBodyAsync(Stream input, long contentLength, CancellationToken cancellationToken)
    {
        if (contentLength > MaximumRequestBytes) throw new InvalidDataException("MCP request body exceeds 1 MiB.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var output = new MemoryStream(contentLength is > 0 and <= MaximumRequestBytes ? (int)contentLength : 4096);
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > MaximumRequestBytes) throw new InvalidDataException("MCP request body exceeds 1 MiB.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static JsonTypeInfo<JsonRpcMessage> GetMessageTypeInfo() =>
        (JsonTypeInfo<JsonRpcMessage>)McpJsonUtilities.ProtocolOptions.GetTypeInfo(typeof(JsonRpcMessage));

    private static async Task WriteJsonErrorAsync(HttpListenerResponse response, HttpStatusCode status, int code, string message,
        RequestId requestId, CancellationToken cancellationToken)
    {
        response.StatusCode = (int)status;
        response.ContentType = "application/json";
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            jsonrpc = "2.0",
            id = requestId.Id,
            error = new { code, message }
        });
        await response.OutputStream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _stopping.Cancel();
        try { _listener?.Stop(); } catch { }
        try { _listener?.Close(); } catch { }
        if (_acceptLoop is not null) try { await _acceptLoop.ConfigureAwait(false); } catch { }
        var tasks = _requests.Values.ToArray();
        if (tasks.Length > 0) try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }
        _requestGate.Dispose();
        _stopping.Dispose();
    }
}