using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Ports;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Serial;

namespace EmbedDesk.Infrastructure.SerialRouting;

/// <summary>
/// Multi-topology serial &amp; virtual COM routing engine supporting Splitter, Merger, Bridge and Bus modes,
/// real/virtual COM ports, TCP/UDP sockets, paced file replay and NMEA 0183 / 2000 simulators.
/// </summary>
public sealed class SerialRouterEngine : IAsyncDisposable
{
    private const int MaxTrafficEntriesPerRoute = 600;
    private const int MaxTrafficBytesPerRoute = 1024 * 1024;
    private const int MaxLineBufferBytes = 4096;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly ISerialPortService _serialPortService;
    private readonly VirtualSerialHub _virtualHub;
    private readonly bool _ownsVirtualHub;
    private readonly string? _settingsFilePath;
    private readonly object _stateGate = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly List<SerialRouteConfig> _routes = [];
    private readonly List<SavedVirtualPortConfig> _savedVirtualPorts = [];
    private readonly Dictionary<string, RouteRuntime> _runtimes = new(StringComparer.OrdinalIgnoreCase);

    private long _trafficSeq;
    private int _disposedFlag;
    private bool _disposed;

    public SerialRouterEngine(
        ISerialPortService serialPortService,
        string? settingsDirectory = null,
        IVhciDriverTransport? vhciTransport = null,
        VirtualSerialHub? sharedVirtualHub = null)
    {
        _serialPortService = serialPortService ?? throw new ArgumentNullException(nameof(serialPortService));
        _ownsVirtualHub = sharedVirtualHub is null;
        _virtualHub = sharedVirtualHub ?? new VirtualSerialHub(vhciTransport);
        _virtualHub.PortsChanged += (_, _) => StateChanged?.Invoke(this, EventArgs.Empty);
        _settingsFilePath = string.IsNullOrWhiteSpace(settingsDirectory)
            ? null
            : Path.Combine(settingsDirectory, "serial-router.json");

        LoadState();
    }

    public VirtualSerialHub VirtualHub => _virtualHub;
    public ISerialPortService SerialPortService => _serialPortService;

    public const string TapPortPrefix = "MON:";

    public event EventHandler? StateChanged;
    public event EventHandler<SerialTrafficEntry>? TrafficObserved;
    public event EventHandler<SerialRouteTapFrame>? RouteTapObserved;

    public static bool IsTapPort(string? portName) =>
        !string.IsNullOrWhiteSpace(portName) && portName.StartsWith(TapPortPrefix, StringComparison.Ordinal);

    public IReadOnlyList<SerialRouteTapDescriptor> GetTapDescriptors()
    {
        SerialRouteConfig[] configs;
        Dictionary<string, RouteRuntime> runtimes;
        lock (_stateGate)
        {
            configs = [.. _routes];
            runtimes = new Dictionary<string, RouteRuntime>(_runtimes, StringComparer.OrdinalIgnoreCase);
        }
        return configs.Select(cfg => BuildTapDescriptor(cfg, runtimes.GetValueOrDefault(cfg.Id))).ToArray();
    }

    public SerialRouteTapDescriptor? GetTapDescriptor(string routeId)
    {
        if (string.IsNullOrWhiteSpace(routeId)) return null;
        if (routeId.StartsWith(TapPortPrefix, StringComparison.Ordinal))
            routeId = routeId[TapPortPrefix.Length..];
        SerialRouteConfig? cfg;
        RouteRuntime? rt;
        lock (_stateGate)
        {
            cfg = _routes.FirstOrDefault(r => string.Equals(r.Id, routeId, StringComparison.OrdinalIgnoreCase));
            _runtimes.TryGetValue(routeId, out rt);
        }
        return cfg is null ? null : BuildTapDescriptor(cfg, rt);
    }

    public SerialRouteMonitorChannel CreateMonitorChannel(string routeIdOrPort, SerialPortSettings? settings = null)
    {
        var routeId = routeIdOrPort.StartsWith(TapPortPrefix, StringComparison.Ordinal)
            ? routeIdOrPort[TapPortPrefix.Length..]
            : routeIdOrPort;
        return new SerialRouteMonitorChannel(this, routeId, settings);
    }

    public Task InjectToRouteSideAsync(string routeId, bool toPrimarySide, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        if (payload.IsEmpty) return Task.CompletedTask;
        RouteRuntime? runtime;
        lock (_stateGate) _runtimes.TryGetValue(routeId, out runtime);
        if (runtime is null || !runtime.IsRunning)
            throw new InvalidOperationException("目标路由尚未启动，请先启动后再进行逆向注入发送。");
        return runtime.InjectToSideAsync(toPrimarySide, payload.ToArray(), ct);
    }

    private SerialRouteTapDescriptor BuildTapDescriptor(SerialRouteConfig cfg, RouteRuntime? rt)
    {
        var active = cfg.Endpoints.Where(e => e.Role != SerialEndpointRole.Monitor).ToArray();
        SerialEndpointConfig? sideA = cfg.Mode switch
        {
            SerialRouteMode.Splitter or SerialRouteMode.Merger => active.FirstOrDefault(e => e.Role == SerialEndpointRole.Primary) ?? active.FirstOrDefault(),
            _ => active.FirstOrDefault(e => e.Role == SerialEndpointRole.Primary) ?? active.FirstOrDefault()
        };
        SerialEndpointConfig? sideB = active.FirstOrDefault(e => sideA is null || !string.Equals(e.Id, sideA.Id, StringComparison.OrdinalIgnoreCase));
        var labelA = sideA is null ? "A 端" : DescribeEndpoint(sideA, _virtualHub).Name;
        var labelB = sideB is null ? "B 端" : active.Count(e => sideA is null || !string.Equals(e.Id, sideA.Id, StringComparison.OrdinalIgnoreCase)) > 1
            ? $"{DescribeEndpoint(sideB, _virtualHub).Name} 等"
            : DescribeEndpoint(sideB, _virtualHub).Name;

        static bool IsWritableKind(SerialEndpointKind kind) => kind is not (SerialEndpointKind.FileSource or SerialEndpointKind.Nmea0183Simulator or SerialEndpointKind.Nmea2000Simulator);
        var sideAWritable = sideA is not null && IsWritableKind(sideA.Kind);
        var sideBWritable = active.Any(e => (sideA is null || !string.Equals(e.Id, sideA.Id, StringComparison.OrdinalIgnoreCase)) && IsWritableKind(e.Kind));

        return new SerialRouteTapDescriptor(
            cfg.Id,
            TapPortPrefix + cfg.Id,
            $"监控 · {cfg.Name}",
            cfg.Name,
            cfg.Mode,
            labelA,
            labelB,
            rt?.IsRunning == true,
            sideAWritable,
            sideBWritable);
    }

    public int RunningRouteCount
    {
        get
        {
            lock (_stateGate) return _runtimes.Values.Count(r => r.IsRunning);
        }
    }

    public int TotalRouteCount
    {
        get
        {
            lock (_stateGate) return _routes.Count;
        }
    }

    public IReadOnlyList<SerialRouteConfig> SnapshotConfigs()
    {
        lock (_stateGate) return [.. _routes];
    }

