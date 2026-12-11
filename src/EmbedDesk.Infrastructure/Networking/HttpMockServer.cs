using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using EmbedDesk.Infrastructure.Security;

namespace EmbedDesk.Infrastructure.Networking;

public sealed class HttpMockServer : IAsyncDisposable
{
    public const int MaxRetainedRequests = 500;
    public const long MaxRetainedPayloadBytes = 32L * 1024 * 1024;
    private const int IdleKeepAliveTimeoutMs = 60_000;
    private const int RequestReadTimeoutMs = 30_000;
    private const int MaxRequestsPerConnection = 100;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed class PendingManualReplyState(TaskCompletionSource<HttpMockManualReply> completion)
    {
        public TaskCompletionSource<HttpMockManualReply> Completion { get; } = completion;
    }

    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly List<HttpMockRequestRecord> _records = [];
    private readonly Dictionary<Guid, PendingManualReplyState> _pendingReplies = [];
    private readonly Dictionary<Task, CancellationTokenSource> _activeClients = [];

    private HttpMockServerOptions _options = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _acceptCancellation;
    private Task? _acceptTask;
    private X509Certificate2? _serverCertificate;
    private string _certificateSummary = string.Empty;
    private string _lastError = string.Empty;
    private int _boundPort;
    private IPAddress _boundAddress = IPAddress.Any;
    private long _totalRetainedBytes;
    private long _sequence;
    private long _totalRequests;
    private long _totalBytesReceived;
    private long _totalBytesSent;
    private int _activeConnections;
    private bool _disposed;

    public bool IsListening => _listener is not null;
    public bool HasActiveWork => IsListening;

    public event EventHandler? StatusChanged;
    public event EventHandler<HttpMockRequestRecord>? RequestRecorded;
    public event EventHandler<HttpMockRequestRecord>? RequestUpdated;

    public HttpMockServerOptions SnapshotOptions()
    {
        lock (_stateLock) return CloneOptions(_options);
    }

    public void UpdateOptions(HttpMockServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        lock (_stateLock)
        {
            _options = CloneOptions(options);
        }
    }

    public HttpMockServerStatus SnapshotStatus()
    {
        bool listening;
        string scheme;
        int port;
        IPAddress addr;
        string certSummary;
        string lastError;
        int pendingCount;

        lock (_stateLock)
        {
            listening = _listener is not null;
            scheme = _options.UseHttps ? "https" : "http";
            port = listening ? _boundPort : _options.Port;
            addr = listening ? _boundAddress : ParseBindAddressOrDefault(_options.ListenAddress);
            certSummary = _certificateSummary;
            lastError = _lastError;
            pendingCount = _pendingReplies.Count;
        }

        var endpoint = listening
            ? FormatHostPort(addr, port)
            : FormatHostPort(addr, port);
        var urls = listening ? BuildAccessibleUrls(scheme, addr, port) : Array.Empty<string>();
        return new HttpMockServerStatus(
            listening,
            scheme,
            endpoint,
            port,
            urls,
            Volatile.Read(ref _activeConnections),
            Interlocked.Read(ref _totalRequests),
            Interlocked.Read(ref _totalBytesReceived),
            Interlocked.Read(ref _totalBytesSent),
            pendingCount,
            certSummary,
            lastError);
    }

    public HttpMockRequestRecord[] SnapshotRequests()
    {
        lock (_stateLock) return [.. _records];
    }

    public void ClearRequests()
    {
        lock (_stateLock)
        {
            _records.RemoveAll(r => !r.IsPendingManualReply);
            _totalRetainedBytes = _records.Sum(r => (long)r.BodyBytes.Length + r.RawWireBytes.Length);
        }
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool SubmitManualReply(Guid requestId, HttpMockManualReply reply)
    {
        PendingManualReplyState? pending;
        lock (_stateLock)
        {
            if (!_pendingReplies.Remove(requestId, out pending)) return false;
        }
        var ok = pending.Completion.TrySetResult(reply);
        StatusChanged?.Invoke(this, EventArgs.Empty);
        return ok;
    }

    public bool CancelManualReply(Guid requestId)
    {
        PendingManualReplyState? pending;
        lock (_stateLock)
        {
            if (!_pendingReplies.Remove(requestId, out pending)) return false;
        }
        var ok = pending.Completion.TrySetCanceled();
        StatusChanged?.Invoke(this, EventArgs.Empty);
        return ok;
    }

    public async Task StartAsync(HttpMockServerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_listener is not null) await StopCoreAsync();

            var bindAddress = ParseBindAddress(options.ListenAddress);
            if (options.Port is < 0 or > 65535)
                throw new ArgumentOutOfRangeException(nameof(options), "监听端口必须为 0–65535。");

            X509Certificate2? cert = null;
            var certSummary = string.Empty;
            if (options.UseHttps)
                (cert, certSummary) = LoadOrCreateCertificate(options, bindAddress);

            var listener = new TcpListener(bindAddress, options.Port);
            try
            {
                listener.Start(64);
                var boundEndpoint = (IPEndPoint)listener.LocalEndpoint;
                lock (_stateLock)
                {
                    _options = CloneOptions(options);
                    _listener = listener;
                    _boundPort = boundEndpoint.Port;
                    _boundAddress = boundEndpoint.Address;
                    _serverCertificate?.Dispose();
                    _serverCertificate = cert;
                    _certificateSummary = certSummary;
                    _lastError = string.Empty;
                    _acceptCancellation = new CancellationTokenSource();
                    _acceptTask = Task.Run(() => AcceptLoopAsync(listener, _acceptCancellation.Token), CancellationToken.None);
                }
            }
            catch
            {
                listener.Stop();
                cert?.Dispose();
                throw;
            }
        }
        catch (Exception ex)
        {
            SetLastError(ex.Message);
            throw;
        }
        finally
        {
            _lifecycleGate.Release();
        }
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync();
        try { await StopCoreAsync(); }
        finally { _lifecycleGate.Release(); }
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public static string ExportRulesJson(IEnumerable<HttpMockRouteRule> rules) =>
        JsonSerializer.Serialize(rules.ToArray(), JsonOptions);

