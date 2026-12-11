using System.Collections.Concurrent;
using System.IO.Ports;
using System.Security.Cryptography;
using EmbedDesk.Infrastructure.Serial;

namespace EmbedDesk.Infrastructure.SerialRouting;

public sealed record ManagedVirtualPortSnapshot(
    string PortId,
    string ComPortName,
    string SerialNumber,
    string HardwareId,
    string BusId,
    int VhciPort,
    bool IsAttached,
    bool IsClientOpen,
    string ClientFormatSummary,
    string? InUseByRouteName,
    long DroppedBytes);

/// <summary>Live managed USB CDC-ACM virtual serial port backed by usbip-win2 + Windows usbser.sys.</summary>
public sealed class UsbIpVirtualPort
{
    private readonly object _sync = new();
    private string _comPortName;
    private int _vhciPort;
    private bool _attached;
    private bool _everConnected;
    private string? _inUseByRouteId;
    private string? _inUseByRouteName;

    internal UsbIpVirtualPort(string portId, UsbIpCdcAcmDevice device, string comPortName, int vhciPort)
    {
        PortId = portId;
        Device = device;
        _comPortName = comPortName;
        _vhciPort = vhciPort;
        _attached = vhciPort > 0;
        if (device.IsConnected) _everConnected = true;
        device.ConnectionChanged += (_, connected) => { if (connected) _everConnected = true; };
    }

    public string PortId { get; }
    public UsbIpCdcAcmDevice Device { get; }
    public string SerialNumber => Device.SerialNumber;
    public string BusId => Device.BusId;
    public string HardwareId => $@"USB\{SerialNumber}";

    public string ComPortName
    {
        get { lock (_sync) return _comPortName; }
        internal set { lock (_sync) _comPortName = value; }
    }

    public int VhciPort
    {
        get { lock (_sync) return _vhciPort; }
        internal set { lock (_sync) _vhciPort = value; }
    }

    public bool IsAttached
    {
        get { lock (_sync) return _attached; }
        internal set { lock (_sync) _attached = value; }
    }

    public string? InUseByRouteId
    {
        get { lock (_sync) return _inUseByRouteId; }
    }

    public string? InUseByRouteName
    {
        get { lock (_sync) return _inUseByRouteName; }
    }

    internal void SetUsage(string? routeId, string? routeName)
    {
        lock (_sync)
        {
            _inUseByRouteId = routeId;
            _inUseByRouteName = routeName;
        }
    }

    public ManagedVirtualPortSnapshot Snapshot()
    {
        var peer = Device.PeerState;
        var parityChar = peer.Parity switch
        {
            Parity.Odd => 'O',
            Parity.Even => 'E',
            Parity.Mark => 'M',
            Parity.Space => 'S',
            _ => 'N'
        };
        var stopText = peer.StopBits switch
        {
            StopBits.OnePointFive => "1.5",
            StopBits.Two => "2",
            _ => "1"
        };
        var format = $"{peer.BaudRate} {peer.DataBits}{parityChar}{stopText}";
        lock (_sync)
        {
            return new ManagedVirtualPortSnapshot(
                PortId,
                _comPortName,
                SerialNumber,
                HardwareId,
                BusId,
                _vhciPort,
                _attached && (_everConnected ? Device.IsConnected : _vhciPort > 0),
                peer.IsOpen,
                format,
                _inUseByRouteName,
                Device.DroppedBytes);
        }
    }
}

/// <summary>
/// Adapter exposing a managed <see cref="UsbIpVirtualPort"/> as an <see cref="IVirtualSerialEndpoint"/>
/// so existing Connection Center remote serial bridges can also target single usbip-win2 virtual ports.
/// </summary>
public sealed class UsbIpVirtualSerialEndpoint : IVirtualSerialEndpoint
{
    private readonly UsbIpVirtualPort _port;
    private readonly Func<ValueTask>? _onDispose;
    private readonly object _readSync = new();
    private readonly Queue<byte[]> _incoming = new();
    private readonly AutoResetEvent _dataSignal = new(false);
    private int _queuedBytes;
    private bool _disposed;

