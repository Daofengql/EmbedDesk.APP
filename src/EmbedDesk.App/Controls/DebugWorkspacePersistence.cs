using System.IO;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Diagnostics;

namespace EmbedDesk.App.Controls;

public partial class DebugAssistantWorkspace
{
    private bool _restoringWorkspace;

    internal void SaveWorkspaceState(bool allowClosing = false)
    {
        if (_vm is null || _closing && !allowClosing || _restoringWorkspace) return;
        var tabs = Tabs.ToArray();
        var records = new List<DebugTabState>();
        foreach (var tab in tabs)
        {
            var kind = SessionKind(tab);
            DebugToolEndpoint? endpoint = null;
            try { endpoint = CaptureConnection(tab); }
            catch (Exception ex) when (ex is FormatException or OverflowException) { }
            records.Add(new()
            {
                Kind = kind,
                CustomTitle = tab.Owner is SerialSessionViewModel serial ? serial.CustomTitle : tab.HasCustomName ? tab.Name : "",
                Endpoint = endpoint,
                Network = tab.Owner is NetworkSessionViewModel network ? DebugTabState.CaptureNetwork(network.Options) : null,
                ShellMode = tab.Owner is SerialSessionViewModel { ShellMode: true },
                HttpServer = tab.Owner is HttpServerView http ? http.ExportPreferences() : null,
                Bluetooth = tab.Owner switch
                {
                    BleDebugView ble => ble.ExportConfig(),
                    BluetoothSppView spp => spp.ExportConfig(),
                    _ => null
                }
            });
        }
        _vm.WorkspaceState.SaveDebug(records.ToArray(), Array.IndexOf(tabs, _selectedTab));
    }

    private static DebugSessionKind SessionKind(DebugSessionTab tab) => tab.Owner switch
    {
        SerialSessionViewModel => DebugSessionKind.Serial,
        PidDebugView => DebugSessionKind.Pid,
        CameraDebugView => DebugSessionKind.Camera,
        HttpServerView => DebugSessionKind.HttpServer,
        BleDebugView => DebugSessionKind.Ble,
        BluetoothSppView => DebugSessionKind.BluetoothSpp,
        NetworkSessionViewModel network => network.Options.Protocol == TransportProtocol.Mqtt ? DebugSessionKind.Mqtt
            : network.TreatAsHttp ? network.Options.Mode == TransportMode.Server ? DebugSessionKind.HttpServer : DebugSessionKind.HttpClient
            : network.Options.Mode == TransportMode.Server ? DebugSessionKind.NetworkServer : DebugSessionKind.NetworkClient,
        _ => throw new InvalidOperationException("不支持的调试标签。")
    };