    public static string BuildCurlCommand(HttpMockRequestRecord record) =>
        HttpMockWireCodec.BuildCurlCommand(record);

    public static IReadOnlyList<HttpMockRouteRule> ImportRulesJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) throw new FormatException("规则 JSON 不能为空。");
        if (json.Length > 1024 * 1024) throw new FormatException("规则文件过大（上限 1 MiB）。");
        var loaded = JsonSerializer.Deserialize<HttpMockRouteRule[]>(json, JsonOptions)
            ?? throw new FormatException("未能识别有效的路由规则列表。");
        if (loaded.Length > 200) throw new FormatException("单次最多导入 200 条路由规则。");
        return loaded.Select(rule => rule with
        {
            Id = string.IsNullOrWhiteSpace(rule.Id) ? Guid.NewGuid().ToString("N") : rule.Id,
            Name = string.IsNullOrWhiteSpace(rule.Name) ? "导入规则" : rule.Name.Trim(),
            Method = string.IsNullOrWhiteSpace(rule.Method) ? "ANY" : rule.Method.Trim().ToUpperInvariant(),
            PathPattern = string.IsNullOrWhiteSpace(rule.PathPattern) ? "/" : rule.PathPattern.Trim(),
            StatusCode = Math.Clamp(rule.StatusCode, 100, 599),
            DelayMs = Math.Clamp(rule.DelayMs, 0, 60_000)
        }).ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;
            await StopCoreAsync();
        }
        finally
        {
            _lifecycleGate.Release();
            _lifecycleGate.Dispose();
        }
    }

    private async Task StopCoreAsync()
    {
        var listener = _listener;
        var cancel = _acceptCancellation;
        var acceptTask = _acceptTask;
        X509Certificate2? cert;
        PendingManualReplyState[] pending;
        CancellationTokenSource[] clientCancels;
        Task[] clientTasks;

        lock (_stateLock)
        {
            _listener = null;
            _acceptCancellation = null;
            _acceptTask = null;
            cert = _serverCertificate;
            _serverCertificate = null;
            _certificateSummary = string.Empty;
            pending = _pendingReplies.Values.ToArray();
            _pendingReplies.Clear();
            clientCancels = _activeClients.Values.ToArray();
            clientTasks = _activeClients.Keys.ToArray();
        }

        foreach (var item in pending) item.Completion.TrySetCanceled();
        try { cancel?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        foreach (var clientCancel in clientCancels)
        {
            try { clientCancel.Cancel(); } catch { }
        }
        if (acceptTask is not null)
        {
            try { await acceptTask; } catch { }
        }
        if (clientTasks.Length > 0)
        {
            try { await Task.WhenAll(clientTasks); } catch { }
        }
        cancel?.Dispose();
        cert?.Dispose();
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cancellationToken);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex)
            {
                if (!cancellationToken.IsCancellationRequested) SetLastError($"监听异常：{ex.Message}");
                break;
            }

            var clientCancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task? clientTask = null;
            clientTask = Task.Run(async () =>
            {
                try { await HandleClientAsync(client, clientCancel.Token); }
                finally
                {
                    lock (_stateLock)
                    {
                        if (clientTask is not null) _activeClients.Remove(clientTask);
                    }
                    clientCancel.Dispose();
                }
            }, CancellationToken.None);

            lock (_stateLock)
            {
                if (!_acceptCancellation?.IsCancellationRequested == true)
                    _activeClients[clientTask] = clientCancel;
                else
                    clientCancel.Cancel();
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _activeConnections);
        StatusChanged?.Invoke(this, EventArgs.Empty);

        var remoteEndpoint = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
        var clientIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? remoteEndpoint;

        try
        {
            client.NoDelay = true;
            using var networkStream = client.GetStream();
            Stream ioStream = networkStream;
            X509Certificate2? cert;
            bool useHttps;
            lock (_stateLock)
            {
                useHttps = _options.UseHttps;
                cert = _serverCertificate;
            }

            SslStream? sslStream = null;
            if (useHttps && cert is not null)
            {
                sslStream = new SslStream(networkStream, leaveInnerStreamOpen: false);
                using var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                handshakeTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    await sslStream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = cert,
                        ClientCertificateRequired = false,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                    }, handshakeTimeout.Token);
                    ioStream = sslStream;
                }
                catch (Exception ex) when (ex is IOException or AuthenticationException or OperationCanceledException)
                {
                    SetLastError($"HTTPS 握手失败 ({remoteEndpoint}): {ex.Message}");
                    await sslStream.DisposeAsync();
                    return;
                }
            }

            try
            {
                var reader = new HttpWireStreamReader(ioStream);
                for (var count = 0; count < MaxRequestsPerConnection && !cancellationToken.IsCancellationRequested; count++)
                {
                    using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    idleCts.CancelAfter(count == 0 ? RequestReadTimeoutMs : IdleKeepAliveTimeoutMs);

                    ParsedHttpMockRequest? request;
                    try
                    {
                        request = await HttpMockWireCodec.ReadRequestAsync(reader, count == 0, idleCts.Token);
                    }
                    catch (HttpMockProtocolException protoEx)
                    {
                        var wireBytes = reader.GetRawWireBytes(out var rawTruncated);
                        await RecordAndWriteProtocolErrorAsync(ioStream, clientIp, remoteEndpoint, useHttps, wireBytes, rawTruncated, protoEx, cancellationToken);
                        break;
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (IOException)
                    {
                        break;
                    }

                    if (request is null) break;
                    Interlocked.Add(ref _totalBytesReceived, request.RawWireBytes.Length);
                    var keepOpen = await DispatchRequestAsync(ioStream, request, clientIp, remoteEndpoint, useHttps, cancellationToken);
                    if (!keepOpen || !request.KeepAlive) break;
                }
            }
            finally
            {
                if (sslStream is not null) await sslStream.DisposeAsync();
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
        }
        finally
        {
            client.Dispose();
            Interlocked.Decrement(ref _activeConnections);
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task RecordAndWriteProtocolErrorAsync(
        Stream stream,
        string clientIp,
        string remoteEndpoint,
        bool useHttps,
        byte[] rawWireBytes,
        bool rawTruncated,
        HttpMockProtocolException error,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _totalRequests);
        Interlocked.Add(ref _totalBytesReceived, rawWireBytes.Length);
        var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { error = error.Message, status = error.StatusCode }, JsonOptions));
        var headers = new List<HttpMockHeader>
        {
            new("Content-Type", "application/json; charset=utf-8"),
            new("Connection", "close")
        };
        try
        {
            await WriteResponseAsync(stream, error.StatusCode, headers, payload, writeBody: true, cancellationToken);
        }
        catch { }

        var record = new HttpMockRequestRecord
        {
            Sequence = Interlocked.Increment(ref _sequence),
            RequestId = Guid.NewGuid(),
            Timestamp = DateTimeOffset.Now,
            ClientEndpoint = remoteEndpoint,
            Scheme = useHttps ? "https" : "http",
            Method = "INVALID",
            RawTarget = clientIp,
            Path = "/",
            Protocol = "HTTP/1.1",
            RawWireBytes = rawWireBytes,
            RawWireTruncated = rawTruncated,
            IsMalformed = true,
            ParseError = error.Message,
            MatchedRuleName = "协议错误",
            EffectiveMode = HttpMockResponseMode.Template,
            ResponseStatusCode = error.StatusCode,
            ResponseHeaders = headers,
            ResponsePreview = Encoding.UTF8.GetString(payload),
            DurationMs = 0
        };
        AddRecord(record);
    }

    private async Task<bool> DispatchRequestAsync(
        Stream stream,
        ParsedHttpMockRequest request,
        string clientIp,
        string remoteEndpoint,
        bool useHttps,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var now = DateTimeOffset.Now;
        var requestId = Guid.NewGuid();
        Interlocked.Increment(ref _totalRequests);

        var options = SnapshotOptions();
        HttpMockRouteRule? matchedRule = null;
        var routeParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var relativeTail = string.Empty;

        foreach (var rule in options.Rules)
        {
            var (matched, capturedParams, tail) = HttpMockWireCodec.MatchRule(rule, request);
            if (!matched) continue;
            matchedRule = rule;
            routeParams = capturedParams;
            relativeTail = tail;
            break;
        }

        // Default CORS preflight if enabled and no explicit OPTIONS route caught it
        if (matchedRule is null && options.EnableCors && string.Equals(request.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
        {
            var corsHeaders = BuildResponseHeaders("text/plain; charset=utf-8", string.Empty, true, request.KeepAlive, isCorsPreflight: true);
            await WriteResponseAsync(stream, 204, corsHeaders, [], writeBody: false, cancellationToken);
            sw.Stop();
            AddRecord(CreateRecord(requestId, now, remoteEndpoint, useHttps, request, string.Empty, "CORS 预检",
                HttpMockResponseMode.Template, 204, corsHeaders, string.Empty, sw.ElapsedMilliseconds, false));
            return request.KeepAlive;
        }

        var ruleId = matchedRule?.Id ?? string.Empty;
        var ruleName = matchedRule?.Name ?? "默认兜底";
        var effectiveMode = matchedRule?.Mode ?? (options.Fallback.EchoRequest ? HttpMockResponseMode.Echo : HttpMockResponseMode.Template);

        if (effectiveMode == HttpMockResponseMode.ManualIntercept)
        {
            return await HandleManualInterceptAsync(
                stream, requestId, now, remoteEndpoint, clientIp, useHttps, request,
                matchedRule!, options, routeParams, sw, cancellationToken);
        }

        var delayMs = matchedRule?.DelayMs ?? options.Fallback.DelayMs;
        if (delayMs > 0)
            await Task.Delay(Math.Clamp(delayMs, 0, 60_000), cancellationToken);

        if (effectiveMode == HttpMockResponseMode.Fault && matchedRule is not null)
        {
            if (matchedRule.FaultAction == HttpMockFaultAction.CloseConnectionImmediately)
            {
                sw.Stop();
                AddRecord(CreateRecord(requestId, now, remoteEndpoint, useHttps, request, ruleId, ruleName,
                    effectiveMode, 0, [], "[故障注入：直接断开 TCP 连接]", sw.ElapsedMilliseconds, false));
                return false;
            }
            if (matchedRule.FaultAction == HttpMockFaultAction.SendPartialHeadersAndDrop)
            {
                var partial = "HTTP/1.1 200 OK\r\nContent-Type: applic"u8.ToArray();
                await stream.WriteAsync(partial, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                Interlocked.Add(ref _totalBytesSent, partial.Length);
                sw.Stop();
                AddRecord(CreateRecord(requestId, now, remoteEndpoint, useHttps, request, ruleId, ruleName,
                    effectiveMode, 0, [], "[故障注入：发送残缺响应头后断开]", sw.ElapsedMilliseconds, false));
                return false;
            }
        }

        if (effectiveMode == HttpMockResponseMode.FileOrDirectory && matchedRule is not null)
        {
            return await HandleFileResponseAsync(
                stream, requestId, now, remoteEndpoint, useHttps, request,
                matchedRule, options, relativeTail, sw, cancellationToken);
        }

        if (effectiveMode == HttpMockResponseMode.Echo)
        {
            var statusCode = matchedRule?.StatusCode ?? options.Fallback.StatusCode;
            var body = BuildEchoJson(request, clientIp, ruleName);
            var payload = Encoding.UTF8.GetBytes(body);
            var headers = BuildResponseHeaders("application/json; charset=utf-8", matchedRule?.CustomHeaders ?? options.Fallback.CustomHeaders, options.EnableCors, request.KeepAlive);
            await WriteResponseAsync(stream, statusCode, headers, payload, !string.Equals(request.Method, "HEAD", StringComparison.OrdinalIgnoreCase), cancellationToken);
            sw.Stop();
            AddRecord(CreateRecord(requestId, now, remoteEndpoint, useHttps, request, ruleId, ruleName,
                HttpMockResponseMode.Echo, statusCode, headers, TruncatePreview(body), sw.ElapsedMilliseconds, false));
            return request.KeepAlive;
        }

        // Standard Template or delayed Fault status code
        {
            var statusCode = matchedRule?.StatusCode ?? options.Fallback.StatusCode;
            var contentType = matchedRule?.ContentType ?? options.Fallback.ContentType;
            var customHeaders = matchedRule?.CustomHeaders ?? options.Fallback.CustomHeaders;
            var template = matchedRule?.ResponseBody ?? options.Fallback.ResponseBody;
            var rendered = HttpMockWireCodec.RenderTemplate(template, request, clientIp, routeParams, now);
            var payload = Encoding.UTF8.GetBytes(rendered);
            var headers = BuildResponseHeaders(contentType, customHeaders, options.EnableCors, request.KeepAlive);
            var writeBody = statusCode is not (204 or 304) && !string.Equals(request.Method, "HEAD", StringComparison.OrdinalIgnoreCase);
            await WriteResponseAsync(stream, statusCode, headers, payload, writeBody, cancellationToken);
            sw.Stop();
            AddRecord(CreateRecord(requestId, now, remoteEndpoint, useHttps, request, ruleId, ruleName,
                effectiveMode, statusCode, headers, TruncatePreview(rendered), sw.ElapsedMilliseconds, false));
            return request.KeepAlive;
        }
    }

    private async Task<bool> HandleManualInterceptAsync(
        Stream stream,
        Guid requestId,
        DateTimeOffset now,
        string remoteEndpoint,
        string clientIp,
        bool useHttps,
        ParsedHttpMockRequest request,
        HttpMockRouteRule rule,
        HttpMockServerOptions options,
        Dictionary<string, string> routeParams,
        Stopwatch sw,
        CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<HttpMockManualReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = new PendingManualReplyState(tcs);
        lock (_stateLock) _pendingReplies[requestId] = state;

        var pendingRecord = CreateRecord(
            requestId, now, remoteEndpoint, useHttps, request,
            rule.Id, rule.Name, HttpMockResponseMode.ManualIntercept,
            0, [], "[等待手动点击发送响应…]", 0, isPending: true);
        AddRecord(pendingRecord);

        HttpMockManualReply reply;
        try
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            waitCts.CancelAfter(Math.Clamp(options.ManualInterceptTimeoutMs, 1000, 300_000));
            reply = await tcs.Task.WaitAsync(waitCts.Token);
        }
        catch (OperationCanceledException)
        {
            lock (_stateLock) _pendingReplies.Remove(requestId);
            if (cancellationToken.IsCancellationRequested)
            {
                sw.Stop();
                UpdateRecord(pendingRecord with
                {
                    IsPendingManualReply = false,
                    ResponseStatusCode = 503,
                    ResponsePreview = "[服务端已停止，拦截取消]",
                    DurationMs = sw.ElapsedMilliseconds
                });
                return false;
            }
            var fallbackText = HttpMockWireCodec.RenderTemplate(rule.ResponseBody, request, clientIp, routeParams, now);
            reply = new HttpMockManualReply(rule.StatusCode, rule.ContentType, rule.CustomHeaders, fallbackText);
        }

        if (reply.FaultAction == HttpMockFaultAction.CloseConnectionImmediately)
        {
            sw.Stop();
            UpdateRecord(pendingRecord with
            {
                IsPendingManualReply = false,
                ResponseStatusCode = 0,
                ResponsePreview = "[手动断开连接]",
                DurationMs = sw.ElapsedMilliseconds
            });
            return false;
        }

        var rendered = HttpMockWireCodec.RenderTemplate(reply.Body, request, clientIp, routeParams, DateTimeOffset.Now);
        var payload = Encoding.UTF8.GetBytes(rendered);
        var headers = BuildResponseHeaders(reply.ContentType, reply.CustomHeaders, options.EnableCors, request.KeepAlive);
        var writeBody = reply.StatusCode is not (204 or 304) && !string.Equals(request.Method, "HEAD", StringComparison.OrdinalIgnoreCase);
        await WriteResponseAsync(stream, reply.StatusCode, headers, payload, writeBody, cancellationToken);
        sw.Stop();

        UpdateRecord(pendingRecord with
        {
            IsPendingManualReply = false,
            ResponseStatusCode = reply.StatusCode,
            ResponseHeaders = headers,
            ResponsePreview = TruncatePreview(rendered),
            DurationMs = sw.ElapsedMilliseconds
        });
        return request.KeepAlive;
    }

    private async Task<bool> HandleFileResponseAsync(
        Stream stream,
        Guid requestId,
        DateTimeOffset now,
        string remoteEndpoint,
        bool useHttps,
        ParsedHttpMockRequest request,
        HttpMockRouteRule rule,
        HttpMockServerOptions options,
        string relativeTail,
        Stopwatch sw,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(request.Method, "HEAD", StringComparison.OrdinalIgnoreCase))
        {
            var methodHeaders = BuildResponseHeaders("text/plain; charset=utf-8", rule.CustomHeaders, options.EnableCors, request.KeepAlive);
            var errBytes = "仅支持 GET 或 HEAD 请求读取文件。"u8.ToArray();
            await WriteResponseAsync(stream, 405, methodHeaders, errBytes, true, cancellationToken);
            sw.Stop();
            AddRecord(CreateRecord(requestId, now, remoteEndpoint, useHttps, request, rule.Id, rule.Name,
                HttpMockResponseMode.FileOrDirectory, 405, methodHeaders, "Method Not Allowed", sw.ElapsedMilliseconds, false));
            return request.KeepAlive;
        }

        var targetPath = ResolveTargetFile(rule.FileOrDirectoryPath, request.Path, relativeTail);
        if (targetPath is null || !File.Exists(targetPath))
        {
            var notFoundHeaders = BuildResponseHeaders("application/json; charset=utf-8", rule.CustomHeaders, options.EnableCors, request.KeepAlive);
            var msg = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { error = "未找到目标文件", path = request.Path }, JsonOptions));
            await WriteResponseAsync(stream, 404, notFoundHeaders, msg, !string.Equals(request.Method, "HEAD", StringComparison.OrdinalIgnoreCase), cancellationToken);
            sw.Stop();
            AddRecord(CreateRecord(requestId, now, remoteEndpoint, useHttps, request, rule.Id, rule.Name,
                HttpMockResponseMode.FileOrDirectory, 404, notFoundHeaders, "404 File Not Found", sw.ElapsedMilliseconds, false));
            return request.KeepAlive;
        }

        await using var file = new FileStream(targetPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, useAsync: true);
        var totalLength = file.Length;
        var rangeHeader = HttpMockWireCodec.FindHeaderValue(request.Headers, "Range");
        var (hasRange, rangeValid, rangeStart, rangeEnd) = HttpMockWireCodec.TryParseSingleByteRange(rangeHeader, totalLength);
        var mimeType = string.IsNullOrWhiteSpace(rule.ContentType) || rule.ContentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)
            ? HttpMockWireCodec.GuessMimeType(targetPath)
            : rule.ContentType;

        if (hasRange && !rangeValid)
        {
            var badRangeHeaders = BuildResponseHeaders("text/plain; charset=utf-8", rule.CustomHeaders, options.EnableCors, request.KeepAlive);
            badRangeHeaders.Add(new HttpMockHeader("Content-Range", $"bytes */{totalLength}"));
            await WriteResponseAsync(stream, 416, badRangeHeaders, [], false, cancellationToken);
            sw.Stop();
            AddRecord(CreateRecord(requestId, now, remoteEndpoint, useHttps, request, rule.Id, rule.Name,
                HttpMockResponseMode.FileOrDirectory, 416, badRangeHeaders, $"Range Not Satisfiable (size={totalLength})", sw.ElapsedMilliseconds, false));
            return request.KeepAlive;
        }

        var statusCode = hasRange ? 206 : 200;
        var contentLength = hasRange ? (rangeEnd - rangeStart + 1) : totalLength;
        var responseHeaders = BuildResponseHeaders(mimeType, rule.CustomHeaders, options.EnableCors, request.KeepAlive);
        responseHeaders.Add(new HttpMockHeader("Accept-Ranges", "bytes"));
        if (hasRange)
            responseHeaders.Add(new HttpMockHeader("Content-Range", $"bytes {rangeStart}-{rangeEnd}/{totalLength}"));

        var isHead = string.Equals(request.Method, "HEAD", StringComparison.OrdinalIgnoreCase);
        await WriteHeaderBlockAsync(stream, statusCode, responseHeaders, contentLength, cancellationToken);
        if (!isHead && contentLength > 0)
        {
            file.Position = hasRange ? rangeStart : 0;
            await CopyRangeAsync(file, stream, contentLength, cancellationToken);
        }
        await stream.FlushAsync(cancellationToken);

        sw.Stop();
        var fileLabel = Path.GetFileName(targetPath);
        var preview = hasRange
            ? $"[文件 {fileLabel}] Range bytes {rangeStart}-{rangeEnd}/{totalLength} ({contentLength} B)"
            : $"[文件 {fileLabel}] 完整发送 {totalLength} B ({mimeType})";
        AddRecord(CreateRecord(requestId, now, remoteEndpoint, useHttps, request, rule.Id, rule.Name,
            HttpMockResponseMode.FileOrDirectory, statusCode, responseHeaders, preview, sw.ElapsedMilliseconds, false));
        return request.KeepAlive;
    }

    private static string? ResolveTargetFile(string configuredPath, string requestPath, string relativeTail)
    {
        if (string.IsNullOrWhiteSpace(configuredPath)) return null;
        var fullConfigured = Path.GetFullPath(configuredPath.Trim());
        if (File.Exists(fullConfigured)) return fullConfigured;
        if (!Directory.Exists(fullConfigured)) return null;

        var candidateRelative = !string.IsNullOrEmpty(relativeTail) ? relativeTail : requestPath.TrimStart('/');
        if (string.IsNullOrEmpty(candidateRelative)) candidateRelative = "index.html";
        var safeSegments = candidateRelative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (safeSegments.Any(seg => seg is "." or ".." || seg.Contains(':'))) return null;

        var combined = Path.GetFullPath(Path.Combine([fullConfigured, .. safeSegments]));
        var rootPrefix = fullConfigured.EndsWith(Path.DirectorySeparatorChar)
            ? fullConfigured
            : fullConfigured + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) return null;
        return combined;
    }

    private async Task CopyRangeAsync(FileStream source, Stream destination, long bytesToSend, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        var remaining = bytesToSend;
        while (remaining > 0)
        {
            var chunk = (int)Math.Min(buffer.Length, remaining);
            var read = await source.ReadAsync(buffer.AsMemory(0, chunk), cancellationToken);
            if (read == 0) break;
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            Interlocked.Add(ref _totalBytesSent, read);
            remaining -= read;
        }
    }

    private async Task WriteResponseAsync(
        Stream stream,
        int statusCode,
        List<HttpMockHeader> headers,
        byte[] body,
        bool writeBody,
        CancellationToken cancellationToken)
    {
        var contentLength = statusCode is 204 or 304 ? 0 : body.Length;
        await WriteHeaderBlockAsync(stream, statusCode, headers, contentLength, cancellationToken);
        if (writeBody && body.Length > 0)
        {
            await stream.WriteAsync(body, cancellationToken);
            Interlocked.Add(ref _totalBytesSent, body.Length);
        }
        await stream.FlushAsync(cancellationToken);
    }

    private async Task WriteHeaderBlockAsync(
        Stream stream,
        int statusCode,
        List<HttpMockHeader> headers,
        long contentLength,
        CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {statusCode} {HttpMockWireCodec.ReasonPhrase(statusCode)}\r\n");
        var hasContentLength = false;
        foreach (var h in headers)
        {
            if (string.Equals(h.Name, "Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                hasContentLength = true;
                sb.Append($"Content-Length: {contentLength}\r\n");
            }
            else
            {
                sb.Append($"{h.Name}: {h.Value}\r\n");
            }
        }
        if (!hasContentLength && statusCode is not (204 or 304))
            sb.Append($"Content-Length: {contentLength}\r\n");
        sb.Append("\r\n");
        var headerBytes = Encoding.UTF8.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, cancellationToken);
        Interlocked.Add(ref _totalBytesSent, headerBytes.Length);
    }

    private static List<HttpMockHeader> BuildResponseHeaders(
        string contentType,
        string customHeadersRaw,
        bool enableCors,
        bool keepAlive,
        bool isCorsPreflight = false)
    {
        var headers = new List<HttpMockHeader>();
        if (!string.IsNullOrWhiteSpace(contentType) && !isCorsPreflight)
            headers.Add(new HttpMockHeader("Content-Type", contentType.Trim()));
        headers.Add(new HttpMockHeader("Connection", keepAlive ? "keep-alive" : "close"));
        if (enableCors)
        {
            headers.Add(new HttpMockHeader("Access-Control-Allow-Origin", "*"));
            if (isCorsPreflight)
            {
                headers.Add(new HttpMockHeader("Access-Control-Allow-Methods", "GET, POST, PUT, DELETE, PATCH, OPTIONS, HEAD"));
                headers.Add(new HttpMockHeader("Access-Control-Allow-Headers", "*"));
                headers.Add(new HttpMockHeader("Access-Control-Max-Age", "600"));
            }
        }
        foreach (var custom in HttpMockWireCodec.ParseCustomHeaders(customHeadersRaw))
        {
            headers.RemoveAll(h => string.Equals(h.Name, custom.Name, StringComparison.OrdinalIgnoreCase));
            headers.Add(custom);
        }
        return headers;
    }

    private static string BuildEchoJson(ParsedHttpMockRequest request, string clientIp, string matchedRuleName)
    {
        string? bodyText = null;
        string? bodyBase64 = null;
        if (request.BodyBytes.Length > 0)
        {
            var text = Encoding.UTF8.GetString(request.BodyBytes);
            if (!text.Contains('\0')) bodyText = text;
            else bodyBase64 = Convert.ToBase64String(request.BodyBytes);
        }
        return JsonSerializer.Serialize(new
        {
            matchedRule = matchedRuleName,
            clientIp,
            method = request.Method,
            path = request.Path,
            rawTarget = request.RawTarget,
            protocol = request.Protocol,
            query = request.QueryParameters.ToDictionary(q => q.Name, q => q.Value),
            headers = request.Headers.GroupBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count() == 1 ? (object)g.First().Value : g.Select(x => x.Value).ToArray()),
            body = bodyText,
            bodyBase64,
            bodyLength = request.BodyBytes.Length,
            multipartParts = request.MultipartParts.Select(p => new { p.Name, p.FileName, p.ContentType, size = p.Data.Length })
        }, JsonOptions);
    }

    private HttpMockRequestRecord CreateRecord(
        Guid requestId,
        DateTimeOffset timestamp,
        string clientEndpoint,
        bool useHttps,
        ParsedHttpMockRequest request,
        string matchedRuleId,
        string matchedRuleName,
        HttpMockResponseMode mode,
        int statusCode,
        IReadOnlyList<HttpMockHeader> responseHeaders,
        string responsePreview,
        long durationMs,
        bool isPending) => new()
        {
            Sequence = Interlocked.Increment(ref _sequence),
            RequestId = requestId,
            Timestamp = timestamp,
            ClientEndpoint = clientEndpoint,
            Scheme = useHttps ? "https" : "http",
            Method = request.Method,
            RawTarget = request.RawTarget,
            Path = request.Path,
            QueryString = request.QueryString,
            Protocol = request.Protocol,
            QueryParameters = request.QueryParameters,
            Headers = request.Headers,
            BodyBytes = request.BodyBytes,
            BodyTruncated = request.BodyTruncated,
            RawWireBytes = request.RawWireBytes,
            RawWireTruncated = request.RawWireTruncated,
            IsMalformed = false,
            ParseError = string.Empty,
            MatchedRuleId = matchedRuleId,
            MatchedRuleName = matchedRuleName,
            EffectiveMode = mode,
            ResponseStatusCode = statusCode,
            ResponseHeaders = responseHeaders,
            ResponsePreview = responsePreview,
            DurationMs = durationMs,
            IsPendingManualReply = isPending,
            MultipartParts = request.MultipartParts
        };

    private void AddRecord(HttpMockRequestRecord record)
    {
        lock (_stateLock)
        {
            _records.Insert(0, record);
            _totalRetainedBytes += record.BodyBytes.Length + record.RawWireBytes.Length;
            TrimRecordsLocked();
        }
        RequestRecorded?.Invoke(this, record);
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateRecord(HttpMockRequestRecord updated)
    {
        lock (_stateLock)
        {
            var idx = _records.FindIndex(r => r.RequestId == updated.RequestId);
            if (idx >= 0) _records[idx] = updated;
        }
        RequestUpdated?.Invoke(this, updated);
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private void TrimRecordsLocked()
    {
        while (_records.Count > MaxRetainedRequests || (_totalRetainedBytes > MaxRetainedPayloadBytes && _records.Count > 1))
        {
            var victimIndex = -1;
            for (var i = _records.Count - 1; i >= 0; i--)
            {
                if (!_records[i].IsPendingManualReply)
                {
                    victimIndex = i;
                    break;
                }
            }
            if (victimIndex < 0) break;
            var victim = _records[victimIndex];
            _totalRetainedBytes -= victim.BodyBytes.Length + victim.RawWireBytes.Length;
            _records.RemoveAt(victimIndex);
        }
    }

    private void SetLastError(string message)
    {
        lock (_stateLock) _lastError = message;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private static (X509Certificate2 Certificate, string Summary) LoadOrCreateCertificate(HttpMockServerOptions options, IPAddress bindAddress)
    {
        if (options.CertificateMode == HttpMockCertificateMode.PfxFile)
        {
            if (string.IsNullOrWhiteSpace(options.PfxPath) || !File.Exists(options.PfxPath))
                throw new FileNotFoundException("请选择有效的 HTTPS PFX/PKCS#12 证书文件。", options.PfxPath);
            var raw = File.ReadAllBytes(options.PfxPath);
            var cert = new X509Certificate2(raw, options.PfxPassword, X509KeyStorageFlags.Exportable);
            if (!cert.HasPrivateKey)
            {
                cert.Dispose();
                throw new CryptographicException("所选 PFX 证书不包含私钥，无法用作 HTTPS 服务端证书。");
            }
            return (cert, $"PFX 证书 · SHA-256 {cert.GetCertHashString(HashAlgorithmName.SHA256)[..16]}...");
        }

        var sans = new List<string> { "localhost", "127.0.0.1", "::1" };
        if (bindAddress.Equals(IPAddress.Any) || bindAddress.Equals(IPAddress.IPv6Any))
        {
            sans.AddRange(EnumerateLocalAddresses().Select(a => a.ToString()));
        }
        else if (!IPAddress.IsLoopback(bindAddress))
        {
            sans.Add(bindAddress.ToString());
        }
        var ephemeralPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var artifact = CertificateCryptoService.CreateSelfSigned(
            CertificateKeyAlgorithm.Rsa2048,
            "CN=EmbedDesk HTTP Mock Server",
            sans.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            validDays: 365,
            certificateAuthority: false,
            serverAuthentication: true,
            clientAuthentication: false,
            pfxPassword: ephemeralPassword);
        var loaded = new X509Certificate2(artifact.Pkcs12!, ephemeralPassword, X509KeyStorageFlags.Exportable);
        return (loaded, $"自动自签证书 (RSA2048) · SHA-256 {loaded.GetCertHashString(HashAlgorithmName.SHA256)[..16]}...");
    }

    private static IPAddress ParseBindAddress(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Trim() == "0.0.0.0") return IPAddress.Any;
        if (raw.Trim() == "::") return IPAddress.IPv6Any;
        if (!IPAddress.TryParse(raw.Trim(), out var parsed))
            throw new FormatException($"无效的监听 IP 地址：{raw}");
        return parsed;
    }

    private static IPAddress ParseBindAddressOrDefault(string raw) =>
        IPAddress.TryParse(raw?.Trim(), out var parsed) ? parsed : IPAddress.Any;

    private static IReadOnlyList<string> BuildAccessibleUrls(string scheme, IPAddress bindAddress, int port)
    {
        if (!bindAddress.Equals(IPAddress.Any) && !bindAddress.Equals(IPAddress.IPv6Any))
            return [$"{scheme}://{FormatHostPort(bindAddress, port)}"];

        var urls = new List<string>();
        foreach (var ip in EnumerateLocalAddresses())
        {
            if (bindAddress.Equals(IPAddress.Any) && ip.AddressFamily != AddressFamily.InterNetwork) continue;
            urls.Add($"{scheme}://{FormatHostPort(ip, port)}");
        }
        var loopback = bindAddress.Equals(IPAddress.IPv6Any) ? "[::1]" : "127.0.0.1";
        urls.Add($"{scheme}://{loopback}:{port}");
        return urls.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IEnumerable<IPAddress> EnumerateLocalAddresses()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); }
            catch (NetworkInformationException) { continue; }
            foreach (var unicast in props.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6
                    && !unicast.Address.IsIPv6LinkLocal
                    && !IPAddress.IsLoopback(unicast.Address))
                    yield return unicast.Address;
            }
        }
    }

    private static string FormatHostPort(IPAddress address, int port) =>
        address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]:{port}" : $"{address}:{port}";

    private static string TruncatePreview(string text) =>
        text.Length <= 4096 ? text : text[..4096] + $"…(共 {text.Length} 字符)";

    private static HttpMockServerOptions CloneOptions(HttpMockServerOptions source) =>
        source with
        {
            Fallback = source.Fallback with { },
            Rules = [.. source.Rules.Select(r => r with { })]
        };
}
