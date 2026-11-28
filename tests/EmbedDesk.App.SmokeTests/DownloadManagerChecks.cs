using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using EmbedDesk.App.Controls;
using EmbedDesk.Infrastructure.Networking;

namespace EmbedDesk.App.SmokeTests;

internal static class DownloadManagerChecks
{
    internal static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "EmbedDesk-Download-Smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await using var server = new DownloadServer();
        await CheckRangesAsync(server, Path.Combine(root, "ranges"));
        await CheckFallbackAsync(server, Path.Combine(root, "fallback"));
        await CheckFailuresAsync(server, Path.Combine(root, "failures"));
        await CheckListAsync(server, Path.Combine(root, "list"));
        await CheckPauseAsync(server, Path.Combine(root, "pause"));
        await CheckCancelAsync(server, Path.Combine(root, "cancel"));
        await CheckWindowAsync(server, Path.Combine(root, "ui"));
        CheckPreferences(Path.Combine(root, "settings"));
    }

    private static async Task CheckRangesAsync(DownloadServer server, string directory)
    {
        Directory.CreateDirectory(directory);
        var existing = Path.Combine(directory, "payload.bin");
        await File.WriteAllTextAsync(existing, "existing-user-file");
        await using var manager = new HttpDownloadManager(2);
        manager.Add([server.Address("range/payload.bin")], directory, 4);
        await Finished(manager);
        var item = manager.Snapshot().Single();
        Require(item.Status == HttpDownloadStatus.Completed && item.Mode == "4 路分段" && server.PeakRanges >= 2, "Real HTTP byte ranges transfer concurrently");
        await Matches(item, server.Data);
        Require(await File.ReadAllTextAsync(existing) == "existing-user-file" && item.Destination != existing, "Completion never overwrites an existing user file");
        Require(!Directory.EnumerateFiles(directory, "*.part").Any(), "Only the complete file is published, without leftover parts");

        manager.Add([server.Address("range/..%2F..%2Fsafe.bin")], directory, 1);
        await Finished(manager);
        var sanitized = manager.Snapshot().Last();
        Require(sanitized.Status == HttpDownloadStatus.Completed && Path.GetDirectoryName(sanitized.Destination) == directory, "URL filenames cannot escape the chosen directory");
    }

    private static async Task CheckFallbackAsync(DownloadServer server, string directory)
    {
        await using var manager = new HttpDownloadManager(3);
        manager.Add(new[] { "plain", "no-version", "bad-range", "ignored-range", "changed-ranges", "unknown", "empty" }.Select(p => server.Address(p + "/" + p + ".bin")), directory, 4);
        await Finished(manager);
        foreach (var item in manager.Snapshot())
        {
            Require(item.Status == HttpDownloadStatus.Completed && item.Mode.Contains("普通下载", StringComparison.Ordinal), "Range fallback completes: " + item.Name);
            await Matches(item, item.Name.StartsWith("empty", StringComparison.Ordinal) ? [] : item.Name.StartsWith("changed", StringComparison.Ordinal) ? server.ChangedData : server.Data);
        }
        Require(server.Requests.Any(r => r.Path.StartsWith("/bad-range/", StringComparison.Ordinal) && r.From is null)
            && server.Requests.Any(r => r.Path.StartsWith("/ignored-range/", StringComparison.Ordinal) && r.From is null), "Invalid or ignored ranges are discarded before a fresh full GET");
    }

    private static async Task CheckFailuresAsync(DownloadServer server, string directory)
    {
        await using var manager = new HttpDownloadManager(3);
        manager.Add([server.Address("error/server-error.bin")], directory, 4);
        manager.Add([server.Address("short/truncated.bin")], directory, 1);
        manager.Add([server.Address("range/independent.bin")], directory, 4);
        await Finished(manager);
        var snapshots = manager.Snapshot();
        Require(snapshots[0].Status == HttpDownloadStatus.Failed && snapshots[1].Status == HttpDownloadStatus.Failed
            && snapshots[2].Status == HttpDownloadStatus.Completed, "Transport/server failures stay failed without stopping independent files");
        Require(!File.Exists(snapshots[0].Destination) && !File.Exists(snapshots[1].Destination)
            && !server.Requests.Any(r => r.Path.StartsWith("/error/", StringComparison.Ordinal) && r.From is null), "A server error is not misreported as range fallback or a successful file");
        manager.ClearFinished();
        Require(manager.Snapshot().Count == 0 && !Directory.EnumerateFiles(directory, "*.part").Any(), "Clearing failed tasks removes their unpublished temporary files");
    }

    private static async Task CheckListAsync(DownloadServer server, string directory)
    {
        await using var manager = new HttpDownloadManager(2);
        manager.Add(Enumerable.Range(0, 5).Select(i => server.Address($"list/item-{i}.bin")), directory, 1);
        await Finished(manager);
        Require(server.PeakListFiles == 2 && manager.Snapshot().All(s => s.Status == HttpDownloadStatus.Completed), "The list runs two files concurrently and queues the remaining files");
        Require(server.Requests.Where(r => r.Path.StartsWith("/list/", StringComparison.Ordinal)).All(r => r.From is null), "Manual single-connection mode issues no range requests");
        foreach (var item in manager.Snapshot()) await Matches(item, server.Data);
    }

    private static async Task CheckPauseAsync(DownloadServer server, string directory)
    {
        await using var manager = new HttpDownloadManager(1);
        var id = manager.Add([server.Address("resume/resume.bin")], directory, 2).Single();
        await Until(() => manager.Snapshot().Single().Downloaded > 64 * 1024);
        manager.Pause(id);
        await Until(() => manager.Snapshot().Single().Status == HttpDownloadStatus.Paused);
        var paused = manager.Snapshot().Single().Downloaded;
        await Task.Delay(80);
        Require(manager.Snapshot().Single().Downloaded == paused && !File.Exists(manager.Snapshot().Single().Destination), "Pause joins all range writers and keeps the incomplete file unpublished");
        manager.Resume(id);
        await Finished(manager);
        await Matches(manager.Snapshot().Single(), server.Data);
        Require(server.Requests.Any(r => r.Path == "/resume/resume.bin" && r.From > 0 && r.From % (server.Data.Length / 2) != 0 && r.IfRange == "\"v1\""), "Continue resumes incomplete ranges using If-Range after revalidation");

        var changedId = manager.Add([server.Address("version/version.bin")], directory, 2).Single();
        await Until(() => manager.Snapshot().Last().Downloaded > 64 * 1024);
        manager.Pause(changedId);
        await Until(() => manager.Snapshot().Last().Status == HttpDownloadStatus.Paused);
        server.Version = 2;
        manager.Resume(changedId);
        await Finished(manager);
        await Matches(manager.Snapshot().Last(), server.ChangedData);
        Require(manager.Snapshot().Last().Status == HttpDownloadStatus.Completed, "A changed ETag restarts the file without mixing versions");
    }

    private static async Task CheckCancelAsync(DownloadServer server, string directory)
    {
        await using (var manager = new HttpDownloadManager(1))
        {
            var ids = manager.Add(Enumerable.Range(0, 3).Select(i => server.Address($"cancel/cancel-{i}.bin")), directory, 1);
            manager.Cancel(ids[1]);
            await Until(() => manager.Snapshot()[0].Downloaded > 64 * 1024);
            manager.Cancel(ids[0]);
            await Finished(manager);
            var items = manager.Snapshot();
            Require(items[0].Status == HttpDownloadStatus.Canceled && items[1].Status == HttpDownloadStatus.Canceled
                && items[2].Status == HttpDownloadStatus.Completed && !Directory.EnumerateFiles(directory, "*.part").Any(), "Canceling active and queued downloads frees the slot and removes partial data");
        }
        var closing = new HttpDownloadManager(1);
        closing.Add([server.Address("stall/stalled.bin"), server.Address("range/not-started.bin")], directory, 4);
        await Until(() => server.Requests.Any(r => r.Path == "/stall/stalled.bin"));
        var elapsed = Stopwatch.StartNew();
        await closing.DisposeAsync();
        await closing.DisposeAsync();
        Require(elapsed.Elapsed < TimeSpan.FromSeconds(3) && closing.Snapshot().All(s => s.Status == HttpDownloadStatus.Canceled)
            && !Directory.EnumerateFiles(directory, "*.part").Any(), "Shutdown cancels a stalled response, joins workers and is safe to repeat");
    }

    private static async Task CheckWindowAsync(DownloadServer server, string directory)
    {
        DownloadToolPreferences? saved = null;
        var window = new DownloadManagerWindow(new DownloadToolPreferences { Directory = directory, Concurrency = 2, Connections = 4 }, p => saved = p);
        window.Show();
        try
        {
            var urls = (TextBox)window.FindName("UrlsBox");
            var list = (ListBox)window.FindName("DownloadList");
            urls.Text = server.Address("ui/firmware-image-with-a-long-name.bin") + "\r\n" + server.Address("ui/sdk-archive.bin") + "\n" + server.Address("ui/source-archive.bin");
            Click("AddButton");
            Require(list.Items.Count == 3 && urls.Text.Length == 0, "The window accepts a multiline list and adds independent tasks");
            Click("PauseAllButton");
            await Until(() => list.Items.Cast<object>().All(i => Status(i) == HttpDownloadStatus.Paused));
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-downloads-default.png");
            window.Width = window.MinWidth; window.Height = window.MinHeight;
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-downloads-minimum.png");
            var content = (FrameworkElement)window.Content;
            var status = (TextBlock)window.FindName("DetailText");
            Require(list.ActualHeight >= 120 && status.TransformToAncestor(content).Transform(new Point(0, status.ActualHeight)).Y <= content.ActualHeight + 1,
                "The download list, options and status fit the minimum window size");
            window.Close();
            Require(!window.IsVisible, "Closing an unfinished download window keeps the same queue in the background");
            window.RestoreFromBackground();
            Click("ResumeAllButton");
            await Until(() => list.Items.Cast<object>().All(i => Status(i) == HttpDownloadStatus.Completed));
            Require(((TextBlock)window.FindName("SummaryText")).Text.Contains("完成 3", StringComparison.Ordinal), "The queue summary counts completed downloads");
            Require(saved is { Concurrency: 2, Connections: 4 } && saved.Directory == directory, "Directory and concurrency preferences are saved without download URLs");
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-downloads-complete.png");
        }
        finally { await window.ShutdownAsync(); window.Close(); }
        void Click(string name) => ((Button)window.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static HttpDownloadStatus Status(object row) => (HttpDownloadStatus)TypeDescriptor.GetProperties(row)["Status"]!.GetValue(row)!;
    }

    private static void CheckPreferences(string directory)
    {
        using var settings = new AppSettingsStore(directory);
        settings.SaveDownloadToolPreferences(new DownloadToolPreferences { Directory = "download-folder", Concurrency = 6, Connections = 16 });
        settings.SaveNow();
        using var reloaded = new AppSettingsStore(directory);
        Require(reloaded.GetNetworkToolPreferences().Downloads is { Directory: "download-folder", Concurrency: 6, Connections: 16 }, "Download preferences survive restarting the settings store");
        settings.SaveDownloadToolPreferences(new DownloadToolPreferences { Concurrency = 500, Connections = 500 });
        Require(settings.GetNetworkToolPreferences().Downloads is { Concurrency: 3, Connections: 8 }, "Invalid saved concurrency settings are normalized");
    }

    private static async Task Matches(HttpDownloadSnapshot item, byte[] expected)
    {
        if (item.Status != HttpDownloadStatus.Completed || !(await File.ReadAllBytesAsync(item.Destination)).AsSpan().SequenceEqual(expected))
            throw new InvalidOperationException("Downloaded file does not match fixture: " + item.Name + " / " + item.Detail);
    }
    private static Task Finished(HttpDownloadManager manager) => Until(() => manager.Snapshot().All(s => s.Status is HttpDownloadStatus.Completed or HttpDownloadStatus.Failed or HttpDownloadStatus.Canceled));
    private static async Task Until(Func<bool> ready)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!ready()) await Task.Delay(15, stop.Token);
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }

    internal sealed class DownloadServer : IAsyncDisposable
    {
        internal sealed record Request(string Path, long? From, string? IfRange);
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentBag<Task> _clients = [];
        private readonly Task _accept;
        private int _activeRanges, _peakRanges, _activeListFiles, _peakListFiles;
        internal int Version = 1;
        internal int PeakRanges => Volatile.Read(ref _peakRanges);
        internal int PeakListFiles => Volatile.Read(ref _peakListFiles);
        internal ConcurrentQueue<Request> Requests { get; } = new();
        internal byte[] Data { get; } = Enumerable.Range(0, 2 * 1024 * 1024).Select(i => (byte)((i * 31) ^ (i >> 7))).ToArray();
        internal byte[] ChangedData { get; }
        internal DownloadServer() { ChangedData = Data.Select(b => (byte)(b ^ 0x5a)).ToArray(); _listener.Start(); _accept = AcceptAsync(); }
        internal Uri Address(string path) => new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/{path}");

        private async Task AcceptAsync()
        {
            try
            {
                while (true) { var client = await _listener.AcceptTcpClientAsync(_stop.Token); _clients.Add(ServeAsync(client)); }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                var rangeCounted = false; var listCounted = false;
                try
                {
                    var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, leaveOpen: true);
                    var first = await reader.ReadLineAsync(_stop.Token) ?? throw new IOException();
                    var path = first.Split(' ')[1];
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (var i = 0; i < 100; i++)
                    {
                        var line = await reader.ReadLineAsync(_stop.Token);
                        if (string.IsNullOrEmpty(line)) break;
                        var colon = line.IndexOf(':');
                        if (colon > 0) headers[line[..colon]] = line[(colon + 1)..].Trim();
                    }
                    long? from = null, to = null;
                    if (headers.TryGetValue("Range", out var range))
                    {
                        var values = range[6..].Split('-');
                        from = long.Parse(values[0], CultureInfo.InvariantCulture); to = long.Parse(values[1], CultureInfo.InvariantCulture);
                    }
                    headers.TryGetValue("If-Range", out var ifRange);
                    Requests.Enqueue(new(path, from, ifRange));
                    var probe = from == 0 && to == 0;
                    var behavior = path.Split('/')[1];
                    var version = behavior == "version" ? Volatile.Read(ref Version) : behavior == "changed-ranges" && !probe ? 2 : 1;
                    var data = version == 2 ? ChangedData : Data;
                    if (behavior == "empty") data = [];
                    var tag = $"\"v{version}\"";
                    var partial = from is not null && behavior is not ("plain" or "unknown" or "empty" or "stall")
                        && (behavior != "ignored-range" || probe) && (ifRange is null || ifRange == tag);
                    var error = behavior == "error" && !probe;
                    var start = partial ? (int)from!.Value : 0;
                    var length = partial ? checked((int)(to!.Value - from!.Value + 1)) : data.Length;
                    var response = new StringBuilder($"HTTP/1.1 {(error ? "503 Service Unavailable" : partial ? "206 Partial Content" : "200 OK")}\r\nConnection: close\r\nContent-Type: application/octet-stream\r\n");
                    if (behavior != "unknown") response.Append("Content-Length: ").Append(error ? 0 : behavior == "short" ? length + 128 : length).Append("\r\n");
                    if (behavior != "no-version") response.Append("ETag: ").Append(tag).Append("\r\n");
                    if (partial) response.Append($"Content-Range: bytes {(behavior == "bad-range" && !probe ? start + 1 : start)}-{start + length - 1}/{data.Length}\r\n");
                    response.Append("\r\n");
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(response.ToString()), _stop.Token);
                    if (error) return;
                    if (behavior == "stall") { await Task.Delay(Timeout.Infinite, _stop.Token); return; }
                    if (partial && !probe) { rangeCounted = true; Peak(ref _peakRanges, Interlocked.Increment(ref _activeRanges)); }
                    if (behavior == "list") { listCounted = true; Peak(ref _peakListFiles, Interlocked.Increment(ref _activeListFiles)); }
                    if (behavior == "short") length /= 2;
                    for (var offset = 0; offset < length;)
                    {
                        var count = Math.Min(16 * 1024, length - offset);
                        await stream.WriteAsync(data.AsMemory(start + offset, count), _stop.Token);
                        offset += count;
                        if (!probe && offset < length) await Task.Delay(behavior is "resume" or "version" or "ui" ? 12 : 3, _stop.Token);
                    }
                }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
                finally
                {
                    if (rangeCounted) Interlocked.Decrement(ref _activeRanges);
                    if (listCounted) Interlocked.Decrement(ref _activeListFiles);
                }
            }
        }

        private static void Peak(ref int field, int value)
        {
            var current = Volatile.Read(ref field);
            while (value > current) { var previous = Interlocked.CompareExchange(ref field, value, current); if (previous == current) break; current = previous; }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync(); _listener.Stop(); await _accept; await Task.WhenAll(_clients); _stop.Dispose();
        }
    }
}