    private void RestoreWorkspaceState()
    {
        if (_vm is null || _vm.DebugWorkspaceRestored) return;
        _vm.DebugWorkspaceRestored = true;
        var state = _vm.WorkspaceState.Snapshot();
        var restored = new List<DebugSessionTab>();
        foreach (var saved in state.DebugTabs ?? [])
        {
            if (saved is null || !Enum.IsDefined(saved.Kind)) continue;
            try
            {
                DebugSessionTab? tab;
                if (saved.Kind == DebugSessionKind.Serial)
                {
                    if (saved.Endpoint is { } serialEndpoint)
                    {
                        if (serialEndpoint.Transport != DebugToolTransport.Serial) continue;
                        DebugConnectionPreset.Validate(serialEndpoint, allowUnconfiguredSerial: true);
                    }
                    var serial = _vm.AddSerialSession();
                    serial.ShellMode = saved.ShellMode;
                    serial.CustomTitle = saved.CustomTitle;
                    if (saved.Endpoint?.Serial is { PortName.Length: > 0 } settings)
                    {
                        ApplySerialSettings(serial, settings);
                    }
                    else serial.SelectedSerialPort = null;
                    tab = _byOwner.GetValueOrDefault(serial);
                }
                else if (saved.Kind is DebugSessionKind.Pid or DebugSessionKind.Camera)
                {
                    if (saved.Endpoint is { } toolEndpoint)
                    {
                        DebugConnectionPreset.Validate(toolEndpoint, allowUnconfiguredSerial: true);
                        if (toolEndpoint.Transport == DebugToolTransport.UdpListen) continue;
                    }
                    tab = saved.Kind == DebugSessionKind.Pid ? AddPidSession() : AddCameraSession();
                    if (tab is not null && saved.Endpoint is { } endpoint
                        && (endpoint.Transport != DebugToolTransport.Serial || !string.IsNullOrWhiteSpace(endpoint.Serial?.PortName)))
                        ToolConnection(tab)!.ApplyEndpoint(endpoint);
                }
                else if (saved.Kind == DebugSessionKind.HttpServer)
                {
                    HttpServerToolPreferences prefs;
                    if (saved.HttpServer is { } savedHttp)
                    {
                        if (savedHttp.Port is < 0 or > 65535 || !System.Net.IPAddress.TryParse(savedHttp.ListenAddress, out _))
                            throw new ArgumentException("HTTP 服务端参数无效。");
                        prefs = savedHttp;
                    }
                    else if (saved.Network is { } legacyHttp && Enum.IsDefined(legacyHttp.Protocol) && Enum.IsDefined(legacyHttp.Mode))
                    {
                        DebugConnectionPreset.Validate(DebugConnectionPreset.FromOptions(legacyHttp));
                        prefs = HttpServerView.BuildDefaultPreferences() with
                        {
                            ListenAddress = legacyHttp.LocalHost,
                            Port = legacyHttp.LocalPort
                        };
                    }
                    else continue;
                    tab = AddHttpServerSession(prefs, select: false);
                }
                else if (saved.Kind == DebugSessionKind.Ble)
                {
                    tab = AddBleSession(saved.Bluetooth, select: false);
                }
                else if (saved.Kind == DebugSessionKind.BluetoothSpp)
                {
                    tab = AddBluetoothSppSession(saved.Bluetooth, select: false);
                }
                else if (saved.Network is { } network && Enum.IsDefined(network.Protocol) && Enum.IsDefined(network.Mode))
                {
                    DebugConnectionPreset.Validate(DebugConnectionPreset.FromOptions(network));
                    var session = _vm.AddNetworkSession(DebugTabState.CaptureNetwork(network));
                    tab = _byOwner.GetValueOrDefault(session);
                }
                else continue;
                if (tab is null) continue;
                if (!string.IsNullOrWhiteSpace(saved.CustomTitle) && tab.Owner is not SerialSessionViewModel)
                {
                    tab.Name = saved.CustomTitle;
                    tab.HasCustomName = true;
                }
                restored.Add(tab);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException) { ShowWorkspaceError("部分标签参数不可用，请检查连接设置。"); }
        }
        for (var index = 0; index < restored.Count; index++) Tabs.Move(Tabs.IndexOf(restored[index]), index);
        if (restored.Count > 0) SelectTab(restored[Math.Clamp(state.DebugSelectedIndex, 0, restored.Count - 1)]);
    }

    private static void ApplySerialSettings(SerialSessionViewModel serial, SerialPortSettings settings)
    {
        var row = serial.SerialPorts.FirstOrDefault(port => string.Equals(port.PortName, settings.PortName, StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            row = new(new(settings.PortName, settings.PortName, "设备尚未上线", null)) { IsAvailable = false };
            serial.SerialPorts.Add(row);
        }
        serial.SelectedSerialPort = row;
        row.BaudRate = settings.BaudRate; row.CustomBaudRate = 0; row.DataBits = settings.DataBits;
        row.Parity = settings.Parity; row.StopBits = settings.StopBits; row.Handshake = settings.Handshake;
    }
}