    public UsbIpVirtualSerialEndpoint(UsbIpVirtualPort port, Func<ValueTask>? onDispose = null)
    {
        _port = port ?? throw new ArgumentNullException(nameof(port));
        _onDispose = onDispose;
        _port.Device.DataReceivedFromCom += OnDataFromCom;
    }

    private void OnDataFromCom(object? sender, ReadOnlyMemory<byte> data)
    {
        if (data.IsEmpty) return;
        lock (_readSync)
        {
            if (_disposed) return;
            if (_queuedBytes + data.Length > UsbIpCdcAcmConstants.MaxQueuedToHostBytes) return;
            _incoming.Enqueue(data.ToArray());
            _queuedBytes += data.Length;
            _dataSignal.Set();
        }
    }

    public VirtualSerialPeerState GetPeerState() => _port.Device.PeerState;

    public int Read(byte[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (buffer.Length == 0) return 0;

        if (!TryDequeue(buffer, out var read))
        {
            _dataSignal.WaitOne(20);
            TryDequeue(buffer, out read);
        }
        return read;
    }

    private bool TryDequeue(byte[] buffer, out int count)
    {
        lock (_readSync)
        {
            if (_incoming.Count == 0) { count = 0; return false; }
            var offset = 0;
            while (offset < buffer.Length && _incoming.Count > 0)
            {
                var head = _incoming.Peek();
                var take = Math.Min(head.Length, buffer.Length - offset);
                Buffer.BlockCopy(head, 0, buffer, offset, take);
                offset += take;
                _queuedBytes -= take;
                if (take == head.Length)
                {
                    _incoming.Dequeue();
                }
                else
                {
                    var rest = head[take..];
                    _incoming.Dequeue();
                    var remaining = _incoming.ToArray();
                    _incoming.Clear();
                    _incoming.Enqueue(rest);
                    foreach (var r in remaining) _incoming.Enqueue(r);
                }
            }
            count = offset;
            return count > 0;
        }
    }

    public void Write(byte[] buffer)
    {
        if (buffer is { Length: > 0 }) _port.Device.EnqueueToCom(buffer);
    }

    public void SetReady(bool ready) => _port.Device.SetReady(ready);

    public void Discard()
    {
        lock (_readSync)
        {
            _incoming.Clear();
            _queuedBytes = 0;
        }
        _port.Device.DiscardPendingOutput();
    }

    public async ValueTask DisposeAsync()
    {
        lock (_readSync)
        {
            if (_disposed) return;
            _disposed = true;
            _incoming.Clear();
            _queuedBytes = 0;
        }
        _port.Device.DataReceivedFromCom -= OnDataFromCom;
        _dataSignal.Set();
        _dataSignal.Dispose();
        if (_onDispose is not null)
        {
            try { await _onDispose().ConfigureAwait(false); } catch { }
        }
    }
}

/// <summary>
/// Manages system virtual COM ports exclusively through usbip-win2 (USB/IP VHCI + Windows inbox usbser.sys, Secure Boot compatible).
/// </summary>
public sealed class VirtualSerialHub : IAsyncDisposable
{
    private const string SerialAlphabet = "0123456789ABCDEFGHJKLMNPQRSTUVWXYZ";
    private readonly IVhciDriverTransport _transport;
    private readonly UsbIpCdcAcmServer _server = new();
    private readonly ConcurrentDictionary<string, UsbIpVirtualPort> _ports = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _opLock = new(1, 1);
    private int _nextSlot;
    private int _disposedFlag;
    private bool _disposed;

    public VirtualSerialHub(IVhciDriverTransport? transport = null)
    {
        _transport = transport ?? new WindowsUsbIpVhciTransport();
    }

    public event EventHandler? PortsChanged;

    public VirtualDriverDiagnostics ProbeDiagnostics() => _transport.ProbeDiagnostics();

