using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Networking;
using Microsoft.Web.WebView2.Wpf;

namespace EmbedDesk.App.SmokeTests;

internal static class DiagnosticsRouteChecks
{
    internal static async Task RunAsync(MainWindowViewModel model)
    {
        await CheckMetadataAsync();
        await CheckLogsAsync(model);
        await CheckRouteWindowAsync(model);
        await CheckStaleLookupAsync();
    }

    private static async Task CheckMetadataAsync()
    {
        using var handler = new MetadataHandler();
        using var client = new HttpClient(handler);
        var service = new IpRouteInfoService(client);
        foreach (var ip in new[] { "10.0.0.1", "172.16.2.3", "192.168.1.1", "100.64.1.2", "127.0.0.1", "169.254.1.1", "::1", "fe80::1", "fc00::1", "::ffff:192.168.1.1" })
        {
            Require(IpRouteInfoService.Classify(IPAddress.Parse(ip)) == RouteAddressKind.Private, $"Local address classified: {ip}");
            await ThrowsAsync<ArgumentException>(() => service.QueryAsync(IPAddress.Parse(ip)));
        }
        foreach (var ip in new[] { "0.0.0.0", "192.0.0.1", "192.0.2.1", "198.18.0.1", "198.51.100.1", "203.0.113.1", "224.1.1.1", "255.255.255.255", "::", "ff02::1", "2001:db8::1", "3fff::1" })
        {
            Require(IpRouteInfoService.Classify(IPAddress.Parse(ip)) == RouteAddressKind.Reserved, $"Reserved address classified: {ip}");
            await ThrowsAsync<ArgumentException>(() => service.QueryAsync(IPAddress.Parse(ip)));
        }
        Require(handler.Count == 0, "No local or reserved IP is sent to the provider");
        var info = await service.QueryAsync(IPAddress.Parse("1.1.1.1"));
        Require(info.AsnLabel == "AS13335" && info.AsName == "Cloudflare, Inc." && !info.HasCoordinates,
            "AS information survives a valid response with nil coordinates");
        await service.QueryAsync(IPAddress.Parse("1.1.1.1"));
        Require(handler.Count == 1, "Repeated hop IPs use the bounded metadata cache");
        var ipv6 = await service.QueryAsync(IPAddress.Parse("2606:4700:4700::1111"));
        Require(ipv6.AsnLabel == "AS13335", "Public IPv6 can be queried without changing its address");

        await RejectAsync("{\"ip\":\"8.8.8.8\",\"asn\":15169}", typeof(InvalidDataException));
        await RejectAsync("{invalid", typeof(JsonException));
        await RejectAsync(new string('x', 65537), typeof(InvalidDataException));
        using (var invalidHandler = new MetadataHandler { Body = "{\"ip\":\"1.1.1.1\",\"asn\":64512,\"organization_name\":\"Unknown\",\"latitude\":\"999\",\"longitude\":\"NaN\"}" })
        using (var invalidClient = new HttpClient(invalidHandler))
        {
            var invalid = await new IpRouteInfoService(invalidClient).QueryAsync(IPAddress.Parse("1.1.1.1"));
            Require(invalid.Asn is null && invalid.AsName == "" && !invalid.HasCoordinates, "Unknown AS and invalid coordinates remain unknown");
        }
        using (var limitHandler = new MetadataHandler { Status = HttpStatusCode.TooManyRequests })
        using (var limitClient = new HttpClient(limitHandler))
        {
            try { await new IpRouteInfoService(limitClient).QueryAsync(IPAddress.Parse("1.1.1.1")); throw new InvalidOperationException("Expected limit"); }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            { Require(limitHandler.Count == 1, "Provider rate limiting does not trigger a retry loop"); }
        }
        using (var slow = new MetadataHandler { Slow = true })
        using (var slowClient = new HttpClient(slow))
        using (var cancel = new CancellationTokenSource(60))
        {
            await ThrowsAsync<OperationCanceledException>(() => new IpRouteInfoService(slowClient).QueryAsync(IPAddress.Parse("1.1.1.1"), cancel.Token));
            Require(slow.Count == 1, "Cancellation interrupts the pending public query");
        }

        static async Task RejectAsync(string body, Type expected)
        {
            using var handler = new MetadataHandler { Body = body };
            using var client = new HttpClient(handler);
            try { await new IpRouteInfoService(client).QueryAsync(IPAddress.Parse("1.1.1.1")); throw new InvalidOperationException("Expected invalid response"); }
            catch (Exception ex) when (expected.IsInstanceOfType(ex)) { Console.WriteLine($"PASS Rejects {expected.Name} metadata"); }
        }
    }

