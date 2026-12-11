namespace EmbedDesk.App.ViewModels;

public sealed class TrafficEntryViewModel
{
    private string? _displayHex;
    public TrafficEntryViewModel(DateTimeOffset timestamp, bool isReceived, ReadOnlyMemory<byte> data, string? directionLabel = null, byte monitorFlowTag = 0)
    {
        Timestamp = timestamp;
        IsReceived = isReceived;
        Data = data.ToArray();
        DirectionLabel = directionLabel;
        MonitorFlowTag = monitorFlowTag;
    }

    public DateTimeOffset Timestamp { get; }
    public bool IsReceived { get; }
    public byte[] Data { get; }
    public string? DirectionLabel { get; }
    /// <summary>0 = normal session traffic, 1 = A→B forward tap, 2 = B→A reverse tap.</summary>
    public byte MonitorFlowTag { get; }
    internal bool StartsTerminalSession { get; init; }
    public string DisplayTime => Timestamp.ToLocalTime().ToString("HH:mm:ss.fff");
    public string Direction => string.IsNullOrEmpty(DirectionLabel) ? (IsReceived ? "RX" : "TX") : DirectionLabel;
    public string Size => $"{Data.Length} B";
    public string DisplayText => System.Text.Encoding.UTF8.GetString(Data).TrimEnd('\r', '\n');
    public string DisplayHex => _displayHex ??= Data.Length == 0 ? string.Empty : string.Create(Data.Length * 3 - 1, Data, (span, bytes) =>
    {
        const string hex = "0123456789ABCDEF";
        for (var i = 0; i < bytes.Length; i++)
        {
            span[i * 3] = hex[bytes[i] >> 4]; span[i * 3 + 1] = hex[bytes[i] & 15];
            if (i + 1 < bytes.Length) span[i * 3 + 2] = ' ';
        }
    });
}