    /// <summary>
    /// Unified discovery of usbip-win2 virtual COM targets (auto-create + existing managed ports),
    /// shared by Connection Center, Serial Router and MCP.
    /// </summary>
    public IReadOnlyList<VirtualSerialPair> ScanUnifiedVirtualTargets()
    {
        var list = new List<VirtualSerialPair>();
        var diag = ProbeDiagnostics();
        if (diag.UsbIpVhciAvailable)
        {
            list.Add(VirtualSerialPair.CreateUsbIpAutoTarget());
            foreach (var vp in GetManagedPorts())
            {
                var problem = string.IsNullOrEmpty(vp.InUseByRouteName) ? string.Empty : $"正被“{vp.InUseByRouteName}”使用";
                list.Add(VirtualSerialPair.CreateUsbIpTarget(vp.ComPortName, vp.SerialNumber, problem));
            }
        }
        return list;
    }

    /// <summary>
    /// Opens a unified usbip-win2 <see cref="IVirtualSerialEndpoint"/> (auto-creating or reusing a managed port with stable serial identity).
    /// </summary>
    public async Task<(IVirtualSerialEndpoint Endpoint, VirtualSerialPair ResolvedTarget)> OpenUnifiedEndpointAsync(
        VirtualSerialPair target,
        string ownerRouteId,
        string ownerLabel,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!target.IsUsbIp)
            throw new IOException("此映射规则使用已移除的旧版虚拟串口配置；请删除旧规则并重新使用 usbip-win2 虚拟串口添加映射。");

        UsbIpVirtualPort port;
        bool ephemeralCreated;
        if (target.IsUsbIpAutoCreate)
        {
            port = await CreatePortAsync(ct: ct).ConfigureAwait(false);
            ephemeralCreated = true;
        }
        else
        {
            var serial = target.BridgePort.StartsWith("USBIP", StringComparison.OrdinalIgnoreCase) && target.BridgePort.Length > 5
                ? target.BridgePort[5..]
                : string.Empty;
            if ((TryGetPort(serial, out var existing) || TryGetPort(target.PublicPort, out existing)) && existing is not null)
            {
                if (!string.IsNullOrEmpty(existing.InUseByRouteId) && !string.Equals(existing.InUseByRouteId, ownerRouteId, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"虚拟串口 {existing.ComPortName} 正被“{existing.InUseByRouteName}”使用，请先停用对应连接。");
                port = existing;
                ephemeralCreated = false;
            }
            else
            {
                var preferred = VirtualSerialPortNames.IsComName(target.PublicPort) ? target.PublicPort : null;
                port = await CreatePortAsync(preferred, string.IsNullOrEmpty(serial) ? null : serial, ct: ct).ConfigureAwait(false);
                ephemeralCreated = true;
            }
        }

        port.SetUsage(ownerRouteId, ownerLabel);
        PortsChanged?.Invoke(this, EventArgs.Empty);

        var resolved = VirtualSerialPair.CreateUsbIpTarget(port.ComPortName, port.SerialNumber);
        var endpoint = new UsbIpVirtualSerialEndpoint(port, onDispose: async () =>
        {
            if (string.Equals(port.InUseByRouteId, ownerRouteId, StringComparison.OrdinalIgnoreCase))
                port.SetUsage(null, null);
            if (ephemeralCreated)
            {
                try { await RemovePortAsync(port.PortId).ConfigureAwait(false); } catch { }
            }
            else
            {
                PortsChanged?.Invoke(this, EventArgs.Empty);
            }
        });
        return (endpoint, resolved);
    }

