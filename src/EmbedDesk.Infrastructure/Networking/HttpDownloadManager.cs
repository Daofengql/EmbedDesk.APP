using System.Diagnostics;
using System.Net;

namespace EmbedDesk.Infrastructure.Networking;

public enum HttpDownloadStatus { Queued, Downloading, Pausing, Paused, Canceling, Canceled, Completed, Failed }

public sealed record HttpDownloadSnapshot(Guid Id, string Name, string Destination, long Downloaded, long Length,
    double BytesPerSecond, HttpDownloadStatus Status, string Mode, string Detail);

/// <summary>Bounded file concurrency; each file owns its independent range workers and cancellation.</summary>
public sealed class HttpDownloadManager : IAsyncDisposable
{
    private sealed class Job(HttpDownloadSession session)
    {
        internal readonly Guid Id = Guid.NewGuid();
        internal readonly HttpDownloadSession Session = session;
        internal HttpDownloadStatus Status;
        internal CancellationTokenSource? Cancellation;
        internal Task Work = Task.CompletedTask;
        internal string Error = "";
        internal long LastBytes, LastTimestamp = Stopwatch.GetTimestamp();
        internal double Speed;
    }

    private readonly object _sync = new();
    private readonly List<Job> _jobs = [];
    private readonly HttpClient _client = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.None, UseCookies = false, MaxAutomaticRedirections = 10,
        ConnectTimeout = TimeSpan.FromSeconds(15), MaxConnectionsPerServer = 128
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private int _concurrency, _running;
    private bool _disposed;
    private Task? _shutdown;

    public HttpDownloadManager(int concurrency = 3) => _concurrency = Math.Clamp(concurrency, 1, 8);
    public int Concurrency
    {
        get { lock (_sync) return _concurrency; }
        set { lock (_sync) { ObjectDisposedException.ThrowIf(_disposed, this); _concurrency = Math.Clamp(value, 1, 8); Schedule(); } }
    }
    public bool HasActiveWork
    {
        get { lock (_sync) return _jobs.Any(j => j.Status is HttpDownloadStatus.Queued or HttpDownloadStatus.Downloading or HttpDownloadStatus.Pausing or HttpDownloadStatus.Paused or HttpDownloadStatus.Canceling); }
    }