    private static async Task CheckLogsAsync(MainWindowViewModel model)
    {
        model.Logs.Clear();
        var sink = (IAppLogSink)model;
        sink.Add("远程", "Connecting HOST:22", TransportEventKind.StateChanged);
        sink.Add("远程握手", "SSH 认证成功，正在打开终端", TransportEventKind.Connected);
        sink.Add("路由追踪", "第 1 跳：内网地址；TTL 到期");
        sink.Add("连接中心", "authorization: Bearer SAMPLE-BEARER password=sample-password {\"access_token\":\"sample-json\"} ssh://user:sample-url@HOST", TransportEventKind.Error);
        var redacted = model.Logs[0].Message;
        Require(!redacted.Contains("SAMPLE-BEARER") && !redacted.Contains("sample-password") && !redacted.Contains("sample-json") && !redacted.Contains("sample-url"),
            "Runtime logs mask common bearer, key/value, JSON and URL credentials before display/export");
        var window = new LogWindow { DataContext = model };
        window.Show();
        try
        {
            var grid = (DataGrid)window.FindName("LogGrid");
            var search = (TextBox)window.FindName("SearchBox");
            search.Text = "ssh";
            Require(grid.Items.Count == 2, "Case-insensitive search filters the whole log text");
            search.Clear();
            ((ComboBox)window.FindName("CategoryBox")).SelectedItem = "远程";
            Require(grid.Items.Count == 1, "Module filter isolates remote session events");
            ((ComboBox)window.FindName("CategoryBox")).SelectedIndex = 0;
            ((ComboBox)window.FindName("KindBox")).SelectedItem = "错误";
            Require(grid.Items.Count == 1 && !window.ExportText().Contains("sample-json"), "Export follows filters and preserves redaction");
            ((ComboBox)window.FindName("KindBox")).SelectedIndex = 0;
            Click(window, "PauseButton");
            sink.Add("路由追踪", "停止：已到达目标");
            Require(grid.Items.Count == 4 && model.Logs.Count == 5, "Pause freezes display while logs continue recording");
            Click(window, "PauseButton");
            Require(grid.Items.Count == 5, "Resume catches up with live logs");
            grid.SelectedIndex = 1;
            Require(((TextBox)window.FindName("DetailsBox")).Text == ((LogEntryViewModel)grid.SelectedItem).FullText, "Selected log exposes full timestamp and message details");
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-logs-detailed.png");
            window.Width = window.MinWidth; window.Height = window.MinHeight; window.UpdateLayout();
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-logs-min.png");
            Require(grid.ActualHeight > 140 && ((TextBox)window.FindName("DetailsBox")).ActualHeight >= 70, "Minimum log size preserves table and detail space");
            for (var i = 0; i < 1005; i++) sink.Add("测试", $"event {i}");
            Require(model.Logs.Count == 1000 && grid.Items.Count == 1000, "Logs remain bounded at one thousand records");
            Click(window, "PauseButton");
            Click(window, "ClearButton");
            Require(grid.Items.Count == 0 && model.Logs.Count == 0, "Clear empties the backing log and paused snapshot");
        }
        finally { window.Close(); }
    }

