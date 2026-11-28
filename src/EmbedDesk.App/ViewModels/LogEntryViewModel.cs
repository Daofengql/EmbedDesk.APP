using CommunityToolkit.Mvvm.ComponentModel;
using EmbedDesk.Core.Models;

namespace EmbedDesk.App.ViewModels;

public sealed class LogEntryViewModel : ObservableObject
{
    public LogEntryViewModel(DateTimeOffset timestamp, string category, string message, TransportEventKind kind)
    {
        Timestamp = timestamp;
        Category = category;
        Message = LogText.Clean(message);
        Kind = kind;
    }

    public DateTimeOffset Timestamp { get; }
    public string Category { get; }
    public string Message { get; }
    public TransportEventKind Kind { get; }
    public string DisplayTime => Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff");
    public string KindLabel => Kind switch
    {
        TransportEventKind.Error => "错误", TransportEventKind.Connected => "已连接",
        TransportEventKind.Disconnected => "已断开", TransportEventKind.StateChanged => "状态",
        TransportEventKind.Received => "接收", TransportEventKind.Sent => "发送", _ => "信息"
    };
    public string FullText => $"{DisplayTime} [{Category}] [{KindLabel}] {Message}";
}