    public IReadOnlyList<ManagedVirtualPortSnapshot> GetManagedPorts() =>
        _ports.Values
            .Select(p => p.Snapshot())
            .OrderBy(p => ExtractComOrder(p.ComPortName))
            .ThenBy(p => p.ComPortName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public bool TryGetPort(string portIdOrComName, out UsbIpVirtualPort? port)
    {
        if (string.IsNullOrWhiteSpace(portIdOrComName)) { port = null; return false; }
        if (_ports.TryGetValue(portIdOrComName, out port)) return true;
        port = _ports.Values.FirstOrDefault(p =>
            string.Equals(p.ComPortName, portIdOrComName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p.SerialNumber, portIdOrComName, StringComparison.OrdinalIgnoreCase));
        return port is not null;
    }

    public async Task<UsbIpVirtualPort> CreatePortAsync(
        string? preferredComPort = null,
        string? existingSerialNumber = null,
        string? existingPortId = null,
        CancellationToken ct = default)
    {
        preferredComPort = NormalizeOptionalComPort(preferredComPort);

        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!string.IsNullOrWhiteSpace(existingSerialNumber)
                && _ports.Values.FirstOrDefault(p => p.SerialNumber.Equals(existingSerialNumber, StringComparison.OrdinalIgnoreCase)) is { } already)
            {
                return already;
            }

            _server.EnsureStarted();
            var slot = Interlocked.Increment(ref _nextSlot);
            var busId = $"1-{slot}";
            var serial = NormalizeOrCreateSerial(existingSerialNumber);
            var portId = string.IsNullOrWhiteSpace(existingPortId) ? Guid.NewGuid().ToString("N")[..12] : existingPortId;

            var device = new UsbIpCdcAcmDevice(busId, slot, serial);
            _server.RegisterDevice(device);

            var vhciPort = 0;
            try
            {
                vhciPort = _transport.Attach("127.0.0.1", _server.BoundPort, busId, serial, once: true);
                var assignedCom = await WaitForComPortAsync(serial, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(assignedCom))
                    throw new TimeoutException($"虚拟 USB 设备（序列号 {serial}）已挂载，但 Windows usbser 驱动在 8 秒内未分配 COM 端口号。");

                if (!string.IsNullOrEmpty(preferredComPort)
                    && !string.Equals(assignedCom, preferredComPort, StringComparison.OrdinalIgnoreCase))
                {
                    _transport.Detach(vhciPort);
                    vhciPort = 0;
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    if (_transport.TryRenameComPort(serial, preferredComPort, UsbIpCdcAcmConstants.VendorId, UsbIpCdcAcmConstants.ProductId, out _))
                    {
                        vhciPort = _transport.Attach("127.0.0.1", _server.BoundPort, busId, serial, once: true);
                        var renamed = await WaitForComPortAsync(serial, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(renamed)) assignedCom = renamed;
                    }
                    else
                    {
                        // Target COM was busy or unavailable; reattach under original assigned port
                        vhciPort = _transport.Attach("127.0.0.1", _server.BoundPort, busId, serial, once: true);
                        var reattached = await WaitForComPortAsync(serial, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(reattached)) assignedCom = reattached;
                    }
                }

                var managed = new UsbIpVirtualPort(portId, device, assignedCom, vhciPort);
                device.PeerStateChanged += (_, _) => PortsChanged?.Invoke(this, EventArgs.Empty);
                device.ConnectionChanged += (_, _) => PortsChanged?.Invoke(this, EventArgs.Empty);
                _ports[portId] = managed;
                PortsChanged?.Invoke(this, EventArgs.Empty);
                return managed;
            }
            catch
            {
                if (vhciPort > 0) try { _transport.Detach(vhciPort); } catch { }
                _server.UnregisterDevice(busId);
                throw;
            }
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<(UsbIpVirtualPort First, UsbIpVirtualPort Second)> CreatePairAsync(
        string? preferredComA = null,
        string? preferredComB = null,
        CancellationToken ct = default)
    {
        var first = await CreatePortAsync(preferredComA, ct: ct).ConfigureAwait(false);
        try
        {
            var second = await CreatePortAsync(preferredComB, ct: ct).ConfigureAwait(false);
            return (first, second);
        }
        catch
        {
            await RemovePortAsync(first.PortId, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<string> RenamePortAsync(string portId, string targetComPort, CancellationToken ct = default)
    {
        targetComPort = NormalizeOptionalComPort(targetComPort)
            ?? throw new ArgumentException("请输入有效的 COM 编号（例如 COM32）。", nameof(targetComPort));

        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_ports.TryGetValue(portId, out var port))
                throw new InvalidOperationException("未找到指定的虚拟串口。");
            if (string.Equals(port.ComPortName, targetComPort, StringComparison.OrdinalIgnoreCase))
                return port.ComPortName;

            if (port.VhciPort > 0)
            {
                _transport.Detach(port.VhciPort);
                port.VhciPort = 0;
                port.IsAttached = false;
                await Task.Delay(300, ct).ConfigureAwait(false);
            }

            if (!_transport.TryRenameComPort(port.SerialNumber, targetComPort, UsbIpCdcAcmConstants.VendorId, UsbIpCdcAcmConstants.ProductId, out var error))
            {
                // Re-attach original port before throwing
                var restoredVhci = _transport.Attach("127.0.0.1", _server.BoundPort, port.BusId, port.SerialNumber, once: true);
                port.VhciPort = restoredVhci;
                port.IsAttached = true;
                throw new IOException(error);
            }

            var newVhci = _transport.Attach("127.0.0.1", _server.BoundPort, port.BusId, port.SerialNumber, once: true);
            port.VhciPort = newVhci;
            port.IsAttached = true;
            var actualCom = await WaitForComPortAsync(port.SerialNumber, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false)
                ?? targetComPort;
            port.ComPortName = actualCom;
            PortsChanged?.Invoke(this, EventArgs.Empty);
            return actualCom;
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task RemovePortAsync(string portId, CancellationToken ct = default)
    {
        await _opLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_ports.TryRemove(portId, out var port)) return;
            if (!string.IsNullOrEmpty(port.InUseByRouteId))
            {
                _ports[portId] = port;
                throw new InvalidOperationException($"虚拟串口 {port.ComPortName} 正被“{port.InUseByRouteName}”使用，请先停止或移除对应路由。");
            }
            if (port.VhciPort > 0)
            {
                try { _transport.Detach(port.VhciPort); } catch { }
                port.VhciPort = 0;
                port.IsAttached = false;
            }
            _server.UnregisterDevice(port.BusId);
            PortsChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _opLock.Release();
        }
    }

    public UsbIpVirtualSerialEndpoint OpenBridgeEndpoint(UsbIpVirtualPort port) => new(port);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;

        await _opLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            foreach (var port in _ports.Values.ToArray())
            {
                if (port.VhciPort > 0)
                {
                    try { _transport.Detach(port.VhciPort); } catch { }
                    port.VhciPort = 0;
                    port.IsAttached = false;
                }
                _server.UnregisterDevice(port.BusId);
            }
            _ports.Clear();
        }
        finally
        {
            _opLock.Release();
            _opLock.Dispose();
        }
        await _server.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<string?> WaitForComPortAsync(string serialNumber, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var found = _transport.FindComPortByUsbSerial(serialNumber);
            if (!string.IsNullOrEmpty(found)) return found;
            await Task.Delay(120, ct).ConfigureAwait(false);
        }
        return _transport.FindComPortByUsbSerial(serialNumber);
    }

