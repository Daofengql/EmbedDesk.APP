using System.Text;
using EmbedDesk.Infrastructure.Diagnostics;

namespace EmbedDesk.Infrastructure.SerialRouting;

/// <summary>
/// Paced asynchronous file replay producer supporting raw bytes, line-by-line text, and EmbedDesk .edbgtrace recordings.
/// </summary>
public static class FileReplayRunner
{
    public static async Task RunAsync(
        SerialEndpointConfig config,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> emitAsync,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(config.FilePath) || !File.Exists(config.FilePath))
            throw new FileNotFoundException($"未找到回放文件：{config.FilePath}", config.FilePath);

        var bytesPerSec = Math.Clamp(config.BytesPerSecond, 1, 10_000_000);

        do
        {
            ct.ThrowIfCancellationRequested();
            if (config.FileFormat == FileReplayFormat.EdbgTrace)
            {
                await ReplayEdbgTraceAsync(config.FilePath, emitAsync, ct).ConfigureAwait(false);
            }
            else if (config.FileFormat == FileReplayFormat.Lines)
            {
                await ReplayLinesAsync(config.FilePath, bytesPerSec, emitAsync, ct).ConfigureAwait(false);
            }
            else
            {
                await ReplayRawBytesAsync(config.FilePath, bytesPerSec, emitAsync, ct).ConfigureAwait(false);
            }
        }
        while (config.LoopPlayback && !ct.IsCancellationRequested);
    }

    private static async Task ReplayRawBytesAsync(
        string filePath,
        int bytesPerSec,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> emitAsync,
        CancellationToken ct)
    {
        // Emit in small paced chunks (~50 ms cadence) so throughput stays smooth even at low baud rates like 480 B/s.
        var chunkSize = Math.Clamp(bytesPerSec / 20, 16, 4096);
        var buffer = new byte[chunkSize];
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, useAsync: true);
        while (!ct.IsCancellationRequested)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, chunkSize), ct).ConfigureAwait(false);
            if (read == 0) break;
            await emitAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            var delayMs = (int)Math.Round(read * 1000.0 / bytesPerSec);
            if (delayMs > 0) await Task.Delay(Math.Min(delayMs, 5000), ct).ConfigureAwait(false);
        }
    }

    private static async Task ReplayLinesAsync(
        string filePath,
        int bytesPerSec,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> emitAsync,
        CancellationToken ct)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, useAsync: true);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) break;
            var payload = Encoding.UTF8.GetBytes(line + "\r\n");
            await emitAsync(payload, ct).ConfigureAwait(false);
            var delayMs = (int)Math.Round(payload.Length * 1000.0 / bytesPerSec);
            if (delayMs > 0) await Task.Delay(Math.Clamp(delayMs, 10, 5000), ct).ConfigureAwait(false);
        }
    }

    private static async Task ReplayEdbgTraceAsync(
        string filePath,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> emitAsync,
        CancellationToken ct)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, useAsync: true);
        var recording = await TrafficRecordingFile.LoadAsync(stream, ct).ConfigureAwait(false);
        DateTimeOffset? prev = null;
        foreach (var record in recording.Records)
        {
            ct.ThrowIfCancellationRequested();
            if (prev is { } last)
            {
                var gap = record.Timestamp - last;
                if (gap > TimeSpan.Zero)
                    await Task.Delay(gap > TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : gap, ct).ConfigureAwait(false);
            }
            prev = record.Timestamp;
            if (record.Data.Length > 0)
                await emitAsync(record.Data, ct).ConfigureAwait(false);
        }
    }
}
