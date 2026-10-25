using System.Buffers;
using System.Net;
using System.Net.Http.Headers;

namespace EmbedDesk.Infrastructure.Networking;

/// <summary>A single in-memory download, with resumable byte ranges and an unpublished temporary file.</summary>
internal sealed class HttpDownloadSession(HttpClient client, Uri source, string destination, int connections)
{
    private sealed class Segment(long start, long length)
    {
        internal readonly long Start = start, Length = length;
        internal long Written;
    }

    private sealed record Representation(Uri Address, long Length, string? ETag, DateTimeOffset? Modified);
    private sealed class RangeRejectedException : IOException { }
    private readonly string _temporaryPath = Path.Combine(Path.GetDirectoryName(destination)!, $".embeddesk-{Guid.NewGuid():N}.part");
    private readonly string _initialDestination = destination;
    private Segment[] _segments = [];
    private Representation? _representation;
    private long _singleBytes, _length = -1;
    private string _mode = connections == 1 ? "普通下载" : "检测分段支持";
    private string _detail = "";
    private string _destination = destination;
    private bool _useSingle = connections == 1;

    internal string Destination => Volatile.Read(ref _destination);
    internal long Length => Interlocked.Read(ref _length);
    internal long Downloaded => Interlocked.Read(ref _singleBytes) + Volatile.Read(ref _segments).Sum(s => Interlocked.Read(ref s.Written));
    internal string Mode => Volatile.Read(ref _mode);
    internal string Detail => Volatile.Read(ref _detail);