    internal static string? NormalizeOptionalComPort(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim().ToUpperInvariant();
        if (trimmed is "COM#" or "AUTO" or "自动") return null;
        if (trimmed.All(char.IsAsciiDigit)) trimmed = "COM" + trimmed;
        return VirtualSerialPortNames.IsComName(trimmed) ? trimmed : throw new ArgumentException($"无效的串口号：{raw}（留空或填 COM# 表示自动分配）");
    }

    internal static string NormalizeOrCreateSerial(string? candidate)
    {
        if (!string.IsNullOrWhiteSpace(candidate))
        {
            var clean = new string(candidate.Trim().ToUpperInvariant().Where(c => c is (>= '0' and <= '9') or (>= 'A' and <= 'Z')).ToArray());
            if (clean.Length is >= 4 and <= 15) return clean;
        }
        Span<byte> random = stackalloc byte[10];
        RandomNumberGenerator.Fill(random);
        Span<char> chars = stackalloc char[12];
        chars[0] = 'E';
        chars[1] = 'D';
        for (var i = 0; i < 10; i++)
            chars[i + 2] = SerialAlphabet[random[i] % SerialAlphabet.Length];
        return new string(chars);
    }

    private static int ExtractComOrder(string comName) =>
        comName.StartsWith("COM", StringComparison.OrdinalIgnoreCase) && int.TryParse(comName.AsSpan(3), out var n) ? n : int.MaxValue;
}