    public IReadOnlyList<Guid> Add(IEnumerable<Uri> sources, string directory, int connections = 8)
    {
        var addresses = sources.ToArray();
        if (addresses.Length is 0 or > 500) throw new ArgumentException("每次请添加 1–500 条下载链接。", nameof(sources));
        if (addresses.Any(u => !u.IsAbsoluteUri || u.Scheme is not ("http" or "https") || u.UserInfo.Length > 0 || u.AbsoluteUri.Length > 8192))
            throw new ArgumentException("仅支持不含用户名和密码的 HTTP / HTTPS 链接。", nameof(sources));
        if (connections is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(connections));
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_jobs.Count + addresses.Length > 2000) throw new InvalidOperationException("列表最多保留 2,000 项，请先清除已结束任务。");
            var added = new List<Guid>();
            foreach (var address in addresses)
            {
                var name = FileName(address);
                var path = Path.Combine(directory, name);
                var suffix = 0;
                while (File.Exists(path) || Directory.Exists(path) || _jobs.Any(j => j.Session.Destination.Equals(path, StringComparison.OrdinalIgnoreCase)))
                    path = Path.Combine(directory, $"{Path.GetFileNameWithoutExtension(name)} ({++suffix}){Path.GetExtension(name)}");
                var job = new Job(new HttpDownloadSession(_client, address, path, connections));
                _jobs.Add(job); added.Add(job.Id);
            }
            Schedule();
            return added;
        }
    }

    public IReadOnlyList<HttpDownloadSnapshot> Snapshot()
    {
        lock (_sync)
        {
            var now = Stopwatch.GetTimestamp();
            return _jobs.Select(j =>
            {
                var bytes = j.Session.Downloaded;
                var elapsed = Stopwatch.GetElapsedTime(j.LastTimestamp, now).TotalSeconds;
                if (elapsed >= 0.5)
                {
                    j.Speed = Math.Max(0, bytes - j.LastBytes) / elapsed;
                    j.LastBytes = bytes; j.LastTimestamp = now;
                }
                return new HttpDownloadSnapshot(j.Id, Path.GetFileName(j.Session.Destination), j.Session.Destination, bytes, j.Session.Length,
                    j.Status == HttpDownloadStatus.Downloading ? j.Speed : 0, j.Status, j.Session.Mode, j.Error.Length > 0 ? j.Error : j.Session.Detail);
            }).ToArray();
        }
    }

    public void Pause(Guid id)
    {
        lock (_sync)
        {
            if (_disposed) return;
            var job = _jobs.FirstOrDefault(j => j.Id == id);
            if (job is null) return;
            if (job.Status == HttpDownloadStatus.Queued) job.Status = HttpDownloadStatus.Paused;
            else if (job.Status == HttpDownloadStatus.Downloading) { job.Status = HttpDownloadStatus.Pausing; job.Cancellation?.Cancel(); }
        }
    }

    public void Resume(Guid id)
    {
        lock (_sync)
        {
            if (_disposed) return;
            var job = _jobs.FirstOrDefault(j => j.Id == id);
            if (job?.Status is not (HttpDownloadStatus.Paused or HttpDownloadStatus.Failed or HttpDownloadStatus.Canceled)) return;
            job.Status = HttpDownloadStatus.Queued; job.Error = ""; job.Speed = 0;
            job.LastBytes = job.Session.Downloaded; job.LastTimestamp = Stopwatch.GetTimestamp();
            Schedule();
        }
    }

    public void Cancel(Guid id)
    {
        lock (_sync)
        {
            if (_disposed) return;
            var job = _jobs.FirstOrDefault(j => j.Id == id);
            if (job is null || job.Status is HttpDownloadStatus.Completed or HttpDownloadStatus.Canceled) return;
            if (job.Status is HttpDownloadStatus.Downloading or HttpDownloadStatus.Pausing or HttpDownloadStatus.Canceling)
            { job.Status = HttpDownloadStatus.Canceling; job.Cancellation?.Cancel(); }
            else { job.Status = HttpDownloadStatus.Canceled; job.Error = job.Session.DeletePartial(); }
        }
    }

    public void ClearFinished()
    {
        lock (_sync)
        {
            if (_disposed) return;
            foreach (var job in _jobs.Where(j => j.Status is HttpDownloadStatus.Completed or HttpDownloadStatus.Canceled or HttpDownloadStatus.Failed).ToArray())
            {
                var error = job.Session.DeletePartial();
                if (error.Length == 0) _jobs.Remove(job); else job.Error = error;
            }
        }
    }

    private void Schedule()
    {
        if (_disposed) return;
        foreach (var job in _jobs.Where(j => j.Status == HttpDownloadStatus.Queued))
        {
            if (_running >= _concurrency) break;
            _running++; job.Status = HttpDownloadStatus.Downloading; job.Cancellation = new CancellationTokenSource();
            job.LastBytes = job.Session.Downloaded; job.LastTimestamp = Stopwatch.GetTimestamp();
            job.Work = Task.Run(() => RunAsync(job));
        }
    }

    private async Task RunAsync(Job job)
    {
        var status = HttpDownloadStatus.Completed;
        var canceled = false;
        var error = "";
        try
        {
            await job.Session.RunAsync(job.Cancellation!.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (job.Cancellation!.IsCancellationRequested)
        {
            canceled = true;
        }
        catch (Exception ex)
        {
            status = HttpDownloadStatus.Failed;
            error = ex is HttpRequestException { StatusCode: { } code } ? $"服务器返回 HTTP {(int)code}，可重试。" : ex.Message;
        }
        finally
        {
            lock (_sync)
            {
                job.Cancellation!.Dispose(); job.Cancellation = null;
                job.Status = canceled ? job.Status == HttpDownloadStatus.Pausing ? HttpDownloadStatus.Paused : HttpDownloadStatus.Canceled : status;
                job.Error = job.Status == HttpDownloadStatus.Canceled ? job.Session.DeletePartial() : error;
                _running--; Schedule();
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_sync) return new ValueTask(_shutdown ??= ShutdownAsync());
    }

    private async Task ShutdownAsync()
    {
        _disposed = true;
        foreach (var job in _jobs)
        {
            if (job.Cancellation is not null) { job.Status = HttpDownloadStatus.Canceling; job.Cancellation.Cancel(); }
        }
        await Task.WhenAll(_jobs.Select(j => j.Work)).ConfigureAwait(false);
        lock (_sync)
        {
            foreach (var job in _jobs)
            {
                var error = job.Session.DeletePartial();
                if (error.Length > 0) job.Error = error;
                if (job.Status != HttpDownloadStatus.Completed) job.Status = HttpDownloadStatus.Canceled;
            }
            _client.Dispose();
        }
    }

    private static string FileName(Uri address)
    {
        var name = Uri.UnescapeDataString(address.AbsolutePath.Split('/').LastOrDefault() ?? "");
        var invalid = Path.GetInvalidFileNameChars();
        name = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (name.Length == 0) return "download.bin";
        if (name.Length > 160) name = name[..160].TrimEnd('.');
        var stem = name.Split('.')[0];
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase)
            || stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && char.IsDigit(stem[3])) name = "_" + name;
        return name;
    }
}