    internal async Task RunAsync(CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_initialDestination)!);
        if (!_useSingle)
        {
            var current = await ProbeAsync(token).ConfigureAwait(false);
            if (current is null)
                FallBack("服务器未提供可靠的分段响应或文件版本，已切换普通下载。继续时从头下载。");
            else
            {
                if (current != _representation || !File.Exists(_temporaryPath))
                {
                    var count = (int)Math.Min(connections, Math.Max(1, current.Length / (256 * 1024)));
                    if (count < 2) FallBack("文件较小，使用普通下载。继续时从头下载。");
                    else
                    {
                        _representation = current;
                        var segments = Enumerable.Range(0, count).Select(i =>
                        {
                            var start = current.Length / count * i;
                            var end = i == count - 1 ? current.Length : current.Length / count * (i + 1);
                            return new Segment(start, end - start);
                        }).ToArray();
                        using var fresh = new FileStream(_temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None);
                        fresh.SetLength(current.Length);
                        Volatile.Write(ref _segments, segments);
                    }
                }
                if (!_useSingle)
                {
                    Interlocked.Exchange(ref _length, current.Length);
                    Volatile.Write(ref _mode, $"{_segments.Length} 路分段");
                    Volatile.Write(ref _detail, "支持本次运行内断点续传；继续时核对服务器文件版本。");
                    try { await DownloadRangesAsync(current, token).ConfigureAwait(false); }
                    catch (RangeRejectedException)
                    {
                        token.ThrowIfCancellationRequested();
                        FallBack("服务器拒绝分段、范围异常或文件发生变化，已丢弃分段结果并改用普通下载。继续时从头下载。");
                    }
                }
            }
        }
        if (_useSingle) await DownloadSingleAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        Publish();
    }

    private async Task<Representation?> ProbeAsync(CancellationToken token)
    {
        using var request = CreateRequest();
        request.Headers.Range = new RangeHeaderValue(0, 0);
        using var response = await SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.RequestedRangeNotSatisfiable) return null;
        response.EnsureSuccessStatusCode();
        var range = response.Content.Headers.ContentRange;
        if (response.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes" || range.From != 0 || range.To != 0
            || range.Length is not > 0 || !IsIdentity(response) || response.Content.Headers.ContentLength is not (null or 1)) return null;
        var tag = response.Headers.ETag is { IsWeak: false } etag ? etag.ToString() : null;
        var modified = response.Content.Headers.LastModified;
        // HTTP dates have one-second precision. Only use them as strong validators when
        // the origin's Date is at least 60 seconds later (RFC 9110 section 8.8.2.2).
        if (tag is null && (modified is null || response.Headers.Date is not { } date || date - modified.Value < TimeSpan.FromSeconds(60))) return null;
        await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[2];
        var first = await ReadAsync(body, buffer.AsMemory(0, 1), token).ConfigureAwait(false);
        if (first != 1 || await ReadAsync(body, buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0) return null;
        return new Representation(response.RequestMessage!.RequestUri!, range.Length.Value, tag, modified);
    }

    private async Task DownloadRangesAsync(Representation representation, CancellationToken token)
    {
        using var rangesCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var file = new FileStream(_temporaryPath, FileMode.Open, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous | FileOptions.RandomAccess);
        // Await every writer before falling back, pausing or releasing the file handle.
        var tasks = _segments.Where(s => s.Written < s.Length).Select(async segment =>
        {
            try { await DownloadRangeAsync(file, segment, representation, rangesCancellation.Token).ConfigureAwait(false); }
            catch { await rangesCancellation.CancelAsync().ConfigureAwait(false); throw; }
        }).ToArray();
        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch
        {
            token.ThrowIfCancellationRequested();
            // A real transport or disk failure must remain a failure, even if a sibling rejects ranges.
            var errors = tasks.Where(t => t.IsFaulted).SelectMany(t => t.Exception!.InnerExceptions).ToArray();
            var failure = errors.FirstOrDefault(e => e is not RangeRejectedException and not OperationCanceledException);
            if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            if (errors.Any(e => e is RangeRejectedException)) throw new RangeRejectedException();
            throw;
        }
        await file.FlushAsync(token).ConfigureAwait(false);
    }

    private async Task DownloadRangeAsync(FileStream file, Segment segment, Representation representation, CancellationToken token)
    {
        var start = segment.Start + Interlocked.Read(ref segment.Written);
        var end = segment.Start + segment.Length - 1;
        using var request = CreateRequest();
        request.Headers.Range = new RangeHeaderValue(start, end);
        request.Headers.IfRange = representation.ETag is not null
            ? new RangeConditionHeaderValue(EntityTagHeaderValue.Parse(representation.ETag))
            : new RangeConditionHeaderValue(representation.Modified!.Value);
        using var response = await SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.RequestedRangeNotSatisfiable or HttpStatusCode.PreconditionFailed) throw new RangeRejectedException();
        response.EnsureSuccessStatusCode();
        var range = response.Content.Headers.ContentRange;
        if (response.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes" || range.From != start || range.To != end
            || range.Length != representation.Length || !IsIdentity(response) || response.RequestMessage!.RequestUri != representation.Address
            || response.Content.Headers.ContentLength is { } size && size != end - start + 1
            || representation.ETag is not null && response.Headers.ETag?.ToString() != representation.ETag
            || representation.ETag is null && response.Content.Headers.LastModified != representation.Modified) throw new RangeRejectedException();
        await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (segment.Written < segment.Length)
            {
                var count = (int)Math.Min(buffer.Length, segment.Length - segment.Written);
                var read = await ReadAsync(body, buffer.AsMemory(0, count), token).ConfigureAwait(false);
                if (read == 0) throw new IOException("分段响应提前结束，请重试。");
                await RandomAccess.WriteAsync(file.SafeFileHandle, buffer.AsMemory(0, read), segment.Start + segment.Written, token).ConfigureAwait(false);
                Interlocked.Add(ref segment.Written, read);
            }
            if (await ReadAsync(body, buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0) throw new RangeRejectedException();
        }
        catch
        {
            // A full range is reusable only after its response has also ended correctly.
            if (segment.Written == segment.Length) Interlocked.Exchange(ref segment.Written, 0);
            throw;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private async Task DownloadSingleAsync(CancellationToken token)
    {
        Interlocked.Exchange(ref _singleBytes, 0);
        Interlocked.Exchange(ref _length, -1);
        Volatile.Write(ref _mode, connections == 1 ? "普通下载" : "普通下载（已回退）");
        if (Detail.Length == 0) Volatile.Write(ref _detail, "单连接下载；暂停后继续会从头下载。");
        using var request = CreateRequest();
        using var response = await SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK || !IsIdentity(response) || response.Content.Headers.ContentRange is not null)
            throw new IOException("服务器未返回完整、未压缩的文件响应。");
        var length = response.Content.Headers.ContentLength;
        Interlocked.Exchange(ref _length, length ?? -1);
        await using var file = new FileStream(_temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (true)
            {
                var read = await ReadAsync(body, buffer, token).ConfigureAwait(false);
                if (read == 0) break;
                if (length is not null && read > length.Value - Downloaded) throw new IOException("下载长度超过服务器声明，文件未发布。");
                await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                Interlocked.Add(ref _singleBytes, read);
            }
            if (length is not null && Downloaded != length) throw new IOException("文件响应提前结束，请重试。");
            await file.FlushAsync(token).ConfigureAwait(false);
            Interlocked.Exchange(ref _length, Downloaded);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private HttpRequestMessage CreateRequest()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, source);
        request.Headers.AcceptEncoding.ParseAdd("identity");
        request.Headers.UserAgent.ParseAdd("EmbedDesk/0.0.2");
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try { return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new IOException("服务器响应超时，请重试。"); }
    }

    private static async ValueTask<int> ReadAsync(Stream body, Memory<byte> buffer, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try { return await body.ReadAsync(buffer, timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new IOException("服务器超过 30 秒未发送数据，请重试。"); }
    }

    private static bool IsIdentity(HttpResponseMessage response) => response.Content.Headers.ContentEncoding.All(e => e.Equals("identity", StringComparison.OrdinalIgnoreCase));

    private void FallBack(string reason)
    {
        _useSingle = true;
        Volatile.Write(ref _segments, []);
        Interlocked.Exchange(ref _singleBytes, 0);
        Volatile.Write(ref _mode, "普通下载（已回退）");
        Volatile.Write(ref _detail, reason);
    }

    private void Publish()
    {
        // File.Move without overwrite is atomic on this volume and cannot replace a user's file.
        for (var suffix = 0; suffix < 10000; suffix++)
        {
            var candidate = suffix == 0 ? _initialDestination : Path.Combine(Path.GetDirectoryName(_initialDestination)!,
                $"{Path.GetFileNameWithoutExtension(_initialDestination)} ({suffix}){Path.GetExtension(_initialDestination)}");
            try { File.Move(_temporaryPath, candidate, overwrite: false); Volatile.Write(ref _destination, candidate); return; }
            catch (IOException) when (File.Exists(candidate) || Directory.Exists(candidate)) { }
        }
        throw new IOException("无法分配不重复的文件名，请更换保存目录。");
    }

    internal string DeletePartial()
    {
        try { File.Delete(_temporaryPath); return ""; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "临时文件无法移除：" + ex.Message; }
    }
}