    private static async Task CheckRouteWindowAsync(MainWindowViewModel model)
    {
        using var handler = new MetadataHandler();
        using var client = new HttpClient(handler);
        var window = new NetworkProbeToolWindow(log: model, routeInfo: new IpRouteInfoService(client));
        window.Show();
        try
        {
            ((ComboBox)window.FindName("ModeBox")).SelectedIndex = 2;
            ((CheckBox)window.FindName("ResolveNamesBox")).IsChecked = false;
            Click(window, "StartButton");
            await UntilAsync(() => ((Button)window.FindName("StartButton")).IsEnabled);
            Require(window.Hops.Count == 1 && window.Hops[0].Status == "到达目标", "Real traceroute reaches loopback");
            Require(model.Logs.Any(l => l.Category == "路由追踪" && l.Message.Contains("第 1 跳")), "Trace steps reach the shared runtime log");
            Require(window.Hops[0].Location == "内网地址" && window.Hops[0].Asn == "" && window.Hops[0].AsName == "", "Local hops display 内网地址 with empty AS columns");
            Click(window, "LookupButton");
            await UntilAsync(() => ((Button)window.FindName("LookupButton")).IsEnabled);
            Require(handler.Count == 0, "Querying a local-only route performs no HTTP request");
            Require(((WebView2)window.FindName("RouteMap")).CoreWebView2 is null, "ASN queries do not initialize the optional map");

            // Synthetic public metadata and route order; never probe these public targets.
            window.Hops.Clear();
            window.Hops.Add(new(1, "192.168.10.1", "gateway", "0.5 ms", "TTL 到期"));
            window.Hops.Add(new(2, "*", "—", "*", "超时"));
            window.Hops.Add(new(3, "1.1.1.1", "example-edge", "15.0 ms", "TTL 到期"));
            window.Hops.Add(new(4, "8.8.8.8", "example-transit", "40.0 ms", "TTL 到期"));
            window.Hops.Add(new(5, "9.9.9.9", "example-peer", "130.0 ms", "TTL 到期"));
            window.Hops.Add(new(6, "8.8.4.4", "example-peer-2", "132.0 ms", "TTL 到期"));
            window.Hops.Add(new(7, "*", "—", "*", "超时"));
            window.Hops.Add(new(8, "208.67.222.222", "example-exit", "180.0 ms", "TTL 到期"));
            window.Hops.Add(new(9, "8.8.8.8", "example-destination", "190.0 ms", "到达目标"));
            Click(window, "LookupButton");
            await UntilAsync(() => ((Button)window.FindName("LookupButton")).IsEnabled);
            Require(handler.Count == 5 && window.Hops.Count == 9, "Lookups deduplicate IPs while retaining every TTL, timeout and repeated hop");
            Require(window.Hops[2].Asn == "AS13335" && window.Hops[2].MapStatus == "无可用坐标", "The route UI keeps an ASN when geolocation is unavailable");
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-route-asn.png");
            ((TabControl)window.FindName("RouteTabs")).SelectedIndex = 1;
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-route-topology.png");
            Require(((TextBlock)window.FindName("AsPathText")).Text.Contains("内网 → ? → AS13335"), "AS overview preserves unknown gaps");
            window.Width = window.MinWidth; window.Height = window.MinHeight; window.UpdateLayout();
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-route-topology-min.png");
            ((TabControl)window.FindName("RouteTabs")).SelectedIndex = 0;
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-route-asn-min.png");
            Require(((DataGrid)window.FindName("TraceResults")).ActualHeight > 130, "Minimum trace size keeps a usable hop table");
            window.Width = 1160; window.Height = 780;
            Click(window, "PreviewMapButton");
            var browser = (WebView2)window.FindName("RouteMap");
            await UntilAsync(async () => browser.CoreWebView2 is not null && await browser.ExecuteScriptAsync("document.body.dataset.ready === 'true' && document.querySelectorAll('.pin').length === 3") == "true");
            Require(handler.Count == 5, "Opening the map reuses metadata without additional public queries");
            Require(await browser.ExecuteScriptAsync("document.querySelectorAll('#land path').length") == "288", "Single-EXE resources include the complete offline country background");
            Require(await browser.ExecuteScriptAsync("document.querySelectorAll('#lines path.gap').length") == "1", "Missing geolocations use a dashed route segment");
            Require(await browser.ExecuteScriptAsync("Array.from(document.querySelectorAll('#lines path')).some(p => p.getAttribute('d').split('M').length > 2)") == "true", "Antimeridian crossings split at the world edges");
            Require((await browser.ExecuteScriptAsync("document.querySelector('#markers').textContent")).Contains("5,6"), "Overlapping coordinates expose all hop numbers");
            await browser.ExecuteScriptAsync("document.querySelector('.pin').dispatchEvent(new MouseEvent('click'));document.getElementById('plus').click()");
            Require(await browser.ExecuteScriptAsync("document.getElementById('details').hidden") == "false", "Map markers reveal AS and location details");
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-route-map.png");
            window.Width = window.MinWidth; window.Height = window.MinHeight;
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-route-map-min.png");
            // Data must remain text, even when a public metadata provider returns HTML-looking strings.
            window.Hops[3].SetLookup(window.Hops[3].Info! with { AsName = "<img src=x onerror=alert(1)>" }, "已查询");
            ((TabControl)window.FindName("RouteTabs")).SelectedIndex = 1;
            ((TabControl)window.FindName("RouteTabs")).SelectedIndex = 2;
            await Task.Delay(100);
            Require(await browser.ExecuteScriptAsync("document.querySelectorAll('img').length") == "0", "Provider strings cannot create HTML elements");
            ((TabControl)window.FindName("RouteTabs")).SelectedIndex = 0;
            Click(window, "StartButton");
            await UntilAsync(() => ((Button)window.FindName("StartButton")).IsEnabled);
            await Task.Delay(100);
            Require(window.Hops.Count == 1 && window.Hops[0].Asn == "" && await browser.ExecuteScriptAsync("document.querySelectorAll('.pin').length") == "0", "A new trace clears metadata and map nodes from the old route");
        }
        finally { window.Close(); }
    }

