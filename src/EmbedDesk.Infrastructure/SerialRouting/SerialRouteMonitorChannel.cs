using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Models;

namespace EmbedDesk.Infrastructure.SerialRouting;

public enum BridgeMonitorInjectionTarget
{
    ReadOnly,
    ToSideA,
    ToSideB
}

/// <summary>
/// Passive in-app serial channel tapping bidirectional traffic on a SerialRouter route
/// without taking exclusive ownership of either routed port, with optional directed injection.
/// </summary>
public sealed class SerialRouteMonitorChannel : ISerialPortChannel
{
    private readonly SerialRouterEngine _engine;
    private readonly string _routeId;
    private volatile bool _isOpen;
    private volatile BridgeMonitorInjectionTarget _injectionTarget = BridgeMonitorInjectionTarget.ReadOnly;

    public SerialRouteMonitorChannel(SerialRouterEngine engine, string routeId, SerialPortSettings? settings = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _routeId = string.IsNullOrWhiteSpace(routeId) ? throw new ArgumentException("路由 ID 不能为空。", nameof(routeId)) : routeId;
        Id = SerialRouterEngine.TapPortPrefix + _routeId;
        Settings = settings ?? new SerialPortSettings { PortName = Id };
    }

    public string Id { get; }
    public string RouteId => _routeId;
    public SerialPortSettings Settings { get; }
    public bool IsOpen => _isOpen;

    public BridgeMonitorInjectionTarget InjectionTarget
    {
        get => _injectionTarget;
        set => _injectionTarget = value;
    }

    public event EventHandler<ReadOnlyMemory<byte>>? DataReceived;
    public event EventHandler<SerialRouteTapFrame>? TapFrameReceived;

    public SerialRouteTapDescriptor? GetDescriptor() => _engine.GetTapDescriptor(_routeId);

    public Task OpenAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_isOpen) return Task.CompletedTask;
        if (_engine.GetTapDescriptor(_routeId) is null)
            throw new InvalidOperationException("目标串口拓扑路由不存在或已被删除。");

        _engine.RouteTapObserved += OnRouteTapObserved;
        _isOpen = true;
        return Task.CompletedTask;
    }

    public Task CloseAsync(CancellationToken cancellationToken = default)
    {
        _isOpen = false;
        _engine.RouteTapObserved -= OnRouteTapObserved;
        return Task.CompletedTask;
    }

    public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (!_isOpen) throw new InvalidOperationException("桥接监控会话尚未连接。");
        var target = _injectionTarget;
        if (target == BridgeMonitorInjectionTarget.ReadOnly)
            throw new InvalidOperationException("当前处于只读旁路监控模式；如需逆向注入发送，请先切换注入目标为 A 端或 B 端。");
        await _engine.InjectToRouteSideAsync(
            _routeId,
            toPrimarySide: target == BridgeMonitorInjectionTarget.ToSideA,
            data,
            cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        _isOpen = false;
        _engine.RouteTapObserved -= OnRouteTapObserved;
        return ValueTask.CompletedTask;
    }

    private void OnRouteTapObserved(object? sender, SerialRouteTapFrame frame)
    {
        if (!_isOpen || !string.Equals(frame.RouteId, _routeId, StringComparison.OrdinalIgnoreCase)) return;
        TapFrameReceived?.Invoke(this, frame);
        DataReceived?.Invoke(this, frame.Data);
    }
}
