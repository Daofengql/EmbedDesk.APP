using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using EmbedDesk.Infrastructure.Networking;

namespace EmbedDesk.App;

public sealed class TracerouteHop(int hop, string address, string hostName, string latency, string status) : ObservableObject
{
    private IpRouteInfo? _info;
    private string _lookupStatus = "未查询";
    public int Hop { get; } = hop;
    public string Address { get; } = address;
    public string HostName { get; } = hostName;
    public string Latency { get; } = latency;
    public string Status { get; } = status;
    public RouteAddressKind? AddressKind { get; } = IPAddress.TryParse(address, out var ip) ? IpRouteInfoService.Classify(ip) : null;
    public IpRouteInfo? Info => _info;
    public string Asn => _info?.AsnLabel ?? string.Empty;
    public string AsName => _info?.AsName ?? string.Empty;
    public string Location => AddressKind switch
    {
        RouteAddressKind.Private => "内网地址", RouteAddressKind.Reserved => "保留地址", null => "无响应",
        _ => _info is null ? _lookupStatus : _info.Location.Length > 0 ? _info.Location : "未提供位置"
    };
    public string LookupStatus => _lookupStatus;
    public string MapStatus => AddressKind is not RouteAddressKind.Public ? Location : _info is null ? _lookupStatus : _info.HasCoordinates ? "已定位（估算）" : "无可用坐标";
    public string TopologyTitle => $"{Hop:00}   {Address}";
    public string TopologyInfo => string.Join(" · ", new[] { Asn, AsName, Location }.Where(s => s.Length > 0));
    public string TopologyState => $"{Latency}  ·  {Status}";

    internal void SetLookup(IpRouteInfo? info, string status)
    {
        _info = info;
        _lookupStatus = status;
        foreach (var name in new[] { nameof(Info), nameof(Asn), nameof(AsName), nameof(Location), nameof(LookupStatus), nameof(MapStatus), nameof(TopologyInfo) })
            OnPropertyChanged(name);
    }
}