    private static async Task CheckStaleLookupAsync()
    {
        using var handler = new MetadataHandler { Slow = true };
        using var client = new HttpClient(handler);
        var window = new NetworkProbeToolWindow(NetworkProbeToolMode.Traceroute, routeInfo: new IpRouteInfoService(client));
        window.Show();
        try
        {
            window.Hops.Add(new(1, "1.1.1.1", "—", "10 ms", "TTL 到期"));
            var previous = window.Hops[0];
            Click(window, "LookupButton");
            await UntilAsync(() => handler.Count == 1);
            Click(window, "StartButton");
            await UntilAsync(() => ((Button)window.FindName("StartButton")).IsEnabled && ((Button)window.FindName("LookupButton")).IsEnabled);
            Require(previous.Info is null && window.Hops.Count == 1 && window.Hops[0].Address == "127.0.0.1" && window.Hops[0].Asn == "", "Starting a new trace cancels the older metadata query without contaminating the result");
            window.Hops.Clear();
            window.Hops.Add(new(1, "1.1.1.1", "—", "10 ms", "TTL 到期"));
            Click(window, "LookupButton");
            await UntilAsync(() => handler.Count == 2);
            Click(window, "CancelLookupButton");
            await UntilAsync(() => ((Button)window.FindName("LookupButton")).IsEnabled);
            Require(((TextBlock)window.FindName("LookupText")).Text.Contains("已取消"), "Explicit query cancellation restores actions");
            Click(window, "LookupButton");
            await UntilAsync(() => handler.Count == 3);
            window.Close();
            await Task.Delay(100);
            Require(window.Hops[0].Info is null, "Closing the route window cancels the pending metadata request");
        }
        finally { if (window.IsVisible) window.Close(); }
    }

    private static void Click(Window window, string name) => ((Button)window.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static Task UntilAsync(Func<bool> predicate) => UntilAsync(() => Task.FromResult(predicate()));
    private static async Task UntilAsync(Func<Task<bool>> predicate)
    {
        var end = DateTime.UtcNow.AddSeconds(12);
        while (!await predicate()) { if (DateTime.UtcNow > end) throw new TimeoutException("Diagnostics UI did not settle"); await Task.Delay(40); }
    }
    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); throw new InvalidOperationException($"Expected {typeof(T).Name}"); }
        catch (T) { }
    }
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }

    private sealed class MetadataHandler : HttpMessageHandler
    {
        internal int Count { get; private set; }
        internal string? Body { get; init; }
        internal HttpStatusCode Status { get; init; } = HttpStatusCode.OK;
        internal bool Slow { get; init; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Count++;
            if (Slow) await Task.Delay(5000, token);
            var ip = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath.Split('/')[4].Replace(".json", "", StringComparison.Ordinal));
            var coordinate = ip switch { "8.8.8.8" => new[] { "51.50", "-0.12" }, "9.9.9.9" or "8.8.4.4" => new[] { "35.68", "139.69" }, "208.67.222.222" => new[] { "37.77", "-122.42" }, _ => new[] { "nil", "nil" } };
            var json = Body ?? JsonSerializer.Serialize(new { ip, asn = ip is "1.1.1.1" or "2606:4700:4700::1111" ? 13335 : ip == "208.67.222.222" ? 36692 : 15169,
                organization_name = ip == "1.1.1.1" ? "Cloudflare, Inc." : "Example transit (test)", country = "示例国家", city = "示例城市", latitude = coordinate[0], longitude = coordinate[1], accuracy = 20 });
            return new HttpResponseMessage(Status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
