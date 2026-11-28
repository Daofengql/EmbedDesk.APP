using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace EmbedDesk.Infrastructure.Networking;

public sealed record LocalNetworkRange(
    string Name,
    string LocalAddress,
    string Network,
    string Broadcast,
    string FirstHost,
    string LastHost,
    int PrefixLength,
    long AddressCount);

public sealed record DiscoveredNetworkDevice(
    string Status,
    string Address,
    string HostName,
    string MacAddress,
    int? LatencyMilliseconds);

public sealed record NetworkDiscoveryResult(
    string LocalAddress,
    string Range,
    int Scanned,
    int Online,
    IReadOnlyList<DiscoveredNetworkDevice> Devices);

/// <summary>Discovers devices on one local IPv4 subnet without shelling out to arp.exe.</summary>
public static class LocalNetworkDiscoveryService
{
    private const int MaximumAddresses = 4096;
    private const int PingTimeoutMilliseconds = 600;

    public static IReadOnlyList<LocalNetworkRange> GetRanges()
    {
        var ranges = new List<LocalNetworkRange>();
        foreach (var network in NetworkInterface.GetAllNetworkInterfaces().Where(item => item.OperationalStatus == OperationalStatus.Up))
        {
            try
            {
                foreach (var unicast in network.GetIPProperties().UnicastAddresses.Where(item =>
                    item.Address.AddressFamily == AddressFamily.InterNetwork && item.IPv4Mask is not null))
                {
                    var address = ToUInt32(unicast.Address);
                    var mask = ToUInt32(unicast.IPv4Mask);
                    var networkAddress = address & mask;
                    var broadcast = networkAddress | ~mask;
                    var first = mask == uint.MaxValue ? networkAddress : networkAddress + 1;
                    var last = mask == uint.MaxValue ? broadcast : broadcast - 1;
                    var count = last >= first ? (long)((ulong)last - first + 1) : 0;
                    ranges.Add(new LocalNetworkRange(network.Name, unicast.Address.ToString(),
                        ToAddress(networkAddress).ToString(), ToAddress(broadcast).ToString(),
                        ToAddress(first).ToString(), ToAddress(last).ToString(),
                        System.Numerics.BitOperations.PopCount(mask), count));
                }
            }
            catch (NetworkInformationException) { }
        }
        return ranges;
    }

    public static async Task<NetworkDiscoveryResult> DiscoverAsync(string localAddress, int concurrency,
        IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!IPAddress.TryParse(localAddress, out var local) || local.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("local_address must be a local IPv4 address.", nameof(localAddress));
        concurrency = Math.Clamp(concurrency, 1, 256);
        var parsed = GetRanges().FirstOrDefault(range => string.Equals(range.LocalAddress, local.ToString(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("No active local interface matches local_address.", nameof(localAddress));
        if (parsed.AddressCount > MaximumAddresses)
            throw new ArgumentOutOfRangeException(nameof(localAddress), $"The selected subnet contains {parsed.AddressCount:N0} addresses; the MCP limit is {MaximumAddresses:N0}.");

        var first = ToUInt32(IPAddress.Parse(parsed.FirstHost));
        var last = ToUInt32(IPAddress.Parse(parsed.LastHost));
        var devices = new List<DiscoveredNetworkDevice>();
        var sync = new object();
        var scanned = 0;
        using var gate = new SemaphoreSlim(concurrency, concurrency);
        var tasks = new List<Task>();
        for (var current = first; ; current++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var address = ToAddress(current);
            tasks.Add(ProbeAsync(address, gate, cancellationToken, device =>
            {
                lock (sync) devices.Add(device);
            }, () =>
            {
                var count = Interlocked.Increment(ref scanned);
                if (count % 16 == 0 || count == parsed.AddressCount) progress?.Report(count);
            }));
            if (tasks.Count >= concurrency * 4)
            {
                await Task.WhenAll(tasks);
                tasks.Clear();
            }
            if (current == last || current == uint.MaxValue) break;
        }
        await Task.WhenAll(tasks);
        progress?.Report((int)Math.Min(int.MaxValue, parsed.AddressCount));
        var ordered = devices
            .DistinctBy(device => device.Address, StringComparer.OrdinalIgnoreCase)
            .OrderBy(device => ToUInt32(IPAddress.Parse(device.Address)))
            .ToArray();
        return new NetworkDiscoveryResult(parsed.LocalAddress, $"{parsed.FirstHost} – {parsed.LastHost}",
            scanned, ordered.Length, ordered);
    }

    private static async Task ProbeAsync(IPAddress address, SemaphoreSlim gate, CancellationToken cancellationToken,
        Action<DiscoveredNetworkDevice> add, Action scanned)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var latency = await TryPingAsync(address, cancellationToken);
            var mac = TryGetMac(address);
            scanned();
            if (latency is null && mac is null) return;
            var hostName = await TryResolveHostNameAsync(address, cancellationToken);
            add(new DiscoveredNetworkDevice(latency is null ? "arp" : "online", address.ToString(),
                hostName ?? "—", mac ?? "—", latency));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally { gate.Release(); }
    }

    private static async Task<int?> TryPingAsync(IPAddress address, CancellationToken cancellationToken)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(address, TimeSpan.FromMilliseconds(PingTimeoutMilliseconds), new byte[16], null, cancellationToken);
            return reply.Status == IPStatus.Success ? checked((int)Math.Min(int.MaxValue, reply.RoundtripTime)) : null;
        }
        catch (Exception ex) when (ex is PingException or SocketException) { return null; }
    }

    private static async Task<string?> TryResolveHostNameAsync(IPAddress address, CancellationToken cancellationToken)
    {
        try
        {
            var entry = await Dns.GetHostEntryAsync(address).WaitAsync(TimeSpan.FromMilliseconds(900), cancellationToken);
            return string.IsNullOrWhiteSpace(entry.HostName) ? null : entry.HostName;
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException or ArgumentException) { return null; }
    }

    private static string? TryGetMac(IPAddress address)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var mac = new byte[6];
            var length = mac.Length;
            return SendARP(ToUInt32(address), 0, mac, ref length) == 0 && length >= 6
                ? string.Join("-", mac.Take(6).Select(value => value.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)))
                : null;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { return null; }
    }

    private static uint ToUInt32(IPAddress address) => BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());
    private static IPAddress ToAddress(uint value) => new(new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value });

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int SendARP(uint destinationIp, uint sourceIp, byte[] macAddress, ref int physicalAddressLength);
}