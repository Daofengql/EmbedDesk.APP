using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;

namespace EmbedDesk.Infrastructure.Networking;

public enum RouteAddressKind { Public, Private, Reserved }

public sealed record IpRouteInfo(string Ip, uint? Asn, string AsName, string Country, string Region, string City,
    double? Latitude, double? Longitude, double? AccuracyKm)
{
    public bool HasCoordinates => Latitude is not null && Longitude is not null;
    public string AsnLabel => Asn is uint value ? $"AS{value}" : string.Empty;
    public string Location => string.Join(" · ", new[] { Country, Region, City }.Where(s => s.Length > 0).Distinct());
}

/// <summary>Opt-in public IP metadata from GeoJS. No local addresses or trace contents are submitted.</summary>
public sealed class IpRouteInfoService
{
    private static readonly HttpClient PublicClient = new(new SocketsHttpHandler { AllowAutoRedirect = false })
        { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HttpClient _client;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, (IpRouteInfo Info, DateTimeOffset Time)> _cache = new(StringComparer.Ordinal);
    private DateTimeOffset _lastRequest;

    public IpRouteInfoService(HttpClient? client = null) => _client = client ?? PublicClient;

    public static RouteAddressKind Classify(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            if (b[0] is 10 or 127 || b[0] == 100 && b[1] is >= 64 and <= 127 ||
                b[0] == 169 && b[1] == 254 || b[0] == 172 && b[1] is >= 16 and <= 31 ||
                b[0] == 192 && b[1] == 168) return RouteAddressKind.Private;
            if (b[0] == 0 || b[0] >= 224 || b[0] == 192 && b[1] == 0 && b[2] <= 2 ||
                b[0] == 192 && b[1] == 88 && b[2] == 99 ||
                b[0] == 198 && b[1] is 18 or 19 || b[0] == 198 && b[1] == 51 && b[2] == 100 ||
                b[0] == 203 && b[1] == 0 && b[2] == 113) return RouteAddressKind.Reserved;
            return RouteAddressKind.Public;
        }
        if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal ||
            (b[0] & 0xfe) == 0xfc) return RouteAddressKind.Private;
        // Only global unicast. Exclude special-purpose / documentation and transition ranges.
        if ((b[0] & 0xe0) != 0x20 || b[0] == 0x20 && b[1] == 1 && b[2] <= 1 ||
            b[0] == 0x20 && b[1] == 1 && b[2] == 0x0d && b[3] == 0xb8 ||
            b[0] == 0x20 && b[1] == 2 || b[0] == 0x3f && b[1] == 0xff && (b[2] & 0xf0) == 0)
            return RouteAddressKind.Reserved;
        return RouteAddressKind.Public;
    }

    public async Task<IpRouteInfo> QueryAsync(IPAddress address, CancellationToken cancellationToken = default)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (Classify(address) != RouteAddressKind.Public) throw new ArgumentException("仅查询公网地址。", nameof(address));
        var ip = address.ToString();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cache.TryGetValue(ip, out var cached) && DateTimeOffset.UtcNow - cached.Time < TimeSpan.FromHours(24))
                return cached.Info;
            var delay = TimeSpan.FromMilliseconds(250) - (DateTimeOffset.UtcNow - _lastRequest);
            if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://get.geojs.io/v1/ip/geo/{Uri.EscapeDataString(ip)}.json");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd("EmbedDesk/0.0.4");
            _lastRequest = DateTimeOffset.UtcNow;
            try
            {
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    throw new HttpRequestException("GeoJS 查询限流，请稍后重试。", null, response.StatusCode);
                response.EnsureSuccessStatusCode();
                const int limit = 65536;
                if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("IP 信息响应过大。");
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var buffer = new MemoryStream();
                var block = new byte[4096];
                int read;
                while ((read = await stream.ReadAsync(block, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + read > limit) throw new InvalidDataException("IP 信息响应过大。");
                    buffer.Write(block, 0, read);
                }
                using var document = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 12 });
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !IPAddress.TryParse(Text(root, "ip"), out var returned) || !returned.Equals(address))
                    throw new InvalidDataException("IP 信息响应与查询地址不符。");
                uint? asn = null;
                if (root.TryGetProperty("asn", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetUInt32(out var number)
                    && number is > 0 and not 23456 && number != uint.MaxValue && number is not (>= 64512 and <= 65535) && number < 4200000000)
                    asn = number;
                var latitude = Number(root, "latitude", -90, 90);
                var longitude = Number(root, "longitude", -180, 180);
                if (latitude is null || longitude is null) latitude = longitude = null;
                var info = new IpRouteInfo(ip, asn, Text(root, "organization_name"), Text(root, "country"), Text(root, "region"),
                    Text(root, "city"), latitude, longitude, Number(root, "accuracy", 0, 40075));
                if (_cache.Count >= 256) _cache.Remove(_cache.MinBy(item => item.Value.Time).Key);
                _cache[ip] = (info, DateTimeOffset.UtcNow);
                return info;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            { throw new TimeoutException("GeoJS 查询超时。"); }
        }
        finally { _gate.Release(); }
    }

    private static string Text(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return string.Empty;
        var text = value.GetString()?.Trim() ?? string.Empty;
        if (text.Equals("Unknown", StringComparison.OrdinalIgnoreCase) || text.Equals("nil", StringComparison.OrdinalIgnoreCase)) return string.Empty;
        return new string(text.Where(c => !char.IsControl(c)).Take(240).ToArray());
    }

    private static double? Number(JsonElement root, string name, double min, double max)
    {
        if (!root.TryGetProperty(name, out var value)) return null;
        var text = value.ValueKind == JsonValueKind.Number ? value.GetRawText() : value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) && number >= min && number <= max ? number : null;
    }
}
