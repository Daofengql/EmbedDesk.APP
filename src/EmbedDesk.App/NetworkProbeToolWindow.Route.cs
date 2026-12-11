using System.Collections.Specialized;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using EmbedDesk.App.Controls;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Diagnostics;
using EmbedDesk.Infrastructure.Networking;
using Microsoft.Web.WebView2.Core;

namespace EmbedDesk.App;

public partial class NetworkProbeToolWindow
{
    private readonly IpRouteInfoService _ipInfoService;
    private CancellationTokenSource? _lookupLifetime;
    private int _routeVersion;
    private bool _mapReady, _mapRequested, _mapResetPending = true;
    private Task? _mapInitialization;

    private void HopsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _routeVersion++;
        CancelRouteLookup();
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            _mapResetPending = true;
            LookupText.Text = "未查询";
        }
        UpdateAsPath();
        UpdateRouteControls();
        PostMap();
    }

    private void UpdateRouteControls()
    {
        var canQuery = !_closed && _lifetime is null && _lookupLifetime is null && Hops.Count > 0;
        LookupButton.IsEnabled = PreviewMapButton.IsEnabled = canQuery;
        CancelLookupButton.Visibility = _lookupLifetime is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateAsPath()
    {
        var segments = new List<string>();
        foreach (var hop in Hops)
        {
            var label = hop.AddressKind == RouteAddressKind.Private ? "内网" : hop.Asn.Length > 0 ? hop.Asn : "?";
            if (segments.Count == 0 || segments[^1] != label) segments.Add(label);
        }
        AsPathText.Text = segments.Count == 0 ? "尚无 AS 信息" : "AS 路径概览：" + string.Join(" → ", segments) + "  （? 为未知）";
    }

    private async void Lookup_Click(object sender, RoutedEventArgs e) => await LookupRouteAsync();

    private async void PreviewMap_Click(object sender, RoutedEventArgs e)
    {
        _mapRequested = true;
        RouteTabs.SelectedIndex = 2;
        await EnsureMapAsync();
        if (!_closed) await LookupRouteAsync();
    }

    private async void RouteTab_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != RouteTabs || RouteTabs.SelectedIndex != 2 || !_mapRequested || _closed) return;
        await EnsureMapAsync();
        PostMap();
    }

    private void CancelLookup_Click(object sender, RoutedEventArgs e) => CancelRouteLookup();
    private void CancelRouteLookup() => _lookupLifetime?.Cancel();

    private async Task LookupRouteAsync()
    {
        if (_lookupLifetime is not null || _lifetime is not null || _closed || Hops.Count == 0) return;
        using var lifetime = new CancellationTokenSource();
        _lookupLifetime = lifetime;
        var version = _routeVersion;
        var snapshot = Hops.ToArray();
        var groups = snapshot.Where(h => h.AddressKind == RouteAddressKind.Public && h.Info is null)
            .GroupBy(h => h.Address, StringComparer.Ordinal).ToArray();
        var failed = 0;
        UpdateRouteControls();
        _log?.Add("路由归属", $"按需查询 GeoJS：{groups.Length} 个公网 IP；内网及保留地址不提交");
        try
        {
            for (var i = 0; i < groups.Length; i++)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                var group = groups[i];
                LookupText.Text = $"GeoJS 查询 {i + 1}/{groups.Length} · {group.Key}";
                foreach (var hop in group) hop.SetLookup(null, "查询中…");
                try
                {
                    var info = await _ipInfoService.QueryAsync(IPAddress.Parse(group.Key), lifetime.Token);
                    lifetime.Token.ThrowIfCancellationRequested();
                    if (_closed || version != _routeVersion) return;
                    foreach (var hop in group) hop.SetLookup(info, "已查询");
                    _log?.Add("路由归属", $"{group.Key}：{info.AsnLabel} {info.AsName}；{info.Location}；{(info.HasCoordinates ? "有估算坐标" : "无可用坐标")}");
                }
                catch (Exception ex) when (ex is HttpRequestException or TimeoutException or JsonException or IOException)
                {
                    failed++;
                    var limited = ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests };
                    foreach (var hop in group) hop.SetLookup(null, limited ? "查询限流" : "查询失败");
                    _log?.Add("路由归属", $"{group.Key} 查询失败：{ex.Message}", TransportEventKind.Error);
                    if (limited)
                    {
                        LookupText.Text = "GeoJS 查询限流，请稍后重试；已取得的信息仍保留。";
                        return;
                    }
                }
                UpdateAsPath();
                PostMap();
            }
            var publicCount = snapshot.Count(h => h.AddressKind == RouteAddressKind.Public);
            LookupText.Text = $"AS {snapshot.Count(h => h.Asn.Length > 0)}/{publicCount} 跳 · 已定位 {snapshot.Count(h => h.Info?.HasCoordinates == true)} 跳" + (failed > 0 ? $" · {failed} 个 IP 查询失败，可重试" : string.Empty);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            if (!_closed && version == _routeVersion) LookupText.Text = "已取消查询，保留已取得的信息。";
            _log?.Add("路由归属", "查询已取消");
        }
        finally
        {
            foreach (var hop in snapshot.Where(h => h.LookupStatus == "查询中…")) hop.SetLookup(null, "未查询");
            _lookupLifetime = null;
            if (!_closed) { UpdateAsPath(); UpdateRouteControls(); PostMap(); }
        }
    }

    private Task EnsureMapAsync() => _mapInitialization ??= InitializeMapAsync();

    private async Task InitializeMapAsync()
    {
        try
        {
            MapHint.Text = "正在加载内嵌地图…";
            var environment = await CoreWebView2Environment.CreateAsync(null, AppDataPaths.TerminalDirectory);
            if (_closed) return;
            await RouteMap.EnsureCoreWebView2Async(environment);
            if (_closed) return;
            var core = RouteMap.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.SetVirtualHostNameToFolderMapping("route.local", RouteAssets.DirectoryPath, CoreWebView2HostResourceAccessKind.DenyCors);
            core.NavigationStarting += (_, args) => args.Cancel = args.Uri != "https://route.local/index.html";
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, args) =>
            {
                if (!Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Host != "route.local" ||
                    uri.AbsolutePath is not ("/index.html" or "/route.js" or "/route.css" or "/world.json"))
                    args.Response = environment.CreateWebResourceResponse(null, 403, "Blocked", string.Empty);
            };
            core.NavigationCompleted += (_, args) =>
            {
                if (_closed) return;
                _mapReady = args.IsSuccess;
                MapHintPanel.Visibility = args.IsSuccess ? Visibility.Collapsed : Visibility.Visible;
                InstallMapWebView2Button.Visibility = Visibility.Collapsed;
                if (!args.IsSuccess) MapHint.Text = $"地图加载失败：{args.WebErrorStatus}，可重新打开工具。";
                PostMap();
            };
            RouteMap.Visibility = Visibility.Visible;
            core.Navigate("https://route.local/index.html");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or WebView2RuntimeNotFoundException)
        {
            if (_closed) return;
            var missing = ex is WebView2RuntimeNotFoundException || !PrerequisiteInstallerService.ProbeWebView2Runtime().IsInstalled;
            MapHint.Text = missing
                ? "未检测到 WebView2 运行环境，地图暂不可用；仍可使用跳点列表与路径拓扑，或自动安装 WebView2。"
                : $"地图不可用：{ex.Message}；仍可使用跳点列表与路径拓扑。";
            MapHintPanel.Visibility = Visibility.Visible;
            InstallMapWebView2Button.Visibility = missing ? Visibility.Visible : Visibility.Collapsed;
            RouteMap.Visibility = Visibility.Collapsed;
            _log?.Add("路由地图", MapHint.Text, TransportEventKind.Error);
        }
    }

    private void InstallMapWebView2_Click(object sender, RoutedEventArgs e)
    {
        var result = PrerequisiteInstallWindow.ShowAndInstall(this, new PrerequisiteInstallerService(), PrerequisiteKind.WebView2Runtime, startImmediately: true);
        if (result?.Succeeded == true && !result.NeedsRestart)
        {
            InstallMapWebView2Button.Visibility = Visibility.Collapsed;
            _mapInitialization = InitializeMapAsync();
        }
    }

    private void PostMap()
    {
        if (!_mapReady || _closed) return;
        var payload = new
        {
            reset = _mapResetPending,
            hops = Hops.Select(h => new { hop = h.Hop, address = h.Address, asn = h.Asn, asName = h.AsName,
                location = h.Location, latency = h.Latency, status = h.Status, latitude = h.Info?.Latitude,
                longitude = h.Info?.Longitude, accuracyKm = h.Info?.AccuracyKm })
        };
        RouteMap.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload));
        _mapResetPending = false;
    }
}
