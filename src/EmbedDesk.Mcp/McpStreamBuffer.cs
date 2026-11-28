using System.Text;

namespace EmbedDesk.Mcp;

/// <summary>
/// Bounded, sequence-based stream buffer. Sequence numbers are independent from UI
/// history and let clients resume reads without relying on screen text or timestamps.
/// </summary>
public sealed class McpStreamBuffer
{
    private const int MaximumChunkBytes = 16 * 1024;
    private readonly object _gate = new();
    private readonly List<BufferedChunk> _chunks = [];
    private readonly int _capacityBytes;
    private TaskCompletionSource _dataSignal = NewSignal();
    private long _nextSequence = 1;
    private long _bytes;

    public McpStreamBuffer(int capacityBytes = 2 * 1024 * 1024)
    {
        if (capacityBytes is < MaximumChunkBytes or > 64 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(capacityBytes));
        _capacityBytes = capacityBytes;
    }

    public long LastSequence
    {
        get { lock (_gate) return _nextSequence - 1; }
    }

    public long BufferStartSequence
    {
        get { lock (_gate) return _chunks.Count == 0 ? _nextSequence : _chunks[0].Sequence; }
    }

    public (long SequenceStart, long NextSequence) Append(DateTimeOffset timestamp, bool received, ReadOnlyMemory<byte> data, string? remoteEndpoint = null)
    {
        if (data.IsEmpty) return (LastSequence, LastSequence + 1);
        long start = 0, next = 0;
        TaskCompletionSource? signal = null;
        lock (_gate)
        {
            for (var offset = 0; offset < data.Length; offset += MaximumChunkBytes)
            {
                var count = Math.Min(MaximumChunkBytes, data.Length - offset);
                var sequence = _nextSequence++;
                if (start == 0) start = sequence;
                next = sequence + 1;
                _chunks.Add(new BufferedChunk(sequence, timestamp, received, remoteEndpoint, data.Slice(offset, count).ToArray()));
                _bytes += count;
            }
            while (_bytes > _capacityBytes && _chunks.Count > 1)
            {
                _bytes -= _chunks[0].Data.Length;
                _chunks.RemoveAt(0);
            }
            signal = _dataSignal;
            _dataSignal = NewSignal();
        }
        signal.TrySetResult();
        return (start, next);
    }

    public async Task<McpReadPage> ReadAsync(
        string sessionId,
        long afterSequence,
        int maxBytes,
        int waitMs,
        string state,
        CancellationToken cancellationToken = default)
    {
        afterSequence = Math.Max(0, afterSequence);
        maxBytes = Math.Clamp(maxBytes, 1024, 1024 * 1024);
        waitMs = Math.Clamp(waitMs, 0, 5000);
        var deadline = waitMs == 0 ? 0 : Environment.TickCount64 + waitMs;

        while (true)
        {
            Task signal;
            lock (_gate)
            {
                if (HasDataAfterLocked(afterSequence) || waitMs == 0)
                    return BuildPageLocked(sessionId, afterSequence, maxBytes, state);
                signal = _dataSignal.Task;
            }

            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) return BuildPageLocked(sessionId, afterSequence, maxBytes, state);
            var delay = Task.Delay(TimeSpan.FromMilliseconds(remaining), cancellationToken);
            await Task.WhenAny(signal, delay).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private bool HasDataAfterLocked(long sequence) => _chunks.Count > 0 && _chunks[^1].Sequence > sequence;

    private McpReadPage BuildPageLocked(string sessionId, long afterSequence, int maxBytes, string state)
    {
        var start = _chunks.Count == 0 ? _nextSequence : _chunks[0].Sequence;
        var last = _nextSequence - 1;
        var selected = new List<McpReadChunk>();
        var selectedBytes = 0;
        var next = Math.Max(afterSequence, 0);

        foreach (var chunk in _chunks)
        {
            if (chunk.Sequence <= afterSequence) continue;
            if (selected.Count > 0 && selectedBytes + chunk.Data.Length > maxBytes) break;
            selected.Add(new McpReadChunk(
                chunk.Sequence,
                chunk.Timestamp,
                chunk.Received ? "rx" : "tx",
                chunk.RemoteEndpoint,
                Convert.ToBase64String(chunk.Data),
                Encoding.UTF8.GetString(chunk.Data),
                chunk.Data.Length));
            selectedBytes += chunk.Data.Length;
            next = chunk.Sequence + 1;
        }

        var hasMore = selected.Count > 0 && selected[^1].Sequence < last;
        var truncated = afterSequence > 0 && afterSequence < start - 1;
        return new McpReadPage(sessionId, start, next, last, hasMore, truncated, state, selected);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed record BufferedChunk(long Sequence, DateTimeOffset Timestamp, bool Received, string? RemoteEndpoint, byte[] Data);
}