    public SerialRouteConfig? GetRouteConfig(string routeId)
    {
        lock (_stateGate) return _routes.FirstOrDefault(r => string.Equals(r.Id, routeId, StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<SerialRouteRuntimeSnapshot> SnapshotRuntimes()
    {
        SerialRouteConfig[] configs;
        Dictionary<string, RouteRuntime> runtimes;
        lock (_stateGate)
        {
            configs = [.. _routes];
            runtimes = new Dictionary<string, RouteRuntime>(_runtimes, StringComparer.OrdinalIgnoreCase);
        }

        return configs.Select(cfg =>
        {
            if (runtimes.TryGetValue(cfg.Id, out var rt))
                return rt.BuildSnapshot(cfg, _virtualHub);
            return BuildStoppedSnapshot(cfg, _virtualHub);
        }).ToArray();
    }

    public IReadOnlyList<SerialTrafficEntry> SnapshotTraffic(string routeId)
    {
        RouteRuntime? rt;
        lock (_stateGate) _runtimes.TryGetValue(routeId, out rt);
        return rt is null ? [] : rt.SnapshotTraffic();
    }

    public void ClearTraffic(string routeId)
    {
        RouteRuntime? rt;
        lock (_stateGate) _runtimes.TryGetValue(routeId, out rt);
        rt?.ClearTraffic();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<SerialRouteConfig> AddRouteAsync(SerialRouteConfig config, bool startImmediately = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        ValidateRouteConfig(config);

        var prepared = await MaterializeVirtualEndpointsAsync(config, ct).ConfigureAwait(false);
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _routes.Add(prepared);
            PersistStateLocked();
        }
        StateChanged?.Invoke(this, EventArgs.Empty);

        if (startImmediately)
        {
            await StartRouteAsync(prepared.Id, ct).ConfigureAwait(false);
        }
        return prepared;
    }

    public async Task<SerialRouteConfig> CreateVirtualPairRouteAsync(
        string? preferredComA = null,
        string? preferredComB = null,
        bool startImmediately = true,
        bool autoStart = false,
        CancellationToken ct = default)
    {
        var (first, second) = await _virtualHub.CreatePairAsync(preferredComA, preferredComB, ct).ConfigureAwait(false);
        RememberVirtualPort(first);
        RememberVirtualPort(second);

        var route = new SerialRouteConfig
        {
            Name = $"桥接 {first.ComPortName} ↔ {second.ComPortName}",
            Mode = SerialRouteMode.Bridge,
            AutoStart = autoStart,
            Endpoints =
            [
                new SerialEndpointConfig
                {
                    Kind = SerialEndpointKind.VirtualCom,
                    Role = SerialEndpointRole.Primary,
                    Label = first.ComPortName,
                    VirtualPortId = first.PortId,
                    VirtualSerialNumber = first.SerialNumber,
                    PreferredComPort = first.ComPortName
                },
                new SerialEndpointConfig
                {
                    Kind = SerialEndpointKind.VirtualCom,
                    Role = SerialEndpointRole.Peer,
                    Label = second.ComPortName,
                    VirtualPortId = second.PortId,
                    VirtualSerialNumber = second.SerialNumber,
                    PreferredComPort = second.ComPortName
                }
            ]
        };

        return await AddRouteAsync(route, startImmediately, ct).ConfigureAwait(false);
    }

    public async Task<UsbIpVirtualPort> CreateStandaloneVirtualPortAsync(string? preferredCom = null, CancellationToken ct = default)
    {
        var port = await _virtualHub.CreatePortAsync(preferredCom, ct: ct).ConfigureAwait(false);
        RememberVirtualPort(port);
        StateChanged?.Invoke(this, EventArgs.Empty);
        return port;
    }

    public async Task<string> RenameVirtualPortAsync(string portId, string targetComPort, CancellationToken ct = default)
    {
        var actual = await _virtualHub.RenamePortAsync(portId, targetComPort, ct).ConfigureAwait(false);
        lock (_stateGate)
        {
            for (var i = 0; i < _savedVirtualPorts.Count; i++)
            {
                if (string.Equals(_savedVirtualPorts[i].PortId, portId, StringComparison.OrdinalIgnoreCase))
                    _savedVirtualPorts[i] = _savedVirtualPorts[i] with { PreferredComPort = actual };
            }
            for (var i = 0; i < _routes.Count; i++)
            {
                var r = _routes[i];
                if (r.Endpoints.Any(e => string.Equals(e.VirtualPortId, portId, StringComparison.OrdinalIgnoreCase)))
                {
                    _routes[i] = r with
                    {
                        Endpoints = r.Endpoints.Select(e => string.Equals(e.VirtualPortId, portId, StringComparison.OrdinalIgnoreCase)
                            ? e with { PreferredComPort = actual, Label = actual }
                            : e).ToArray()
                    };
                }
            }
            PersistStateLocked();
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
        return actual;
    }

    public IReadOnlyList<SerialRouteConfig> FindRoutesReferencingVirtualPort(string portId)
    {
        if (string.IsNullOrWhiteSpace(portId)) return [];
        lock (_stateGate)
        {
            return _routes
                .Where(r => r.Endpoints.Any(e => e.Kind == SerialEndpointKind.VirtualCom
                    && string.Equals(e.VirtualPortId, portId, StringComparison.OrdinalIgnoreCase)))
                .ToArray();
        }
    }

    public IReadOnlyList<SerialRouteConfig> FindRunningRoutesUsingPhysicalPort(string portName, string? excludeRouteId = null)
    {
        if (string.IsNullOrWhiteSpace(portName)) return [];
        lock (_stateGate)
        {
            return _routes
                .Where(r => !string.Equals(r.Id, excludeRouteId, StringComparison.OrdinalIgnoreCase)
                    && _runtimes.TryGetValue(r.Id, out var rt) && rt.IsRunning
                    && r.Endpoints.Any(e => e.Kind == SerialEndpointKind.PhysicalCom
                        && string.Equals(e.PhysicalPortName, portName, StringComparison.OrdinalIgnoreCase)))
                .ToArray();
        }
    }

    public async Task RemoveVirtualPortAsync(string portId, CancellationToken ct = default)
    {
        await _virtualHub.RemovePortAsync(portId, ct).ConfigureAwait(false);
        lock (_stateGate)
        {
            _savedVirtualPorts.RemoveAll(p => string.Equals(p.PortId, portId, StringComparison.OrdinalIgnoreCase));
            for (var i = 0; i < _routes.Count; i++)
            {
                var r = _routes[i];
                if (r.Endpoints.Any(e => string.Equals(e.VirtualPortId, portId, StringComparison.OrdinalIgnoreCase)))
                {
                    _routes[i] = r with
                    {
                        Endpoints = r.Endpoints.Select(e => string.Equals(e.VirtualPortId, portId, StringComparison.OrdinalIgnoreCase)
                            ? e with { VirtualPortId = string.Empty, VirtualSerialNumber = string.Empty, PreferredComPort = string.Empty, Label = "自动分配 COM" }
                            : e).ToArray()
                    };
                }
            }
            PersistStateLocked();
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task UpdateRouteAsync(SerialRouteConfig updated, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(updated);
        ValidateRouteConfig(updated);

        var wasRunning = false;
        lock (_stateGate)
        {
            if (_runtimes.TryGetValue(updated.Id, out var rt)) wasRunning = rt.IsRunning;
        }
        if (wasRunning) await StopRouteAsync(updated.Id, ct).ConfigureAwait(false);

        var prepared = await MaterializeVirtualEndpointsAsync(updated, ct).ConfigureAwait(false);
        lock (_stateGate)
        {
            var idx = _routes.FindIndex(r => string.Equals(r.Id, prepared.Id, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) throw new InvalidOperationException("路由不存在。");
            _routes[idx] = prepared;
            PersistStateLocked();
        }
        StateChanged?.Invoke(this, EventArgs.Empty);

        if (wasRunning) await StartRouteAsync(prepared.Id, ct).ConfigureAwait(false);
    }

    public void UpdateRouteMetadata(string routeId, bool? autoStart = null, MergeFramingMode? mergeFraming = null, bool? allowReverseWrite = null, string? name = null)
    {
        lock (_stateGate)
        {
            var idx = _routes.FindIndex(r => string.Equals(r.Id, routeId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return;
            var current = _routes[idx];
            _routes[idx] = current with
            {
                AutoStart = autoStart ?? current.AutoStart,
                MergeFraming = mergeFraming ?? current.MergeFraming,
                AllowReverseWrite = allowReverseWrite ?? current.AllowReverseWrite,
                Name = string.IsNullOrWhiteSpace(name) ? current.Name : name.Trim()
            };
            if (_runtimes.TryGetValue(routeId, out var rt))
                rt.UpdateLiveFlags(_routes[idx].MergeFraming, _routes[idx].AllowReverseWrite);
            PersistStateLocked();
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateCanvasLayout(string routeId, double hubX, double hubY, IReadOnlyDictionary<string, (double X, double Y)> endpointPositions)
    {
        lock (_stateGate)
        {
            var idx = _routes.FindIndex(r => string.Equals(r.Id, routeId, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return;
            var current = _routes[idx];
            var updatedEndpoints = current.Endpoints.Select(ep =>
                endpointPositions.TryGetValue(ep.Id, out var pos)
                    ? ep with { CanvasX = pos.X, CanvasY = pos.Y }
                    : ep).ToArray();
            _routes[idx] = current with { HubX = hubX, HubY = hubY, Endpoints = updatedEndpoints };
            PersistStateLocked();
        }
    }

    public async Task AddEndpointToRouteAsync(string routeId, SerialEndpointConfig endpoint, CancellationToken ct = default)
    {
        var current = GetRouteConfig(routeId) ?? throw new InvalidOperationException("未找到目标路由。");
        var activeCount = current.Endpoints.Count(e => e.Role != SerialEndpointRole.Monitor);
        if (endpoint.Role != SerialEndpointRole.Monitor && current.Mode == SerialRouteMode.Bridge && activeCount >= 2)
        {
            // Upgrading a 2-endpoint Bridge automatically into Bus when dropping a 3rd communication endpoint onto the wire.
            current = current with { Mode = SerialRouteMode.Bus };
        }
        var updated = current with { Endpoints = [.. current.Endpoints, endpoint] };
        await UpdateRouteAsync(updated, ct).ConfigureAwait(false);
    }

    public async Task RemoveEndpointFromRouteAsync(string routeId, string endpointId, CancellationToken ct = default)
    {
        var current = GetRouteConfig(routeId) ?? throw new InvalidOperationException("未找到目标路由。");
        var remaining = current.Endpoints.Where(e => !string.Equals(e.Id, endpointId, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (remaining.Count(e => e.Role != SerialEndpointRole.Monitor) < 2)
            throw new InvalidOperationException("路由至少需要保留 2 个通信端点；如需删除整条路由请点击「删除」。");
        await UpdateRouteAsync(current with { Endpoints = remaining }, ct).ConfigureAwait(false);
    }

    public async Task RemoveRouteAsync(string routeId, CancellationToken ct = default)
    {
        try
        {
            await StopRouteAsync(routeId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Ensure route deletion still removes configuration even if a failing port throws during teardown.
            System.Diagnostics.Trace.WriteLine($"SerialRouter RemoveRouteAsync StopRoute error: {ex}");
        }
        lock (_stateGate)
        {
            _routes.RemoveAll(r => string.Equals(r.Id, routeId, StringComparison.OrdinalIgnoreCase));
            _runtimes.Remove(routeId);
            PersistStateLocked();
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task StartRouteAsync(string routeId, CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var config = GetRouteConfig(routeId) ?? throw new InvalidOperationException("未找到路由配置。");

            RouteRuntime? existing;
            lock (_stateGate) _runtimes.TryGetValue(routeId, out existing);
            if (existing is { IsRunning: true }) return;

            var prepared = await MaterializeVirtualEndpointsAsync(config, ct).ConfigureAwait(false);
            lock (_stateGate)
            {
                var idx = _routes.FindIndex(r => string.Equals(r.Id, routeId, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) _routes[idx] = prepared;
                PersistStateLocked();
            }

            var runtime = new RouteRuntime(
                prepared,
                _serialPortService,
                _virtualHub,
                entry =>
                {
                    TrafficObserved?.Invoke(this, entry);
                },
                tap =>
                {
                    RouteTapObserved?.Invoke(this, tap);
                },
                () => StateChanged?.Invoke(this, EventArgs.Empty),
                () => Interlocked.Increment(ref _trafficSeq));

            lock (_stateGate) _runtimes[routeId] = runtime;

            try
            {
                await runtime.StartAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                await runtime.StopAsync().ConfigureAwait(false);
                StateChanged?.Invoke(this, EventArgs.Empty);
                throw;
            }
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopRouteAsync(string routeId, CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RouteRuntime? runtime;
            lock (_stateGate) _runtimes.TryGetValue(routeId, out runtime);
            if (runtime is null) return;
            await runtime.StopAsync().ConfigureAwait(false);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StartAutoStartRoutesAsync(CancellationToken ct = default)
    {
        var ids = SnapshotConfigs().Where(r => r.AutoStart).Select(r => r.Id).ToArray();
        foreach (var id in ids)
        {
            if (ct.IsCancellationRequested) break;
            try { await StartRouteAsync(id, ct).ConfigureAwait(false); }
            catch { /* keep startup resilient; individual route surfaces its LastError */ }
        }
    }

    public string ExportBackupJson()
    {
        SerialRouterWorkspaceDocument doc;
        lock (_stateGate)
        {
            doc = new SerialRouterWorkspaceDocument
            {
                Version = 1,
                VirtualPorts = [.. _savedVirtualPorts],
                Routes = [.. _routes]
            };
        }
        return JsonSerializer.Serialize(doc, JsonOptions);
    }

    public async Task<int> ImportBackupJsonAsync(string json, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(json)) throw new FormatException("备份 JSON 不能为空。");
        if (json.Length > 2 * 1024 * 1024) throw new FormatException("备份文件过大（上限 2 MiB）。");
        var doc = JsonSerializer.Deserialize<SerialRouterWorkspaceDocument>(json, JsonOptions)
            ?? throw new FormatException("无法解析串口拓扑备份格式。");
        if (doc.Routes.Count > 64) throw new FormatException("单次最多导入 64 条路由配置。");

        var importedRoutes = new List<SerialRouteConfig>();
        foreach (var r in doc.Routes)
        {
            if (r is null || r.Endpoints.Count < 2) continue;
            ValidateRouteConfig(r);
            importedRoutes.Add(r with
            {
                Id = string.IsNullOrWhiteSpace(r.Id) ? Guid.NewGuid().ToString("N")[..10] : r.Id
            });
        }

        // Stop currently running routes before replacing
        foreach (var existing in SnapshotConfigs())
            await StopRouteAsync(existing.Id, ct).ConfigureAwait(false);

        lock (_stateGate)
        {
            _routes.Clear();
            _runtimes.Clear();
            _routes.AddRange(importedRoutes);
            foreach (var vp in doc.VirtualPorts)
            {
                if (!_savedVirtualPorts.Any(p => string.Equals(p.SerialNumber, vp.SerialNumber, StringComparison.OrdinalIgnoreCase)))
                    _savedVirtualPorts.Add(vp);
            }
            PersistStateLocked();
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
        return importedRoutes.Count;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0) return;

        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        RouteRuntime[] active;
        try
        {
            _disposed = true;
            lock (_stateGate)
            {
                active = [.. _runtimes.Values];
                _runtimes.Clear();
                PersistStateLocked();
            }
        }
        finally
        {
            _lifecycleGate.Release();
            _lifecycleGate.Dispose();
        }

        foreach (var rt in active)
        {
            try { await rt.StopAsync().ConfigureAwait(false); } catch { }
        }
        if (_ownsVirtualHub)
            await _virtualHub.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<SerialRouteConfig> MaterializeVirtualEndpointsAsync(SerialRouteConfig config, CancellationToken ct)
    {
        var updated = new List<SerialEndpointConfig>(config.Endpoints.Count);
        foreach (var ep in config.Endpoints ?? [])
        {
            if (ep.Kind != SerialEndpointKind.VirtualCom)
            {
                updated.Add(ep);
                continue;
            }

            if ((!string.IsNullOrWhiteSpace(ep.VirtualPortId) && _virtualHub.TryGetPort(ep.VirtualPortId, out var existing))
                || (!string.IsNullOrWhiteSpace(ep.VirtualSerialNumber) && _virtualHub.TryGetPort(ep.VirtualSerialNumber, out existing))
                || (!string.IsNullOrWhiteSpace(ep.PreferredComPort) && _virtualHub.TryGetPort(ep.PreferredComPort, out existing)))
            {
                if (existing is not null)
                {
                    RememberVirtualPort(existing);
                    updated.Add(ep with
                    {
                        VirtualPortId = existing.PortId,
                        VirtualSerialNumber = existing.SerialNumber,
                        PreferredComPort = existing.ComPortName,
                        Label = string.IsNullOrWhiteSpace(ep.Label) || ep.Label.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                            ? existing.ComPortName
                            : ep.Label
                    });
                    continue;
                }
            }

            // Create new usbip-win2 virtual COM port on demand
            var created = await _virtualHub.CreatePortAsync(
                ep.PreferredComPort,
                string.IsNullOrWhiteSpace(ep.VirtualSerialNumber) ? null : ep.VirtualSerialNumber,
                string.IsNullOrWhiteSpace(ep.VirtualPortId) ? null : ep.VirtualPortId,
                ct).ConfigureAwait(false);
            RememberVirtualPort(created);
            updated.Add(ep with
            {
                VirtualPortId = created.PortId,
                VirtualSerialNumber = created.SerialNumber,
                PreferredComPort = created.ComPortName,
                Label = created.ComPortName
            });
        }
        return config with { Endpoints = updated };
    }

    private void RememberVirtualPort(UsbIpVirtualPort port)
    {
        lock (_stateGate)
        {
            var idx = _savedVirtualPorts.FindIndex(p => string.Equals(p.PortId, port.PortId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.SerialNumber, port.SerialNumber, StringComparison.OrdinalIgnoreCase));
            var rec = new SavedVirtualPortConfig(port.PortId, port.SerialNumber, port.ComPortName);
            if (idx >= 0) _savedVirtualPorts[idx] = rec;
            else _savedVirtualPorts.Add(rec);
            PersistStateLocked();
        }
    }

    private static void ValidateRouteConfig(SerialRouteConfig config)
    {
        var active = config.Endpoints?.Where(e => e.Role != SerialEndpointRole.Monitor).ToArray() ?? [];
        if (active.Length < 2)
            throw new ArgumentException("每条路由连接至少需要 2 个通信端点。");
        if (config.Mode == SerialRouteMode.Bridge && active.Length != 2)
            throw new ArgumentException("桥接模式必须恰好包含 2 个通信端点（监控分支除外）。");
        if (config.Mode == SerialRouteMode.Splitter && active.Count(e => e.Role == SerialEndpointRole.Primary) != 1)
            throw new ArgumentException("分流模式必须指定 1 个源端口。");
        if (config.Mode == SerialRouteMode.Merger && active.Count(e => e.Role == SerialEndpointRole.Primary) != 1)
            throw new ArgumentException("合并模式必须指定 1 个目标合并端口。");

        var physicalSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var virtualIdSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ep in config.Endpoints ?? [])
        {
            if (ep.Kind == SerialEndpointKind.PhysicalCom && !string.IsNullOrWhiteSpace(ep.PhysicalPortName))
            {
                if (!physicalSeen.Add(ep.PhysicalPortName.Trim()))
                    throw new ArgumentException($"同一条路由不能重复添加物理串口 {ep.PhysicalPortName.Trim().ToUpperInvariant()}。");
            }
            if (ep.Kind == SerialEndpointKind.VirtualCom && !string.IsNullOrWhiteSpace(ep.VirtualPortId))
            {
                if (!virtualIdSeen.Add(ep.VirtualPortId))
                    throw new ArgumentException("同一条路由不能重复添加相同的虚拟串口端口。");
            }
        }
    }

    private static SerialRouteRuntimeSnapshot BuildStoppedSnapshot(SerialRouteConfig cfg, VirtualSerialHub hub)
    {
        var eps = cfg.Endpoints.Select(ep => BuildStoppedEndpointSnapshot(ep, hub)).ToArray();
        return new SerialRouteRuntimeSnapshot(
            cfg.Id,
            cfg.Name,
            cfg.Mode,
            IsRunning: false,
            cfg.AutoStart,
            StatusText: "已停止",
            LastError: null,
            TotalBytesPerSecond: 0,
            TotalBytesForwarded: 0,
            Endpoints: eps);
    }

    public static SerialEndpointRuntimeSnapshot BuildStoppedEndpointSnapshot(SerialEndpointConfig ep, VirtualSerialHub hub)
    {
        var (name, subtitle, format) = DescribeEndpoint(ep, hub);
        return new SerialEndpointRuntimeSnapshot(ep.Id, ep.Kind, ep.Role, name, subtitle, format, false, false, 0, 0, 0, 0, 0, null);
    }

    public static (string Name, string Subtitle, string Format) DescribeEndpoint(SerialEndpointConfig ep, VirtualSerialHub hub)
    {
        switch (ep.Kind)
        {
            case SerialEndpointKind.VirtualCom:
                if (hub.TryGetPort(ep.VirtualPortId, out var vp) || hub.TryGetPort(ep.PreferredComPort, out vp))
                {
                    var snap = vp!.Snapshot();
                    return (snap.ComPortName, snap.IsClientOpen ? "虚拟 · 程序已打开" : "虚拟 · 就绪", snap.ClientFormatSummary);
                }
                return (string.IsNullOrWhiteSpace(ep.PreferredComPort) ? "虚拟 COM (待创建)" : ep.PreferredComPort, "虚拟 · usbip-win2", "自动适应");
            case SerialEndpointKind.PhysicalCom:
                var pChar = ep.Parity switch { Parity.Odd => 'O', Parity.Even => 'E', Parity.Mark => 'M', Parity.Space => 'S', _ => 'N' };
                var stop = ep.StopBits switch { StopBits.OnePointFive => "1.5", StopBits.Two => "2", _ => "1" };
                return (string.IsNullOrWhiteSpace(ep.PhysicalPortName) ? "未选串口" : ep.PhysicalPortName, "真实串口", $"{ep.BaudRate} {ep.DataBits}{pChar}{stop}");
            case SerialEndpointKind.TcpClient:
                return ($"TCP → {ep.Host}:{ep.Port}", "TCP 客户端", $"{ep.Host}:{ep.Port}");
            case SerialEndpointKind.TcpServer:
                return ($"TCP 监听 :{ep.Port}", "TCP 服务端", $"{ep.Host}:{ep.Port}");
            case SerialEndpointKind.Udp:
                return ($"UDP {ep.Host}:{ep.Port}", "UDP 端点", $"本机 :{ep.LocalPort}");
            case SerialEndpointKind.FileSource:
                var file = string.IsNullOrWhiteSpace(ep.FilePath) ? "未选文件" : Path.GetFileName(ep.FilePath);
                return (file, ep.LoopPlayback ? "文件 · 循环回放" : "文件 · 单次", $"{ep.BytesPerSecond} B/s");
            case SerialEndpointKind.Nmea0183Simulator:
                return ("NMEA 0183 模拟器", $"定位 {ep.Nmea0183.FixQuality} · {ep.Nmea0183.SpeedKnots:0.#} kn", $"{ep.Nmea0183.TalkerId} · {ep.Nmea0183.IntervalMs} ms");
            case SerialEndpointKind.Nmea2000Simulator:
                return ("NMEA 2000 模拟器", ep.Nmea2000.Format == Nmea2000WireFormat.SeaSmartPcdin ? "SeaSmart $PCDIN" : "Actisense ASCII", $"{ep.Nmea2000.IntervalMs} ms");
            default:
                return (ep.Label, ep.Kind.ToString(), string.Empty);
        }
    }

    private void LoadState()
    {
        if (string.IsNullOrEmpty(_settingsFilePath) || !File.Exists(_settingsFilePath)) return;
        try
        {
            var info = new FileInfo(_settingsFilePath);
            if (info.Length > 2 * 1024 * 1024) return;
            var json = File.ReadAllText(_settingsFilePath, Encoding.UTF8);
            var doc = JsonSerializer.Deserialize<SerialRouterWorkspaceDocument>(json, JsonOptions);
            if (doc is null || doc.Version != 1) return;
            lock (_stateGate)
            {
                _savedVirtualPorts.Clear();
                _savedVirtualPorts.AddRange(doc.VirtualPorts ?? []);
                _routes.Clear();
                foreach (var r in doc.Routes ?? [])
                {
                    if (r is not null && r.Endpoints is not null && r.Endpoints.Count(e => e.Role != SerialEndpointRole.Monitor) >= 2)
                        _routes.Add(r);
                }
            }
        }
        catch { /* Corrupted workspace file must never prevent startup */ }
    }

    private void PersistStateLocked()
    {
        if (string.IsNullOrEmpty(_settingsFilePath)) return;
        try
        {
            var dir = Path.GetDirectoryName(_settingsFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var doc = new SerialRouterWorkspaceDocument
            {
                Version = 1,
                VirtualPorts = [.. _savedVirtualPorts],
                Routes = [.. _routes]
            };
            var tmp = _settingsFilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(doc, JsonOptions), Encoding.UTF8);
            File.Move(tmp, _settingsFilePath, overwrite: true);
        }
        catch { }
    }

    // ==================== Route Runtime ====================

    private sealed class RouteRuntime
    {
        private readonly SerialRouteConfig _config;
        private readonly ISerialPortService _serialService;
        private readonly VirtualSerialHub _virtualHub;
        private readonly Action<SerialTrafficEntry> _onTraffic;
        private readonly Action<SerialRouteTapFrame> _onTap;
        private readonly Action _onChanged;
        private readonly Func<long> _nextSeq;

        private readonly object _trafficGate = new();
        private readonly LinkedList<SerialTrafficEntry> _traffic = new();
        private int _trafficBytes;
        private readonly List<EndpointRunner> _runners = [];
        private readonly ConcurrentDictionary<string, MemoryStream> _lineBuffers = new(StringComparer.OrdinalIgnoreCase);

        private CancellationTokenSource? _cts;
        private MergeFramingMode _mergeFraming;
        private bool _allowReverseWrite;
        private volatile bool _isRunning;
        private string? _lastError;
        private long _totalForwarded;

        public RouteRuntime(
            SerialRouteConfig config,
            ISerialPortService serialService,
            VirtualSerialHub virtualHub,
            Action<SerialTrafficEntry> onTraffic,
            Action<SerialRouteTapFrame> onTap,
            Action onChanged,
            Func<long> nextSeq)
        {
            _config = config;
            _serialService = serialService;
            _virtualHub = virtualHub;
            _onTraffic = onTraffic;
            _onTap = onTap;
            _onChanged = onChanged;
            _nextSeq = nextSeq;
            _mergeFraming = config.MergeFraming;
            _allowReverseWrite = config.AllowReverseWrite;
        }

        public bool IsRunning => _isRunning;

        public void UpdateLiveFlags(MergeFramingMode framing, bool allowReverse)
        {
            _mergeFraming = framing;
            _allowReverseWrite = allowReverse;
        }

        public async Task StartAsync(CancellationToken ct)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _lastError = null;
            _runners.Clear();

            try
            {
                foreach (var ep in _config.Endpoints)
                {
                    var runner = new EndpointRunner(ep, _config.Id, _config.Name, _serialService, _virtualHub, OnEndpointIncomingAsync, err =>
                    {
                        _lastError = err;
                        _onChanged();
                    });
                    _runners.Add(runner);
                }

                foreach (var runner in _runners)
                {
                    await runner.StartAsync(_cts.Token).ConfigureAwait(false);
                }

                _isRunning = true;
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                _isRunning = false;
                throw;
            }
        }

        public async Task StopAsync()
        {
            _isRunning = false;
            var cts = _cts;
            _cts = null;
            try { cts?.Cancel(); } catch { }

            foreach (var runner in _runners.ToArray())
            {
                try { await runner.StopAsync().ConfigureAwait(false); } catch { }
            }
            _runners.Clear();
            foreach (var buf in _lineBuffers.Values) buf.Dispose();
            _lineBuffers.Clear();
            cts?.Dispose();
        }

        public SerialTrafficEntry[] SnapshotTraffic()
        {
            lock (_trafficGate) return [.. _traffic];
        }

        public void ClearTraffic()
        {
            lock (_trafficGate)
            {
                _traffic.Clear();
                _trafficBytes = 0;
            }
        }

        public SerialRouteRuntimeSnapshot BuildSnapshot(SerialRouteConfig cfg, VirtualSerialHub hub)
        {
            var epSnaps = _runners.Count > 0
                ? _runners.Select(r => r.BuildSnapshot(hub)).ToArray()
                : cfg.Endpoints.Select(e => BuildStoppedEndpointSnapshot(e, hub)).ToArray();

            var totalBps = epSnaps.Sum(e => e.ReceiveBytesPerSecond + e.SendBytesPerSecond) / 2.0;
            var status = _isRunning
                ? "运行中"
                : !string.IsNullOrEmpty(_lastError) ? $"错误：{_lastError}" : "已停止";

            return new SerialRouteRuntimeSnapshot(
                cfg.Id,
                cfg.Name,
                cfg.Mode,
                _isRunning,
                cfg.AutoStart,
                status,
                _lastError,
                totalBps,
                Interlocked.Read(ref _totalForwarded),
                epSnaps);
        }

        private async Task OnEndpointIncomingAsync(EndpointRunner source, ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            if (payload.IsEmpty || !_isRunning) return;

            var bytes = payload.ToArray();
            if (source.Config.Role == SerialEndpointRole.Monitor)
            {
                // Passive monitor branches never feed external bytes back into bridged/routed endpoints.
                source.RecordDropped(bytes.Length);
                return;
            }

            RecordTraffic(source, bytes);

            var targets = ResolveTargets(source);
            if (targets.Count == 0) return;

            var chunksToForward = PrepareChunks(source, bytes);
            foreach (var chunk in chunksToForward)
            {
                Interlocked.Add(ref _totalForwarded, chunk.Length);
                foreach (var target in targets)
                {
                    await target.WriteAsync(chunk, ct).ConfigureAwait(false);
                }
            }
        }

        private List<EndpointRunner> ResolveTargets(EndpointRunner source)
        {
            var list = new List<EndpointRunner>();
            if (source.Config.Role == SerialEndpointRole.Monitor)
                return list;

            switch (_config.Mode)
            {
                case SerialRouteMode.Bridge:
                case SerialRouteMode.Bus:
                    foreach (var r in _runners)
                        if (!ReferenceEquals(r, source)) list.Add(r);
                    break;
                case SerialRouteMode.Splitter:
                    if (source.Config.Role == SerialEndpointRole.Primary)
                    {
                        foreach (var r in _runners)
                            if (!ReferenceEquals(r, source)) list.Add(r);
                    }
                    else if (_allowReverseWrite)
                    {
                        var primary = _runners.FirstOrDefault(r => r.Config.Role == SerialEndpointRole.Primary);
                        if (primary is not null) list.Add(primary);
                        foreach (var r in _runners)
                            if (r.Config.Role == SerialEndpointRole.Monitor) list.Add(r);
                    }
                    break;
                case SerialRouteMode.Merger:
                    if (source.Config.Role == SerialEndpointRole.Peer)
                    {
                        var primary = _runners.FirstOrDefault(r => r.Config.Role == SerialEndpointRole.Primary);
                        if (primary is not null) list.Add(primary);
                        foreach (var r in _runners)
                            if (r.Config.Role == SerialEndpointRole.Monitor) list.Add(r);
                    }
                    else if (_allowReverseWrite)
                    {
                        foreach (var r in _runners)
                            if (!ReferenceEquals(r, source)) list.Add(r);
                    }
                    break;
            }
            return list;
        }

        public async Task InjectToSideAsync(bool toPrimarySide, byte[] payload, CancellationToken ct)
        {
            if (!_isRunning || payload.Length == 0) return;
            var active = _runners.Where(r => r.Config.Role != SerialEndpointRole.Monitor).ToArray();
            if (active.Length == 0) return;

            var sideA = active.FirstOrDefault(r => r.Config.Role == SerialEndpointRole.Primary) ?? active[0];
            if (toPrimarySide)
            {
                await sideA.WriteAsync(payload, ct).ConfigureAwait(false);
                return;
            }

            var peerTargets = active.Where(r => !ReferenceEquals(r, sideA)).ToArray();
            foreach (var target in peerTargets)
                await target.WriteAsync(payload, ct).ConfigureAwait(false);
        }

        private IReadOnlyList<byte[]> PrepareChunks(EndpointRunner source, byte[] incoming)
        {
            // Apply line-delimited framing when merging multiple peer inputs into a single port
            var shouldFrameLines = _config.Mode == SerialRouteMode.Merger
                && source.Config.Role == SerialEndpointRole.Peer
                && _mergeFraming == MergeFramingMode.LineDelimited;

            if (!shouldFrameLines) return [incoming];

            var buffer = _lineBuffers.GetOrAdd(source.Config.Id, _ => new MemoryStream(256));
            lock (buffer)
            {
                var results = new List<byte[]>();
                for (var i = 0; i < incoming.Length; i++)
                {
                    var b = incoming[i];
                    buffer.WriteByte(b);
                    if (b == (byte)'\n' || buffer.Length >= MaxLineBufferBytes)
                    {
                        results.Add(buffer.ToArray());
                        buffer.SetLength(0);
                    }
                }
                return results;
            }
        }

        private void RecordTraffic(EndpointRunner source, byte[] data)
        {
            var seq = _nextSeq();
            var now = DateTimeOffset.Now;
            var sourceLabel = source.DisplayLabel;
            var entry = new SerialTrafficEntry(
                seq,
                now,
                _config.Id,
                source.Config.Id,
                sourceLabel,
                data.Length > 4096 ? data[..4096] : data);

            lock (_trafficGate)
            {
                _traffic.AddLast(entry);
                _trafficBytes += entry.Data.Length;
                while (_traffic.Count > MaxTrafficEntriesPerRoute || _trafficBytes > MaxTrafficBytesPerRoute)
                {
                    if (_traffic.First is null) break;
                    _trafficBytes -= _traffic.First.Value.Data.Length;
                    _traffic.RemoveFirst();
                }
            }
            _onTraffic(entry);

            var active = _runners.Where(r => r.Config.Role != SerialEndpointRole.Monitor).ToArray();
            var sideA = active.FirstOrDefault(r => r.Config.Role == SerialEndpointRole.Primary) ?? active.FirstOrDefault();
            var sideB = active.FirstOrDefault(r => !ReferenceEquals(r, sideA));
            bool isForward;
            string dirTag;
            switch (_config.Mode)
            {
                case SerialRouteMode.Bridge:
                    isForward = ReferenceEquals(source, sideA);
                    dirTag = isForward
                        ? (sideB is not null ? $"A→B {sourceLabel}→{sideB.DisplayLabel}" : $"A→B {sourceLabel}")
                        : (sideA is not null ? $"B→A {sourceLabel}→{sideA.DisplayLabel}" : $"B→A {sourceLabel}");
                    break;
                case SerialRouteMode.Splitter:
                    isForward = source.Config.Role == SerialEndpointRole.Primary;
                    dirTag = isForward ? $"A→B {sourceLabel}→输出" : $"B→A {sourceLabel}→源";
                    break;
                case SerialRouteMode.Merger:
                    isForward = source.Config.Role != SerialEndpointRole.Primary;
                    dirTag = isForward
                        ? (sideA is not null ? $"A→B {sourceLabel}→{sideA.DisplayLabel}" : $"A→B {sourceLabel}")
                        : $"B→A {sourceLabel}→输入";
                    break;
                default:
                    isForward = ReferenceEquals(source, sideA);
                    dirTag = isForward ? $"A→B {sourceLabel}→总线" : $"B→A {sourceLabel}→总线";
                    break;
            }
            _onTap(new SerialRouteTapFrame(seq, now, _config.Id, source.Config.Id, sourceLabel, dirTag, isForward, data));
        }
    }

    // ==================== Endpoint Runner ====================

    private sealed class EndpointRunner
    {
        private readonly SerialEndpointConfig _config;
        private readonly string _routeId;
        private readonly string _routeName;
        private readonly ISerialPortService _serialService;
        private readonly VirtualSerialHub _virtualHub;
        private readonly Func<EndpointRunner, ReadOnlyMemory<byte>, CancellationToken, Task> _onIncoming;
        private readonly Action<string> _onError;

        private readonly RollingRateMeter _rxMeter = new();
        private readonly RollingRateMeter _txMeter = new();
        private long _rxTotal;
        private long _txTotal;
        private long _dropped;
        private volatile bool _active;
        private string? _error;

        // Transport resources
        private UsbIpVirtualPort? _usbIpPort;
        private EventHandler<ReadOnlyMemory<byte>>? _usbIpHandler;
        private ISerialPortChannel? _physicalChannel;
        private EventHandler<ReadOnlyMemory<byte>>? _physicalHandler;
        private TcpListener? _tcpListener;
        private int _actualTcpPort;
        private readonly ConcurrentDictionary<Guid, TcpClient> _tcpServerClients = new();
        private TcpClient? _tcpClient;
        private readonly SemaphoreSlim _tcpWriteLock = new(1, 1);
        private UdpClient? _udpClient;
        private IPEndPoint? _udpLastPeer;
        private Task? _workerTask;
        private CancellationTokenSource? _localCts;

        public EndpointRunner(
            SerialEndpointConfig config,
            string routeId,
            string routeName,
            ISerialPortService serialService,
            VirtualSerialHub virtualHub,
            Func<EndpointRunner, ReadOnlyMemory<byte>, CancellationToken, Task> onIncoming,
            Action<string> onError)
        {
            _config = config;
            _routeId = routeId;
            _routeName = routeName;
            _serialService = serialService;
            _virtualHub = virtualHub;
            _onIncoming = onIncoming;
            _onError = onError;
        }

        public SerialEndpointConfig Config => _config;
        public string DisplayLabel => DescribeEndpoint(_config, _virtualHub).Name;

        public async Task StartAsync(CancellationToken routeToken)
        {
            _localCts = CancellationTokenSource.CreateLinkedTokenSource(routeToken);
            var ct = _localCts.Token;
            _error = null;

            switch (_config.Kind)
            {
                case SerialEndpointKind.VirtualCom:
                    StartVirtualCom(ct);
                    break;
                case SerialEndpointKind.PhysicalCom:
                    await StartPhysicalComAsync(ct).ConfigureAwait(false);
                    break;
                case SerialEndpointKind.TcpServer:
                    StartTcpServer(ct);
                    break;
                case SerialEndpointKind.TcpClient:
                    StartTcpClient(ct);
                    break;
                case SerialEndpointKind.Udp:
                    StartUdp(ct);
                    break;
                case SerialEndpointKind.FileSource:
                    _active = true;
                    _workerTask = Task.Run(() => RunFileSourceAsync(ct), ct);
                    break;
                case SerialEndpointKind.Nmea0183Simulator:
                    _active = true;
                    _workerTask = Task.Run(() => RunNmea0183Async(ct), ct);
                    break;
                case SerialEndpointKind.Nmea2000Simulator:
                    _active = true;
                    _workerTask = Task.Run(() => RunNmea2000Async(ct), ct);
                    break;
            }
        }

        public async Task WriteAsync(byte[] data, CancellationToken ct)
        {
            if (data.Length == 0 || !_active) return;

            try
            {
                switch (_config.Kind)
                {
                    case SerialEndpointKind.VirtualCom:
                        if (_usbIpPort is not null)
                        {
                            _usbIpPort.Device.EnqueueToCom(data);
                            RecordTx(data.Length);
                        }
                        break;
                    case SerialEndpointKind.PhysicalCom:
                        if (_physicalChannel is { IsOpen: true })
                        {
                            await _physicalChannel.SendAsync(data, ct).ConfigureAwait(false);
                            RecordTx(data.Length);
                        }
                        else Interlocked.Add(ref _dropped, data.Length);
                        break;
                    case SerialEndpointKind.TcpServer:
                        if (_tcpServerClients.IsEmpty) { Interlocked.Add(ref _dropped, data.Length); break; }
                        var sentAny = false;
                        foreach (var kvp in _tcpServerClients.ToArray())
                        {
                            try
                            {
                                await kvp.Value.GetStream().WriteAsync(data, ct).ConfigureAwait(false);
                                sentAny = true;
                            }
                            catch
                            {
                                if (_tcpServerClients.TryRemove(kvp.Key, out var dead)) dead.Dispose();
                            }
                        }
                        if (sentAny) RecordTx(data.Length);
                        else Interlocked.Add(ref _dropped, data.Length);
                        break;
                    case SerialEndpointKind.TcpClient:
                        await _tcpWriteLock.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            if (_tcpClient is { Connected: true })
                            {
                                await _tcpClient.GetStream().WriteAsync(data, ct).ConfigureAwait(false);
                                RecordTx(data.Length);
                            }
                            else Interlocked.Add(ref _dropped, data.Length);
                        }
                        finally { _tcpWriteLock.Release(); }
                        break;
                    case SerialEndpointKind.Udp:
                        if (_udpClient is not null)
                        {
                            var target = ResolveUdpTarget();
                            if (target is not null)
                            {
                                await _udpClient.SendAsync(data, target, ct).ConfigureAwait(false);
                                RecordTx(data.Length);
                            }
                            else Interlocked.Add(ref _dropped, data.Length);
                        }
                        break;
                    case SerialEndpointKind.FileSource:
                    case SerialEndpointKind.Nmea0183Simulator:
                    case SerialEndpointKind.Nmea2000Simulator:
                        // Read-only generators ignore reverse writes
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Interlocked.Add(ref _dropped, data.Length);
                _error = ex.Message;
            }
        }

        public async Task StopAsync()
        {
            _active = false;
            try { _localCts?.Cancel(); } catch { }

            if (_usbIpPort is not null)
            {
                if (_usbIpHandler is not null) _usbIpPort.Device.DataReceivedFromCom -= _usbIpHandler;
                _usbIpPort.Device.SetReady(false);
                _usbIpPort.SetUsage(null, null);
                _usbIpPort = null;
            }
            if (_physicalChannel is not null)
            {
                if (_physicalHandler is not null) _physicalChannel.DataReceived -= _physicalHandler;
                try { await _physicalChannel.CloseAsync().ConfigureAwait(false); } catch { }
                try { await _physicalChannel.DisposeAsync().ConfigureAwait(false); } catch { }
                _physicalChannel = null;
            }
            try { _tcpListener?.Stop(); } catch { }
            _tcpListener = null;
            foreach (var kvp in _tcpServerClients.ToArray())
            {
                try { kvp.Value.Dispose(); } catch { }
            }
            _tcpServerClients.Clear();
            try { _tcpClient?.Dispose(); } catch { }
            _tcpClient = null;
            try { _udpClient?.Dispose(); } catch { }
            _udpClient = null;

            if (_workerTask is not null)
            {
                try { await _workerTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
                _workerTask = null;
            }
            _localCts?.Dispose();
            _localCts = null;
            _tcpWriteLock.Dispose();
        }

        public SerialEndpointRuntimeSnapshot BuildSnapshot(VirtualSerialHub hub)
        {
            var (name, subtitle, format) = DescribeEndpoint(_config, hub);
            if (_config.Kind == SerialEndpointKind.TcpServer && _actualTcpPort > 0)
            {
                name = $"TCP 监听 :{_actualTcpPort}";
                format = $"{_config.Host}:{_actualTcpPort}";
            }
            var clientAttached = _config.Kind switch
            {
                SerialEndpointKind.VirtualCom => _usbIpPort?.Device.PeerState.IsOpen == true,
                SerialEndpointKind.TcpServer => !_tcpServerClients.IsEmpty,
                SerialEndpointKind.TcpClient => _tcpClient?.Connected == true,
                _ => _active
            };
            var dropped = Interlocked.Read(ref _dropped) + (_usbIpPort?.Device.DroppedBytes ?? 0);
            return new SerialEndpointRuntimeSnapshot(
                _config.Id,
                _config.Kind,
                _config.Role,
                name,
                subtitle,
                format,
                _active,
                clientAttached,
                Interlocked.Read(ref _txTotal),
                Interlocked.Read(ref _rxTotal),
                dropped,
                _txMeter.GetRateBytesPerSecond(),
                _rxMeter.GetRateBytesPerSecond(),
                _error);
        }

        private void StartVirtualCom(CancellationToken ct)
        {
            if (!_virtualHub.TryGetPort(_config.VirtualPortId, out var port)
                && !_virtualHub.TryGetPort(_config.VirtualSerialNumber, out port)
                && !_virtualHub.TryGetPort(_config.PreferredComPort, out port))
            {
                throw new InvalidOperationException($"未找到虚拟串口 {_config.PreferredComPort}。");
            }

            if (!string.IsNullOrEmpty(port!.InUseByRouteId) && !string.Equals(port.InUseByRouteId, _routeId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"虚拟串口 {port.ComPortName} 正被“{port.InUseByRouteName}”占用。");

            _usbIpPort = port;
            port.SetUsage(_routeId, _routeName);
            port.Device.SetReady(true);
            _usbIpHandler = (_, bytes) =>
            {
                RecordRx(bytes.Length);
                _ = _onIncoming(this, bytes, ct);
            };
            port.Device.DataReceivedFromCom += _usbIpHandler;
            _active = true;
        }

        private async Task StartPhysicalComAsync(CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(_config.PhysicalPortName))
                throw new ArgumentException("请选择真实串口设备。");
            var settings = new SerialPortSettings
            {
                PortName = _config.PhysicalPortName,
                BaudRate = Math.Clamp(_config.BaudRate, 50, 12_000_000),
                DataBits = Math.Clamp(_config.DataBits, 5, 8),
                Parity = _config.Parity,
                StopBits = _config.StopBits == StopBits.None ? StopBits.One : _config.StopBits,
                Handshake = _config.Handshake
            };
            var channel = _serialService.CreateChannel(settings);
            _physicalHandler = (_, bytes) =>
            {
                RecordRx(bytes.Length);
                _ = _onIncoming(this, bytes, ct);
            };
            channel.DataReceived += _physicalHandler;
            try
            {
                await channel.OpenAsync(ct).ConfigureAwait(false);
                _physicalChannel = channel;
                _active = true;
            }
            catch
            {
                channel.DataReceived -= _physicalHandler;
                await channel.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private void StartTcpServer(CancellationToken ct)
        {
            var bindIp = IPAddress.TryParse(_config.Host, out var ip) ? ip : IPAddress.Any;
            var listener = new TcpListener(bindIp, Math.Clamp(_config.Port, 0, 65535));
            listener.Start();
            _actualTcpPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            _tcpListener = listener;
            _active = true;
            _workerTask = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                        client.NoDelay = true;
                        var id = Guid.NewGuid();
                        _tcpServerClients[id] = client;
                        _ = Task.Run(() => PumpTcpReadAsync(id, client, ct), ct);
                    }
                    catch (OperationCanceledException) { break; }
                    catch (ObjectDisposedException) { break; }
                    catch (Exception ex) { _error = ex.Message; await Task.Delay(200, ct).ConfigureAwait(false); }
                }
            }, ct);
        }

        private void StartTcpClient(CancellationToken ct)
        {
            _active = true;
            _workerTask = Task.Run(async () =>
            {
                var buffer = new byte[4096];
                while (!ct.IsCancellationRequested)
                {
                    TcpClient? client = null;
                    try
                    {
                        client = new TcpClient { NoDelay = true };
                        await client.ConnectAsync(_config.Host, Math.Clamp(_config.Port, 1, 65535), ct).ConfigureAwait(false);
                        await _tcpWriteLock.WaitAsync(ct).ConfigureAwait(false);
                        try { _tcpClient = client; } finally { _tcpWriteLock.Release(); }
                        _error = null;
                        var stream = client.GetStream();
                        while (!ct.IsCancellationRequested)
                        {
                            var n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                            if (n == 0) break;
                            RecordRx(n);
                            await _onIncoming(this, buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex) { _error = ex.Message; }
                    finally
                    {
                        await _tcpWriteLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                        try { if (ReferenceEquals(_tcpClient, client)) _tcpClient = null; } finally { _tcpWriteLock.Release(); }
                        client?.Dispose();
                    }
                    try { await Task.Delay(1000, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                }
            }, ct);
        }

        private void StartUdp(CancellationToken ct)
        {
            var localIp = IPAddress.TryParse(_config.LocalHost, out var ip) ? ip : IPAddress.Any;
            var udp = new UdpClient(new IPEndPoint(localIp, Math.Clamp(_config.LocalPort, 0, 65535)));
            _udpClient = udp;
            _active = true;
            _workerTask = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        var result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                        _udpLastPeer = result.RemoteEndPoint;
                        if (result.Buffer.Length > 0)
                        {
                            RecordRx(result.Buffer.Length);
                            await _onIncoming(this, result.Buffer, ct).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch (ObjectDisposedException) { break; }
                    catch (Exception ex) { _error = ex.Message; }
                }
            }, ct);
        }

        private async Task PumpTcpReadAsync(Guid id, TcpClient client, CancellationToken ct)
        {
            var buffer = new byte[4096];
            try
            {
                var stream = client.GetStream();
                while (!ct.IsCancellationRequested)
                {
                    var n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (n == 0) break;
                    RecordRx(n);
                    await _onIncoming(this, buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                }
            }
            catch { }
            finally
            {
                if (_tcpServerClients.TryRemove(id, out var removed)) removed.Dispose();
            }
        }

        private async Task RunFileSourceAsync(CancellationToken ct)
        {
            try
            {
                await FileReplayRunner.RunAsync(_config, async (chunk, token) =>
                {
                    RecordRx(chunk.Length);
                    await _onIncoming(this, chunk, token).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _error = ex.Message;
                _onError(ex.Message);
            }
        }

        private async Task RunNmea0183Async(CancellationToken ct)
        {
            var generator = new Nmea0183Generator(_config.Nmea0183);
            var intervalMs = Math.Clamp(_config.Nmea0183.IntervalMs, 50, 60_000);
            var last = DateTimeOffset.UtcNow;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var now = DateTimeOffset.UtcNow;
                    var dt = (now - last).TotalSeconds;
                    last = now;
                    var text = generator.NextBatch(now, dt);
                    var bytes = Encoding.ASCII.GetBytes(text);
                    RecordRx(bytes.Length);
                    await _onIncoming(this, bytes, ct).ConfigureAwait(false);
                    await Task.Delay(intervalMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { _error = ex.Message; _onError(ex.Message); break; }
            }
        }

        private async Task RunNmea2000Async(CancellationToken ct)
        {
            var generator = new Nmea2000Generator(_config.Nmea2000);
            var intervalMs = Math.Clamp(_config.Nmea2000.IntervalMs, 50, 60_000);
            var last = DateTimeOffset.UtcNow;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var now = DateTimeOffset.UtcNow;
                    var dt = (now - last).TotalSeconds;
                    last = now;
                    var text = generator.NextBatch(now, dt);
                    var bytes = Encoding.ASCII.GetBytes(text);
                    RecordRx(bytes.Length);
                    await _onIncoming(this, bytes, ct).ConfigureAwait(false);
                    await Task.Delay(intervalMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { _error = ex.Message; _onError(ex.Message); break; }
            }
        }

        private IPEndPoint? ResolveUdpTarget()
        {
            if (_config.Port is > 0 and <= 65535 && IPAddress.TryParse(_config.Host, out var ip) && !ip.Equals(IPAddress.Any))
                return new IPEndPoint(ip, _config.Port);
            return _udpLastPeer;
        }

        public void RecordDropped(int count)
        {
            if (count > 0) Interlocked.Add(ref _dropped, count);
        }

        private void RecordRx(int count)
        {
            Interlocked.Add(ref _rxTotal, count);
            _rxMeter.Add(count);
        }

        private void RecordTx(int count)
        {
            Interlocked.Add(ref _txTotal, count);
            _txMeter.Add(count);
        }
    }

    private sealed class RollingRateMeter
    {
        private readonly object _sync = new();
        private readonly Queue<(long TickMs, int Bytes)> _samples = new();
        private long _windowBytes;

        public void Add(int bytes)
        {
            if (bytes <= 0) return;
            var now = Environment.TickCount64;
            lock (_sync)
            {
                _samples.Enqueue((now, bytes));
                _windowBytes += bytes;
                TrimLocked(now);
            }
        }

        public double GetRateBytesPerSecond()
        {
            var now = Environment.TickCount64;
            lock (_sync)
            {
                TrimLocked(now);
                return _windowBytes; // 1000 ms sliding window == bytes/sec
            }
        }

        private void TrimLocked(long nowMs)
        {
            while (_samples.Count > 0 && nowMs - _samples.Peek().TickMs > 1000)
                _windowBytes -= _samples.Dequeue().Bytes;
        }
    }
}
