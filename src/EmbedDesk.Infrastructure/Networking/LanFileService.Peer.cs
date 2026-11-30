using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EmbedDesk.Infrastructure.Networking;

public sealed partial class LanFileService
{
    private const int MaximumPeerPrepareBytes = 2 * 1024 * 1024;
    private const int MaximumPeerTextLength = 512 * 1024;

    private sealed class PeerReceiveSession
    {
        public required string SessionId { get; init; }
        public required string TransferToken { get; init; }
        public required string SaveDirectory { get; init; }
        public required ConcurrentDictionary<string, PeerFileTarget> Files { get; init; }
        public long LastTouchedTick { get; set; } = Environment.TickCount64;
    }

    private sealed record PeerFileTarget(string FileId, string FileName, string TargetPath, long Length);

    private readonly ConcurrentDictionary<string, PeerReceiveSession> _peerSessions = new(StringComparer.Ordinal);
    private string _defaultSaveDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    private string _peerPin = string.Empty;

    public bool QuickSave { get; set; }
    public string DefaultSaveDirectory
    {
        get => _defaultSaveDirectory;
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            _defaultSaveDirectory = Path.GetFullPath(value.Trim());
        }
    }
    public string PeerPin
    {
        get => _peerPin;
        set => _peerPin = (value ?? string.Empty).Trim();
    }

    public Func<LanIncomingOffer, CancellationToken, Task<LanIncomingDecision>>? IncomingOfferHandler { get; set; }
    public event EventHandler<LanPeerReceiveProgress>? PeerReceiveProgress;

    public async Task StartPeerAsync(string? name = null, string? saveDirectory = null, bool quickSave = false,
        string? pin = null, int port = 0, CancellationToken token = default)
    {
        var alias = string.IsNullOrWhiteSpace(name) ? Environment.MachineName : name.Trim();
        if (alias.Length is < 1 or > 64 || alias.Any(char.IsControl))
            throw new ArgumentException("设备别名长度须为 1–64 且不能包含控制字符。");
        if (port != 0 && port is < 1024 or > 65535)
            throw new ArgumentException("端口须为 1024–65535，或 0 自动分配。");
        if (!string.IsNullOrWhiteSpace(saveDirectory))
            DefaultSaveDirectory = saveDirectory;
        QuickSave = quickSave;
        PeerPin = pin ?? string.Empty;

        await _lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            _name = alias;
            _peerEnabled = true;
            if (_listener is not null && (port == 0 || port == Port))
            {
                if (_discovery is null) TryStartDiscovery();
                return;
            }
            var previousRoot = _root;
            var previousCode = AccessCode;
            await StopCoreAsync().ConfigureAwait(false);
            _name = alias;
            _peerEnabled = true;
            _root = previousRoot;
            AccessCode = previousCode;
            await StartListenerCoreAsync(port).ConfigureAwait(false);
        }
        finally { _lifecycle.Release(); }
    }

    public async Task StopShareRootAsync(CancellationToken token = default)
    {
        await _lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            _root = string.Empty;
            AccessCode = string.Empty;
        }
        finally { _lifecycle.Release(); }
    }

    public async Task UpdatePeerAliasAsync(string alias, CancellationToken token = default)
    {
        alias = alias.Trim();
        if (alias.Length is < 1 or > 64 || alias.Any(char.IsControl))
            throw new ArgumentException("设备别名长度须为 1–64 且不能包含控制字符。");
        await _lifecycle.WaitAsync(token).ConfigureAwait(false);
        try { _name = alias; }
        finally { _lifecycle.Release(); }
    }

    private void ClearPeerSessions() => _peerSessions.Clear();

    private async Task HandlePeerRouteAsync(Stream stream, FileRequest request, IPEndPoint remote, CancellationToken token)
    {
        if (!_peerEnabled)
        {
            await RespondAsync(stream, 404, [], token).ConfigureAwait(false);
            return;
        }
        switch (request.Method, request.Url.AbsolutePath)
        {
            case ("POST", "/api/peer/prepare-send"):
                await HandlePeerPrepareAsync(stream, request, remote, token).ConfigureAwait(false);
                break;
            case ("POST", "/api/peer/upload-v2-state"):
            case ("PUT", "/api/peer/upload-v2-chunk"):
            case ("POST", "/api/peer/upload-v2-commit"):
                await HandlePeerUploadAsync(stream, request, token).ConfigureAwait(false);
                break;
            case ("POST", "/api/peer/cancel"):
                var cancelBody = await ReadBodyAsync(stream, request, 4096, token).ConfigureAwait(false);
                var cancelDoc = JsonDocument.Parse(cancelBody);
                if (cancelDoc.RootElement.TryGetProperty("sessionId", out var sidProp) && sidProp.GetString() is { } sid
                    && cancelDoc.RootElement.TryGetProperty("transferToken", out var tokProp) && tokProp.GetString() is { } tok
                    && _peerSessions.TryGetValue(sid, out var existing)
                    && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(tok), Encoding.UTF8.GetBytes(existing.TransferToken)))
                {
                    _peerSessions.TryRemove(sid, out _);
                }
                await RespondAsync(stream, 204, [], token).ConfigureAwait(false);
                break;
            default:
                await RespondAsync(stream, 404, [], token).ConfigureAwait(false);
                break;
        }
    }

    private async Task HandlePeerPrepareAsync(Stream stream, FileRequest request, IPEndPoint remote, CancellationToken token)
    {
        PruneExpiredPeerSessions();
        var body = await ReadBodyAsync(stream, request, MaximumPeerPrepareBytes, token).ConfigureAwait(false);
        var payload = JsonSerializer.Deserialize<LanPeerPrepareRequest>(body)
            ?? throw new InvalidDataException("发送请求内容无效。");
        if (string.IsNullOrWhiteSpace(payload.SenderName) || payload.SenderName.Length > 64 || payload.SenderName.Any(char.IsControl))
            throw new InvalidDataException("发送方设备名称无效。");
        if (!string.IsNullOrEmpty(_peerPin))
        {
            var suppliedPin = payload.Pin ?? string.Empty;
            if (suppliedPin.Length != _peerPin.Length
                || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(suppliedPin), Encoding.UTF8.GetBytes(_peerPin)))
            {
                await RespondJsonAsync(stream, 401, new LanPeerPrepareResponse(false, "", "", [], "PIN 码不正确。"), token).ConfigureAwait(false);
                return;
            }
        }

        var kind = payload.Kind?.Trim().ToLowerInvariant() switch
        {
            "files" => LanPeerContentKind.Files,
            "text" => LanPeerContentKind.Text,
            "share-invite" => LanPeerContentKind.ShareInvite,
            _ => throw new InvalidDataException("不支持的内容类型。")
        };

        var files = Array.Empty<LanPeerFileOffer>();
        if (kind == LanPeerContentKind.Files)
        {
            if (payload.Files is not { Length: > 0 and <= 5000 })
                throw new InvalidDataException("待接收文件列表不能为空且最多 5,000 项。");
            foreach (var file in payload.Files)
            {
                if (file is null || string.IsNullOrWhiteSpace(file.Id) || file.Id.Length > 64 || file.Length < 0)
                    throw new InvalidDataException("文件清单包含无效项目。");
                NormalizePeerRelativePath(file.RelativePath);
            }
            files = payload.Files;
        }
        else if (kind == LanPeerContentKind.Text)
        {
            if (string.IsNullOrEmpty(payload.Text) || payload.Text.Length > MaximumPeerTextLength)
                throw new InvalidDataException("文本内容为空或超过长度上限。");
        }
        else if (kind == LanPeerContentKind.ShareInvite)
        {
            if (payload.ShareInvite is null || string.IsNullOrWhiteSpace(payload.ShareInvite.AccessCode)
                || payload.ShareInvite.Addresses is not { Length: > 0 and <= 32 })
                throw new InvalidDataException("共享目录邀请参数无效。");
            foreach (var addr in payload.ShareInvite.Addresses)
                await ValidateAddressAsync(addr, token).ConfigureAwait(false);
        }

        var senderIp = remote.Address.IsIPv4MappedToIPv6 ? remote.Address.MapToIPv4().ToString() : remote.Address.ToString();
        var offer = new LanIncomingOffer
        {
            OfferId = Guid.NewGuid().ToString("N"),
            SenderId = payload.SenderId ?? string.Empty,
            SenderName = payload.SenderName.Trim(),
            SenderPlatform = string.IsNullOrWhiteSpace(payload.SenderPlatform) ? "Windows" : payload.SenderPlatform.Trim(),
            SenderAddress = senderIp,
            SenderPort = payload.SenderPort,
            Kind = kind,
            Files = files,
            Text = payload.Text,
            ShareInvite = payload.ShareInvite
        };

        LanIncomingDecision decision;
        if (QuickSave && kind != LanPeerContentKind.ShareInvite && IncomingOfferHandler is null)
        {
            decision = new LanIncomingDecision(true, DefaultSaveDirectory, files.Select(f => f.Id).ToArray());
        }
        else if (IncomingOfferHandler is not null)
        {
            using var offerTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            offerTimeout.CancelAfter(TimeSpan.FromSeconds(75));
            decision = await IncomingOfferHandler(offer, offerTimeout.Token).ConfigureAwait(false);
        }
        else
        {
            decision = new LanIncomingDecision(false, RejectReason: "接收端尚未准备好确认请求。");
        }

        if (!decision.Accepted)
        {
            await RespondJsonAsync(stream, 403,
                new LanPeerPrepareResponse(false, "", "", [], decision.RejectReason ?? "对方已拒绝接收。"), token).ConfigureAwait(false);
            return;
        }

        if (kind != LanPeerContentKind.Files)
        {
            await RespondJsonAsync(stream, 200,
                new LanPeerPrepareResponse(true, Guid.NewGuid().ToString("N"), "", []), token).ConfigureAwait(false);
            return;
        }

        var saveDir = Path.GetFullPath(string.IsNullOrWhiteSpace(decision.SaveDirectory) ? DefaultSaveDirectory : decision.SaveDirectory.Trim());
        Directory.CreateDirectory(saveDir);
        RejectLinks(saveDir);
        var selectedSet = decision.SelectedFileIds is { Count: > 0 }
            ? new HashSet<string>(decision.SelectedFileIds, StringComparer.Ordinal)
            : files.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var acceptedOffers = files.Where(f => selectedSet.Contains(f.Id)).ToArray();
        if (acceptedOffers.Length == 0)
        {
            await RespondJsonAsync(stream, 403,
                new LanPeerPrepareResponse(false, "", "", [], "未选择任何文件。"), token).ConfigureAwait(false);
            return;
        }

        var sessionId = Guid.NewGuid().ToString("N");
        var transferToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var map = new ConcurrentDictionary<string, PeerFileTarget>(StringComparer.Ordinal);
        var reservedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in acceptedOffers)
        {
            var rel = NormalizePeerRelativePath(item.RelativePath);
            var candidate = Path.GetFullPath(Path.Combine(saveDir, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!candidate.StartsWith(Path.TrimEndingDirectorySeparator(saveDir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("接收目标路径越界。");
            var parentDir = Path.GetDirectoryName(candidate)!;
            Directory.CreateDirectory(parentDir);
            RejectLinks(parentDir);
            var target = AllocateUniquePath(candidate, reservedPaths);
            map[item.Id] = new PeerFileTarget(item.Id, item.FileName, target, item.Length);
        }

        _peerSessions[sessionId] = new PeerReceiveSession
        {
            SessionId = sessionId,
            TransferToken = transferToken,
            SaveDirectory = saveDir,
            Files = map
        };
        await RespondJsonAsync(stream, 200,
            new LanPeerPrepareResponse(true, sessionId, transferToken, acceptedOffers.Select(f => f.Id).ToArray()), token).ConfigureAwait(false);
    }

    private async Task HandlePeerUploadAsync(Stream stream, FileRequest request, CancellationToken token)
    {
        var sessionId = request.Headers.GetValueOrDefault("X-EmbedDesk-Peer-Session", "");
        var suppliedToken = request.Headers.GetValueOrDefault("X-EmbedDesk-Peer-Token", "");
        var fileId = request.Headers.GetValueOrDefault("X-EmbedDesk-Peer-File", "");
        if (!_peerSessions.TryGetValue(sessionId, out var session)
            || suppliedToken.Length != session.TransferToken.Length
            || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(suppliedToken), Encoding.UTF8.GetBytes(session.TransferToken))
            || !session.Files.TryGetValue(fileId, out var target))
        {
            await RespondAsync(stream, 401, [], token).ConfigureAwait(false);
            return;
        }
        session.LastTouchedTick = Environment.TickCount64;
        await HandleParallelUploadCoreAsync(
            stream,
            request,
            target.TargetPath,
            overwrite: false,
            validateTarget: () => RejectLinks(target.TargetPath),
            onProgress: (received, total, completed) =>
            {
                PeerReceiveProgress?.Invoke(this, new LanPeerReceiveProgress(
                    session.SessionId,
                    target.FileId,
                    target.FileName,
                    target.TargetPath,
                    received,
                    total,
                    completed));
            },
            token: token).ConfigureAwait(false);
    }

    public async Task<LanPeerPrepareResponse> PreparePeerSendAsync(string address, LanPeerPrepareRequest request, CancellationToken token = default)
    {
        var uri = await ValidateAddressAsync(address, token).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(80));
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(uri, "api/peer/prepare-send"))
        {
            Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(request))
        };
        message.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        var bytes = await ReadBoundedResponseAsync(response, MaximumPeerPrepareBytes, timeout.Token).ConfigureAwait(false);
        if ((int)response.StatusCode is 401 or 403 && response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            try
            {
                var denied = JsonSerializer.Deserialize<LanPeerPrepareResponse>(bytes);
                if (denied is not null) return denied;
            }
            catch (JsonException) { }
        }
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(bytes.Length > 0 ? Encoding.UTF8.GetString(bytes) : $"HTTP {(int)response.StatusCode}", null, response.StatusCode);
        return JsonSerializer.Deserialize<LanPeerPrepareResponse>(bytes)
            ?? throw new InvalidDataException("接收端应答无效。");
    }

    public Task UploadPeerFileParallelAsync(string address, string sessionId, string transferToken, string fileId,
        string sourcePath, IProgress<long>? progress = null, CancellationToken token = default,
        IProgress<string>? status = null, int workers = 3)
        => UploadParallelCoreAsync(async (method, route, cancellation) =>
        {
            var uri = await ValidateAddressAsync(address, cancellation).ConfigureAwait(false);
            var message = new HttpRequestMessage(method, new Uri(uri, "api/peer/" + route));
            message.Headers.Add("X-EmbedDesk-Peer-Session", sessionId);
            message.Headers.Add("X-EmbedDesk-Peer-Token", transferToken);
            message.Headers.Add("X-EmbedDesk-Peer-File", fileId);
            return message;
        }, "upload-v2", sourcePath, progress, token, status, workers);

    public async Task CancelPeerSessionAsync(string address, string sessionId, string transferToken, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(transferToken)) return;
        try
        {
            var uri = await ValidateAddressAsync(address, token).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(uri, "api/peer/cancel"))
            {
                Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new { sessionId, transferToken }))
            };
            await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or ArgumentException) { }
    }

    public static IReadOnlyList<(string SourcePath, string RelativePath, long Length)> CollectFolderFiles(string folderPath)
    {
        folderPath = Path.GetFullPath(folderPath);
        if (!Directory.Exists(folderPath)) throw new DirectoryNotFoundException("选择的文件夹不存在。");
        RejectLinks(folderPath);
        var rootName = Path.GetFileName(Path.TrimEndingDirectorySeparator(folderPath));
        if (string.IsNullOrEmpty(rootName)) throw new ArgumentException("不能直接分享磁盘根目录。");
        var list = new List<(string SourcePath, string RelativePath, long Length)>();
        var pending = new Stack<string>();
        pending.Push(folderPath);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var dir in Directory.EnumerateDirectories(current))
            {
                var info = new DirectoryInfo(dir);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                pending.Push(dir);
            }
            foreach (var file in Directory.EnumerateFiles(current))
            {
                var info = new FileInfo(file);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || IsTransferFile(info.Name)) continue;
                var rel = Path.GetRelativePath(folderPath, file).Replace('\\', '/');
                list.Add((file, NormalizePeerRelativePath(rootName + "/" + rel), info.Length));
                if (list.Count > 5000) throw new InvalidOperationException("单次最多发送 5,000 个文件。");
            }
        }
        return list;
    }

    private static string NormalizePeerRelativePath(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) throw new UnauthorizedAccessException("路径不能为空。");
        var normalized = relative.Replace('\\', '/');
        if (normalized.Length > 2048 || normalized.Contains(':') || normalized.StartsWith('/')
            || normalized.Split('/').Any(s => s is "" or "." or ".." || IsTransferFile(s)))
            throw new UnauthorizedAccessException("路径包含非法名称或超出接收目录。");
        return normalized;
    }

    private static string AllocateUniquePath(string candidate, HashSet<string> reservedPaths)
    {
        var dir = Path.GetDirectoryName(candidate)!;
        var stem = Path.GetFileNameWithoutExtension(candidate);
        var ext = Path.GetExtension(candidate);
        var current = candidate;
        for (var i = 1; i < 10000; i++)
        {
            var paths = TransferPaths(current, "upload");
            if (!reservedPaths.Contains(current) && !File.Exists(current) && !File.Exists(paths.Part))
            {
                reservedPaths.Add(current);
                return current;
            }
            current = Path.Combine(dir, $"{stem} ({i}){ext}");
        }
        throw new IOException("同目录下重名文件过多，无法分配接收文件名。");
    }

    private void PruneExpiredPeerSessions()
    {
        var now = Environment.TickCount64;
        foreach (var pair in _peerSessions)
        {
            if (now - pair.Value.LastTouchedTick > 6 * 60 * 60 * 1000L)
                _peerSessions.TryRemove(pair.Key, out _);
        }
    }

    private static async Task<byte[]> ReadBodyAsync(Stream stream, FileRequest request, int maxBytes, CancellationToken token)
    {
        if (request.Length is < 0 || request.Length > maxBytes)
            throw new InvalidDataException($"请求体长度无效或超过 {maxBytes:N0} 字节上限。");
        var bytes = new byte[(int)request.Length];
        if (request.BodyPrefix.Length > bytes.Length)
            throw new InvalidDataException("请求体超过声明长度。");
        request.BodyPrefix.CopyTo(bytes, 0);
        var remaining = bytes.Length - request.BodyPrefix.Length;
        if (remaining > 0)
        {
            using var memory = new MemoryStream(bytes, request.BodyPrefix.Length, remaining, writable: true);
            await CopyAsync(stream, memory, remaining, null, token).ConfigureAwait(false);
        }
        return bytes;
    }

    private static async Task<byte[]> ReadBoundedResponseAsync(HttpResponseMessage response, int maxBytes, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > maxBytes)
            throw new InvalidDataException("响应内容过大。");
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (memory.Length + count > maxBytes)
                throw new InvalidDataException("响应内容过大。");
            memory.Write(buffer, 0, count);
        }
        return memory.ToArray();
    }

    private static Task RespondJsonAsync<T>(Stream stream, int code, T value, CancellationToken token) =>
        RespondAsync(stream, code, JsonSerializer.SerializeToUtf8Bytes(value), token, "application/json; charset=utf-8");
}
