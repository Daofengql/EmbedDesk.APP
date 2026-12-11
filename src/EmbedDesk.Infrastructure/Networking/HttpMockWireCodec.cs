using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text;
using EmbedDesk.Core.Models;

namespace EmbedDesk.Infrastructure.Networking;

internal sealed class HttpMockProtocolException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

internal sealed record ParsedHttpMockRequest(
    string Method,
    string RawTarget,
    string Path,
    string QueryString,
    string Protocol,
    IReadOnlyList<HttpMockHeader> QueryParameters,
    IReadOnlyList<HttpMockHeader> Headers,
    byte[] BodyBytes,
    bool BodyTruncated,
    byte[] RawWireBytes,
    bool RawWireTruncated,
    IReadOnlyList<HttpMockMultipartPart> MultipartParts,
    bool KeepAlive);

internal static class HttpMockWireCodec
{
    public const int MaxHeaderBytes = 64 * 1024;
    public const int MaxBodyBytes = 8 * 1024 * 1024;
    public const int MaxRawWireBytes = 128 * 1024;

    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".json"] = "application/json; charset=utf-8",
        [".txt"] = "text/plain; charset=utf-8",
        [".log"] = "text/plain; charset=utf-8",
        [".csv"] = "text/csv; charset=utf-8",
        [".xml"] = "application/xml; charset=utf-8",
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".js"] = "application/javascript; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".bin"] = "application/octet-stream",
        [".ota"] = "application/octet-stream",
        [".uf2"] = "application/octet-stream",
        [".elf"] = "application/octet-stream",
        [".hex"] = "text/plain; charset=utf-8",
        [".img"] = "application/octet-stream",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".svg"] = "image/svg+xml",
        [".zip"] = "application/zip"
    };

    public static async Task<ParsedHttpMockRequest?> ReadRequestAsync(HttpWireStreamReader reader, bool isFirstOnConnection, CancellationToken cancellationToken)
    {
        reader.ResetRequestCapture();
        var requestLine = await reader.ReadLineAsync(MaxHeaderBytes, cancellationToken);
        if (requestLine is null)
        {
            return isFirstOnConnection && reader.RawWireLength > 0
                ? throw new HttpMockProtocolException(400, "连接在发送完整请求行前已关闭。")
                : null;
        }

        // Tolerate a stray leading blank line on Keep-Alive per RFC 9112 §2.2
        if (requestLine.Length == 0)
        {
            requestLine = await reader.ReadLineAsync(MaxHeaderBytes, cancellationToken);
            if (requestLine is null) return null;
        }

        var lineParts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (lineParts.Length < 3 || !lineParts[2].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
            throw new HttpMockProtocolException(400, $"无效请求行：{requestLine}");

        var method = lineParts[0].ToUpperInvariant();
        var rawTarget = lineParts[1];
        var protocol = lineParts[2].ToUpperInvariant();
        if (!method.All(IsHttpTokenChar))
            throw new HttpMockProtocolException(400, $"无效 HTTP 方法：{method}");

        var headers = new List<HttpMockHeader>();
        var totalHeaderBytes = Encoding.ASCII.GetByteCount(requestLine) + 2;
        while (true)
        {
            var line = await reader.ReadLineAsync(MaxHeaderBytes - totalHeaderBytes, cancellationToken)
                ?? throw new HttpMockProtocolException(400, "请求头在结束标记前被截断。");
            if (line.Length == 0) break;
            totalHeaderBytes += Encoding.UTF8.GetByteCount(line) + 2;
            if (totalHeaderBytes > MaxHeaderBytes)
                throw new HttpMockProtocolException(431, $"请求头超过 {MaxHeaderBytes / 1024} KiB 上限。");

            var colon = line.IndexOf(':');
            if (colon <= 0)
                throw new HttpMockProtocolException(400, $"无效请求头：{line}");
            headers.Add(new HttpMockHeader(line[..colon].Trim(), line[(colon + 1)..].Trim()));
        }

        if (FindHeaderValues(headers, "Expect").Any(v => v.Contains("100-continue", StringComparison.OrdinalIgnoreCase)))
            await reader.WriteImmediateContinueAsync(cancellationToken);

        var hasChunked = FindHeaderValues(headers, "Transfer-Encoding").Any(v => v.Contains("chunked", StringComparison.OrdinalIgnoreCase));
        var contentLengths = FindHeaderValues(headers, "Content-Length").ToArray();
        if (hasChunked && contentLengths.Length > 0)
            throw new HttpMockProtocolException(400, "报文同时包含 Transfer-Encoding 与 Content-Length。");

        byte[] bodyBytes = [];
        var bodyTruncated = false;
        if (hasChunked)
        {
            (bodyBytes, bodyTruncated) = await ReadChunkedBodyAsync(reader, cancellationToken);
        }
        else if (contentLengths.Length > 0)
        {
            if (contentLengths.Distinct(StringComparer.Ordinal).Count() > 1)
                throw new HttpMockProtocolException(400, "存在冲突的多个 Content-Length 头。");
            if (!long.TryParse(contentLengths[0], NumberStyles.None, CultureInfo.InvariantCulture, out var length) || length < 0)
                throw new HttpMockProtocolException(400, $"无效 Content-Length：{contentLengths[0]}");
            if (length > MaxBodyBytes)
                throw new HttpMockProtocolException(413, $"请求体大小 {length} 字节超过调试上限 {MaxBodyBytes / (1024 * 1024)} MiB。");
            bodyBytes = await reader.ReadExactAsync((int)length, cancellationToken);
        }

        var (path, queryString, queryParameters) = ParseTarget(rawTarget);
        var contentType = FindHeaderValue(headers, "Content-Type") ?? string.Empty;
        var multipartParts = ParseMultipart(contentType, bodyBytes);
        var connection = FindHeaderValue(headers, "Connection") ?? string.Empty;
        var keepAlive = protocol == "HTTP/1.1"
            ? !connection.Contains("close", StringComparison.OrdinalIgnoreCase)
            : connection.Contains("keep-alive", StringComparison.OrdinalIgnoreCase);

        return new ParsedHttpMockRequest(
            method,
            rawTarget,
            path,
            queryString,
            protocol,
            queryParameters,
            headers,
            bodyBytes,
            bodyTruncated,
            reader.GetRawWireBytes(out var rawTruncated),
            rawTruncated,
            multipartParts,
            keepAlive);
    }

    public static (bool Matched, Dictionary<string, string> RouteParams, string RelativeTail) MatchRule(
        HttpMockRouteRule rule,
        ParsedHttpMockRequest request)
    {
        var routeParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!rule.Enabled) return (false, routeParams, string.Empty);
        var methodMatches = string.Equals(rule.Method, "ANY", StringComparison.OrdinalIgnoreCase)
            || string.Equals(rule.Method, request.Method, StringComparison.OrdinalIgnoreCase)
            || (rule.Mode == HttpMockResponseMode.FileOrDirectory
                && string.Equals(rule.Method, "GET", StringComparison.OrdinalIgnoreCase)
                && string.Equals(request.Method, "HEAD", StringComparison.OrdinalIgnoreCase));
        if (!methodMatches)
            return (false, routeParams, string.Empty);

        if (!MatchPath(rule.PathPattern, request.Path, routeParams, out var relativeTail))
            return (false, routeParams, string.Empty);

        if (!MatchKeyValuePairs(rule.QueryFilter, '=', '&', (name, expected) =>
            request.QueryParameters.Any(q => string.Equals(q.Name, name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(q.Value, expected, StringComparison.OrdinalIgnoreCase))))
            return (false, routeParams, string.Empty);

        if (!MatchKeyValuePairs(rule.HeaderFilter, ':', '\n', (name, expected) =>
            FindHeaderValues(request.Headers, name).Any(v => string.Equals(v, expected, StringComparison.OrdinalIgnoreCase))))
            return (false, routeParams, string.Empty);

        return (true, routeParams, relativeTail);
    }

    public static string RenderTemplate(
        string template,
        ParsedHttpMockRequest request,
        string clientIp,
        IReadOnlyDictionary<string, string> routeParams,
        DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(template) || !template.Contains("{{", StringComparison.Ordinal))
            return template;

        var bodyText = Encoding.UTF8.GetString(request.BodyBytes);
        var sb = new StringBuilder(template.Length + 64);
        var index = 0;
        while (index < template.Length)
        {
            var start = template.IndexOf("{{", index, StringComparison.Ordinal);
            if (start < 0)
            {
                sb.Append(template, index, template.Length - index);
                break;
            }
            sb.Append(template, index, start - index);
            var end = template.IndexOf("}}", start + 2, StringComparison.Ordinal);
            if (end < 0)
            {
                sb.Append(template, start, template.Length - start);
                break;
            }
            var key = template[(start + 2)..end].Trim();
            sb.Append(ResolvePlaceholder(key, request, clientIp, routeParams, bodyText, now));
            index = end + 2;
        }
        return sb.ToString();
    }

    public static IReadOnlyList<HttpMockHeader> ParseCustomHeaders(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var list = new List<HttpMockHeader>();
        foreach (var line in raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (name.Length > 0 && name.All(IsHttpTokenChar) && !value.Contains('\r') && !value.Contains('\n'))
                list.Add(new HttpMockHeader(name, value));
        }
        return list;
    }

    public static string ReasonPhrase(int statusCode) => statusCode switch
    {
        100 => "Continue",
        200 => "OK",
        201 => "Created",
        202 => "Accepted",
        204 => "No Content",
        206 => "Partial Content",
        301 => "Moved Permanently",
        302 => "Found",
        304 => "Not Modified",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        408 => "Request Timeout",
        413 => "Payload Too Large",
        416 => "Range Not Satisfiable",
        429 => "Too Many Requests",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        502 => "Bad Gateway",
        503 => "Service Unavailable",
        504 => "Gateway Timeout",
        _ => "OK"
    };

    public static string GuessMimeType(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        return !string.IsNullOrEmpty(ext) && MimeTypes.TryGetValue(ext, out var mime)
            ? mime
            : "application/octet-stream";
    }

    public static (bool HasRange, bool Valid, long Start, long End) TryParseSingleByteRange(string? rangeHeader, long totalLength)
    {
        if (string.IsNullOrWhiteSpace(rangeHeader)) return (false, false, 0, 0);
        var trimmed = rangeHeader.Trim();
        if (!trimmed.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return (true, false, 0, 0);
        var spec = trimmed[6..].Trim();
        if (spec.Contains(',')) return (true, false, 0, 0);
        var dash = spec.IndexOf('-');
        if (dash < 0 || totalLength <= 0) return (true, false, 0, 0);

        var left = spec[..dash].Trim();
        var right = spec[(dash + 1)..].Trim();
        if (left.Length == 0 && right.Length == 0) return (true, false, 0, 0);

        if (left.Length == 0)
        {
            if (!long.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out var suffix) || suffix <= 0)
                return (true, false, 0, 0);
            var start = Math.Max(0, totalLength - suffix);
            return (true, true, start, totalLength - 1);
        }

        if (!long.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out var rangeStart) || rangeStart >= totalLength)
            return (true, false, 0, 0);
        if (right.Length == 0)
            return (true, true, rangeStart, totalLength - 1);
        if (!long.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out var rangeEnd) || rangeEnd < rangeStart)
            return (true, false, 0, 0);
        return (true, true, rangeStart, Math.Min(rangeEnd, totalLength - 1));
    }

    public static string BuildCurlCommand(HttpMockRequestRecord record)
    {
        var host = FindHeaderValue(record.Headers, "Host") ?? "127.0.0.1";
        var sb = new StringBuilder();
        sb.Append($"curl {(record.Scheme == "https" ? "-k " : string.Empty)}-X {record.Method} \"{record.Scheme}://{host}{record.RawTarget}\"");
        foreach (var header in record.Headers)
        {
            if (string.Equals(header.Name, "Host", StringComparison.OrdinalIgnoreCase)
                || string.Equals(header.Name, "Content-Length", StringComparison.OrdinalIgnoreCase))
                continue;
            var escaped = header.Value.Replace("\"", "\\\"", StringComparison.Ordinal);
            sb.Append($" -H \"{header.Name}: {escaped}\"");
        }
        if (record.BodyBytes.Length > 0)
        {
            var text = Encoding.UTF8.GetString(record.BodyBytes);
            var hasBinary = text.Contains('\0');
            if (!hasBinary)
            {
                var escapedBody = text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
                sb.Append($" --data-raw \"{escapedBody}\"");
            }
            else
            {
                sb.Append($" # <binary {record.BodyBytes.Length} bytes>");
            }
        }
        return sb.ToString();
    }

    public static string? FindHeaderValue(IReadOnlyList<HttpMockHeader> headers, string name) =>
        headers.FirstOrDefault(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase))?.Value;

    public static IEnumerable<string> FindHeaderValues(IReadOnlyList<HttpMockHeader> headers, string name) =>
        headers.Where(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value);

    private static string ResolvePlaceholder(
        string key,
        ParsedHttpMockRequest request,
        string clientIp,
        IReadOnlyDictionary<string, string> routeParams,
        string bodyText,
        DateTimeOffset now)
    {
        if (key.StartsWith("query.", StringComparison.OrdinalIgnoreCase))
        {
            var qName = key[6..];
            return request.QueryParameters.FirstOrDefault(q => string.Equals(q.Name, qName, StringComparison.OrdinalIgnoreCase))?.Value ?? string.Empty;
        }
        if (key.StartsWith("header.", StringComparison.OrdinalIgnoreCase))
        {
            var hName = key[7..];
            return FindHeaderValue(request.Headers, hName) ?? string.Empty;
        }
        if (key.StartsWith("param.", StringComparison.OrdinalIgnoreCase))
        {
            var pName = key[6..];
            return routeParams.TryGetValue(pName, out var pVal) ? pVal : string.Empty;
        }
        return key.ToLowerInvariant() switch
        {
            "timestamp" => now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
            "iso_time" => now.ToString("O", CultureInfo.InvariantCulture),
            "unix_ms" => now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            "unix_s" => now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            "uuid" => Guid.NewGuid().ToString(),
            "method" => request.Method,
            "path" => request.Path,
            "raw_target" => request.RawTarget,
            "query" => request.QueryString,
            "client_ip" => clientIp,
            "body" => bodyText,
            _ => "{{" + key + "}}"
        };
    }

    private static async Task<(byte[] Body, bool Truncated)> ReadChunkedBodyAsync(HttpWireStreamReader reader, CancellationToken cancellationToken)
    {
        using var body = new MemoryStream();
        var truncated = false;
        while (true)
        {
            var sizeLine = await reader.ReadLineAsync(1024, cancellationToken)
                ?? throw new HttpMockProtocolException(400, "分块请求体在结束块前断开。");
            var semi = sizeLine.IndexOf(';');
            var hexPart = (semi >= 0 ? sizeLine[..semi] : sizeLine).Trim();
            if (!int.TryParse(hexPart, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var chunkSize) || chunkSize < 0)
                throw new HttpMockProtocolException(400, $"无效的分块长度：{sizeLine}");
            if (chunkSize == 0)
            {
                while (true)
                {
                    var trailer = await reader.ReadLineAsync(MaxHeaderBytes, cancellationToken)
                        ?? throw new HttpMockProtocolException(400, "分块结尾缺少空行。");
                    if (trailer.Length == 0) break;
                }
                break;
            }
            if (body.Length + chunkSize > MaxBodyBytes)
                throw new HttpMockProtocolException(413, $"分块请求体超过调试上限 {MaxBodyBytes / (1024 * 1024)} MiB。");
            var chunk = await reader.ReadExactAsync(chunkSize, cancellationToken);
            body.Write(chunk, 0, chunk.Length);
            var crlf = await reader.ReadLineAsync(16, cancellationToken);
            if (crlf is null || crlf.Length != 0)
                throw new HttpMockProtocolException(400, "分块数据后缺少换行分隔符。");
        }
        return (body.ToArray(), truncated);
    }

    private static (string Path, string QueryString, IReadOnlyList<HttpMockHeader> QueryParameters) ParseTarget(string rawTarget)
    {
        var qIndex = rawTarget.IndexOf('?');
        var rawPath = qIndex >= 0 ? rawTarget[..qIndex] : rawTarget;
        var queryString = qIndex >= 0 ? rawTarget[(qIndex + 1)..] : string.Empty;
        var path = NormalizePath(SafeUnescape(rawPath));
        if (string.IsNullOrEmpty(queryString)) return (path, string.Empty, []);

        var parameters = new List<HttpMockHeader>();
        foreach (var pair in queryString.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = SafeUnescape((eq >= 0 ? pair[..eq] : pair).Replace('+', ' '));
            var value = eq >= 0 ? SafeUnescape(pair[(eq + 1)..].Replace('+', ' ')) : string.Empty;
            parameters.Add(new HttpMockHeader(key, value));
        }
        return (path, queryString, parameters);
    }

    private static bool MatchPath(string patternRaw, string requestPath, Dictionary<string, string> routeParams, out string relativeTail)
    {
        relativeTail = string.Empty;
        var pattern = string.IsNullOrWhiteSpace(patternRaw) ? "/" : patternRaw.Trim();
        if (pattern is "*" or "/*")
        {
            relativeTail = requestPath.TrimStart('/');
            return true;
        }
        pattern = NormalizePath(pattern);
        var patSegments = pattern.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var reqSegments = requestPath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (patSegments.Length == 0 && reqSegments.Length == 0) return true;
        var wildcardPrefix = patSegments.Length > 0 && patSegments[^1] == "*";
        var fixedCount = wildcardPrefix ? patSegments.Length - 1 : patSegments.Length;
        if (wildcardPrefix)
        {
            if (reqSegments.Length < fixedCount) return false;
        }
        else if (reqSegments.Length != fixedCount)
        {
            return false;
        }

        for (var i = 0; i < fixedCount; i++)
        {
            var pat = patSegments[i];
            var req = reqSegments[i];
            if (pat.Length >= 3 && pat[0] == '{' && pat[^1] == '}')
            {
                if (req.Length == 0) return false;
                routeParams[pat[1..^1]] = req;
                continue;
            }
            if (!string.Equals(pat, req, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        if (wildcardPrefix && reqSegments.Length > fixedCount)
            relativeTail = string.Join('/', reqSegments.Skip(fixedCount));
        return true;
    }

    private static bool MatchKeyValuePairs(string filterText, char kvSeparator, char itemSeparator, Func<string, string, bool> predicate)
    {
        if (string.IsNullOrWhiteSpace(filterText)) return true;
        var separators = itemSeparator == '\n' ? new[] { '\r', '\n', ';' } : new[] { itemSeparator, '\r', '\n' };
        foreach (var entry in filterText.Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var idx = entry.IndexOf(kvSeparator);
            if (idx <= 0 && kvSeparator == ':') idx = entry.IndexOf('=');
            if (idx <= 0) continue;
            var key = entry[..idx].Trim();
            var value = entry[(idx + 1)..].Trim();
            if (!predicate(key, value)) return false;
        }
        return true;
    }

    private static IReadOnlyList<HttpMockMultipartPart> ParseMultipart(string contentType, byte[] bodyBytes)
    {
        if (bodyBytes.Length == 0 || !contentType.Contains("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            return [];
        var boundaryIndex = contentType.IndexOf("boundary=", StringComparison.OrdinalIgnoreCase);
        if (boundaryIndex < 0) return [];
        var boundary = contentType[(boundaryIndex + 9)..].Trim();
        var semi = boundary.IndexOf(';');
        if (semi >= 0) boundary = boundary[..semi].Trim();
        boundary = boundary.Trim('"');
        if (string.IsNullOrEmpty(boundary)) return [];

        var marker = Encoding.ASCII.GetBytes("--" + boundary);
        var parts = new List<HttpMockMultipartPart>();
        var pos = IndexOfBytes(bodyBytes, marker, 0);
        while (pos >= 0 && parts.Count < 64)
        {
            pos += marker.Length;
            if (pos + 2 <= bodyBytes.Length && bodyBytes[pos] == '-' && bodyBytes[pos + 1] == '-') break;
            if (pos + 2 <= bodyBytes.Length && bodyBytes[pos] == '\r' && bodyBytes[pos + 1] == '\n') pos += 2;
            else if (pos < bodyBytes.Length && bodyBytes[pos] == '\n') pos += 1;

            var next = IndexOfBytes(bodyBytes, marker, pos);
            if (next < 0) break;
            var contentEnd = next;
            if (contentEnd >= pos + 2 && bodyBytes[contentEnd - 2] == '\r' && bodyBytes[contentEnd - 1] == '\n') contentEnd -= 2;
            else if (contentEnd >= pos + 1 && bodyBytes[contentEnd - 1] == '\n') contentEnd -= 1;

            var headerSep = FindHeaderSeparator(bodyBytes.AsSpan(pos, contentEnd - pos), out var sepLen);
            if (headerSep >= 0)
            {
                var headerText = Encoding.UTF8.GetString(bodyBytes, pos, headerSep);
                var dataStart = pos + headerSep + sepLen;
                var partBytes = bodyBytes[dataStart..contentEnd];
                var disp = string.Empty;
                var partContentType = "application/octet-stream";
                foreach (var hLine in headerText.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
                {
                    if (hLine.StartsWith("Content-Disposition:", StringComparison.OrdinalIgnoreCase)) disp = hLine[20..].Trim();
                    else if (hLine.StartsWith("Content-Type:", StringComparison.OrdinalIgnoreCase)) partContentType = hLine[13..].Trim();
                }
                var partName = ExtractQuotedParam(disp, "name") ?? $"part_{parts.Count + 1}";
                var fileName = ExtractQuotedParam(disp, "filename");
                parts.Add(new HttpMockMultipartPart(partName, fileName, partContentType, partBytes));
            }
            pos = next;
        }
        return parts;
    }

    private static string? ExtractQuotedParam(string text, string paramName)
    {
        var token = paramName + "=";
        var idx = text.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        var start = idx + token.Length;
        if (start >= text.Length) return null;
        if (text[start] == '"')
        {
            var end = text.IndexOf('"', start + 1);
            return end > start ? text[(start + 1)..end] : text[(start + 1)..];
        }
        var semi = text.IndexOf(';', start);
        return (semi >= 0 ? text[start..semi] : text[start..]).Trim();
    }

    private static int FindHeaderSeparator(ReadOnlySpan<byte> span, out int separatorLength)
    {
        for (var i = 0; i < span.Length - 1; i++)
        {
            if (i + 3 < span.Length && span[i] == '\r' && span[i + 1] == '\n' && span[i + 2] == '\r' && span[i + 3] == '\n')
            { separatorLength = 4; return i; }
            if (span[i] == '\n' && span[i + 1] == '\n')
            { separatorLength = 2; return i; }
        }
        separatorLength = 0;
        return -1;
    }

    private static int IndexOfBytes(byte[] haystack, byte[] needle, int startIndex)
    {
        if (needle.Length == 0 || startIndex >= haystack.Length) return -1;
        var relative = haystack.AsSpan(startIndex).IndexOf(needle);
        return relative < 0 ? -1 : startIndex + relative;
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        return path.StartsWith('/') ? path : "/" + path;
    }

    private static string SafeUnescape(string value)
    {
        try { return Uri.UnescapeDataString(value); }
        catch (UriFormatException) { return value; }
    }

    private static bool IsHttpTokenChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';
}

internal sealed class HttpWireStreamReader(Stream stream)
{
    private readonly byte[] _buffer = new byte[16384];
    private readonly MemoryStream _wireCapture = new();
    private int _position;
    private int _length;
    private bool _wireTruncated;

    public int RawWireLength => (int)_wireCapture.Length;

    public void ResetRequestCapture()
    {
        _wireCapture.SetLength(0);
        _wireTruncated = false;
    }

    public byte[] GetRawWireBytes(out bool truncated)
    {
        truncated = _wireTruncated;
        return _wireCapture.ToArray();
    }

    public Task WriteImmediateContinueAsync(CancellationToken cancellationToken) =>
        stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), cancellationToken).AsTask();

    public async Task<string?> ReadLineAsync(int maxLineBytes, CancellationToken cancellationToken)
    {
        var lineBytes = new List<byte>(128);
        while (true)
        {
            if (_position >= _length)
            {
                var read = await FillAsync(cancellationToken);
                if (read == 0)
                    return lineBytes.Count == 0 ? null : Encoding.UTF8.GetString([.. lineBytes]).TrimEnd('\r');
            }
            var b = _buffer[_position++];
            CaptureWireByte(b);
            if (b == '\n')
            {
                if (lineBytes.Count > 0 && lineBytes[^1] == '\r') lineBytes.RemoveAt(lineBytes.Count - 1);
                return Encoding.UTF8.GetString([.. lineBytes]);
            }
            lineBytes.Add(b);
            if (lineBytes.Count > maxLineBytes)
                throw new HttpMockProtocolException(431, "单行请求头超出长度限制。");
        }
    }

    public async Task<byte[]> ReadExactAsync(int length, CancellationToken cancellationToken)
    {
        if (length == 0) return [];
        var result = GC.AllocateUninitializedArray<byte>(length);
        var offset = 0;
        while (offset < length)
        {
            if (_position >= _length)
            {
                var read = await FillAsync(cancellationToken);
                if (read == 0)
                    throw new HttpMockProtocolException(400, $"请求体不完整，预期 {length} 字节，实际仅收到 {offset} 字节。");
            }
            var copy = Math.Min(length - offset, _length - _position);
            Buffer.BlockCopy(_buffer, _position, result, offset, copy);
            CaptureWireSpan(_buffer.AsSpan(_position, copy));
            _position += copy;
            offset += copy;
        }
        return result;
    }

    private async Task<int> FillAsync(CancellationToken cancellationToken)
    {
        _position = 0;
        _length = await stream.ReadAsync(_buffer, cancellationToken);
        return _length;
    }

    private void CaptureWireByte(byte value)
    {
        if (_wireCapture.Length < HttpMockWireCodec.MaxRawWireBytes) _wireCapture.WriteByte(value);
        else _wireTruncated = true;
    }

    private void CaptureWireSpan(ReadOnlySpan<byte> span)
    {
        var remaining = HttpMockWireCodec.MaxRawWireBytes - (int)_wireCapture.Length;
        if (remaining > 0)
        {
            var take = Math.Min(remaining, span.Length);
            _wireCapture.Write(span[..take]);
            if (take < span.Length) _wireTruncated = true;
        }
        else
        {
            _wireTruncated = true;
        }
    }
}
