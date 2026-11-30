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
        if (data.IsEmpty)
        {
            lock (_gate)
            {
                var last = _nextSequence - 1;
                return (last, last);
            }
        }
        long start = 0, lastSequence = 0;
        TaskCompletionSource? signal = null;
        lock (_gate)
        {
            for (var offset = 0; offset < data.Length; offset += MaximumChunkBytes)
            {
                var count = Math.Min(MaximumChunkBytes, data.Length - offset);
                var sequence = _nextSequence++;
                if (start == 0) start = sequence;
                lastSequence = sequence;
                _chunks.Add(new BufferedChunk(sequence, timestamp, received, remoteEndpoint, data.Slice(offset, count).ToArray()));
                _bytes += count;
            }
            if (_bytes > _capacityBytes && _chunks.Count > 1)
            {
                var evictCount = 0;
                while (_bytes > _capacityBytes && _chunks.Count - evictCount > 1)
                {
                    _bytes -= _chunks[evictCount].Data.Length;
                    evictCount++;
                }
                if (evictCount > 0) _chunks.RemoveRange(0, evictCount);
            }
            signal = _dataSignal;
            _dataSignal = NewSignal();
        }
        signal.TrySetResult();
        return (start, lastSequence);
    }

    public async Task<McpReadPage> ReadAsync(
        string sessionId,
        long afterSequence,
        int maxBytes,
        int waitMs,
        string state,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        afterSequence = Math.Max(0, afterSequence);
        maxBytes = Math.Clamp(maxBytes, 1024, 1024 * 1024);
        waitMs = Math.Clamp(waitMs, 0, 5000);
        var deadline = waitMs == 0 ? 0 : Environment.TickCount64 + waitMs;

        while (true)
        {
            Task signal;
            long remaining;
            lock (_gate)
            {
                if (HasDataAfterLocked(afterSequence) || waitMs == 0) break;
                remaining = deadline - Environment.TickCount64;
                if (remaining <= 0) break;
                signal = _dataSignal.Task;
            }

            try
            {
                await signal.WaitAsync(TimeSpan.FromMilliseconds(remaining), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                break;
            }
        }
        return BuildPage(sessionId, afterSequence, maxBytes, state);
    }

    private bool HasDataAfterLocked(long sequence) => _chunks.Count > 0 && _chunks[^1].Sequence > sequence;

    private McpReadPage BuildPage(string sessionId, long afterSequence, int maxBytes, string state)
    {
        long start, last, next;
        bool hasMore, truncated;
        List<BufferedChunk> selected;
        lock (_gate)
        {
            start = _chunks.Count == 0 ? _nextSequence : _chunks[0].Sequence;
            last = _nextSequence - 1;
            selected = [];
            var selectedBytes = 0;
            next = Math.Max(afterSequence, 0);

            foreach (var chunk in _chunks)
            {
                if (chunk.Sequence <= afterSequence) continue;
                if (selected.Count > 0 && selectedBytes + chunk.Data.Length > maxBytes) break;
                selected.Add(chunk);
                selectedBytes += chunk.Data.Length;
                next = chunk.Sequence;
            }

            hasMore = selected.Count > 0 && selected[^1].Sequence < last;
            truncated = afterSequence > 0 && afterSequence < start - 1;
        }

        var encoded = new McpReadChunk[selected.Count];
        for (var i = 0; i < selected.Count; i++)
        {
            var chunk = selected[i];
            encoded[i] = new McpReadChunk(
                chunk.Sequence,
                chunk.Timestamp,
                chunk.Received ? "rx" : "tx",
                chunk.RemoteEndpoint,
                Convert.ToBase64String(chunk.Data),
                Encoding.UTF8.GetString(chunk.Data),
                chunk.Data.Length);
        }

        return new McpReadPage(sessionId, start, next, last, hasMore, truncated, state, encoded);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed record BufferedChunk(long Sequence, DateTimeOffset Timestamp, bool Received, string? RemoteEndpoint, byte[] Data);
}