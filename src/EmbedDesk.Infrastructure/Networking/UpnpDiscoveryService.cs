using System.Net;
using System.Net.Sockets;
using System.Text;

namespace EmbedDesk.Infrastructure.Networking;

public sealed record UpnpDiscoveredDevice(string Type, string Location, string Server, string Endpoint);

public static class UpnpDiscoveryService
{
    private static readonly IPAddress MulticastAddress = IPAddress.Parse("239.255.255.250");

    public static async Task<IReadOnlyList<UpnpDiscoveredDevice>> DiscoverAsync(string searchTarget, int durationMs,
        CancellationToken cancellationToken = default)
    {
        var target = NormalizeSearchTarget(searchTarget);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Math.Clamp(durationMs, 500, 10_000));
        using var client = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        var request = Encoding.ASCII.GetBytes($"M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: {target}\r\n\r\n");
        await client.SendAsync(request.AsMemory(), new IPEndPoint(MulticastAddress, 1900), timeout.Token);
        var devices = new Dictionary<string, UpnpDiscoveredDevice>(StringComparer.OrdinalIgnoreCase);
        while (!timeout.IsCancellationRequested)
        {
            UdpReceiveResult response;
            try { response = await client.ReceiveAsync(timeout.Token); }
            catch (OperationCanceledException) { break; }
            catch (SocketException) when (timeout.IsCancellationRequested) { break; }
            var headers = ParseHeaders(Encoding.ASCII.GetString(response.Buffer));
            headers.TryGetValue("location", out var location);
            headers.TryGetValue("server", out var server);
            headers.TryGetValue("st", out var type);
            var key = $"{location}|{response.RemoteEndPoint}";
            devices[key] = new UpnpDiscoveredDevice(type ?? "UPnP device", location ?? "—", server ?? "—", response.RemoteEndPoint.ToString());
        }
        cancellationToken.ThrowIfCancellationRequested();
        return devices.Values.OrderBy(device => device.Location, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string NormalizeSearchTarget(string value) => value.Trim().ToLowerInvariant() switch
    {
        "" or "all" or "ssdp:all" => "ssdp:all",
        "root" or "rootdevice" or "upnp:rootdevice" => "upnp:rootdevice",
        "igd" or "internetgateway" or "internetgatewaydevice" => "urn:schemas-upnp-org:device:InternetGatewayDevice:1",
        _ when value.StartsWith("urn:", StringComparison.OrdinalIgnoreCase) => value.Trim(),
        _ => throw new ArgumentException("search_target must be all, rootdevice, igd or a URN.")
    };

    private static Dictionary<string, string> ParseHeaders(string response)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in response.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = line.IndexOf(':');
            if (separator <= 0) continue;
            headers[line[..separator].Trim()] = line[(separator + 1)..].Trim();
        }
        return headers;
    }
}