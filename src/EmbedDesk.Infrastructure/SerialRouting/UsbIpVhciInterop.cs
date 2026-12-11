using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using EmbedDesk.Infrastructure.Serial;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace EmbedDesk.Infrastructure.SerialRouting;

/// <summary>
/// Diagnostic summary of Windows system virtual serial driver (usbip-win2 VHCI + inbox usbser).
/// </summary>
public sealed record VirtualDriverDiagnostics(
    bool IsAdministrator,
    bool UsbIpServiceInstalled,
    bool UsbIpVhciAvailable,
    bool UsbSerServiceInstalled,
    int ActiveUsbIpDevices,
    string UsbIpInterfacePath,
    string Summary,
    string? ErrorDetail);

/// <summary>An active device imported by usbip-win2's UDE VHCI controller.</summary>
public sealed record VhciImportedDevice(
    int Port,
    uint LocationHash,
    string BusId,
    string Service,
    string Host,
    string Serial,
    uint DeviceId,
    int Speed,
    ushort VendorId,
    ushort ProductId);

/// <summary>Abstracts kernel VHCI / PnP registry operations for real Windows execution and deterministic tests.</summary>
public interface IVhciDriverTransport
{
    VirtualDriverDiagnostics ProbeDiagnostics();
    int Attach(string host, int tcpPort, string busId, string? serialNumber, bool once = true);
    bool Detach(int vhciPort);
    IReadOnlyList<VhciImportedDevice> GetImportedDevices();
    string? FindComPortByUsbSerial(string serialNumber, ushort vendorId = UsbIpCdcAcmConstants.VendorId, ushort productId = UsbIpCdcAcmConstants.ProductId);
    bool TryRenameComPort(string serialNumber, string targetComPort, ushort vendorId, ushort productId, out string error);
}

/// <summary>
/// Native Win32 SetupAPI + IOCTL interface for vadimgrn/usbip-win2 (BSD-2-Clause, commit 77a781ea).
/// Layout &amp; IOCTL definitions adapted from include/usbip/vhci.h and include/usbip/consts.h.
/// </summary>
public sealed class WindowsUsbIpVhciTransport : IVhciDriverTransport
{
    // DEFINE_GUID(GUID_DEVINTERFACE_USBIP_VHCI, 0xB4030C06, 0xDC5F, 0x4FCC, 0x87, 0xEB, 0xE5, 0x51, 0x5A, 0x09, 0x35, 0xC0)
    internal static readonly Guid VhciInterfaceGuid = new(0xB4030C06, 0xDC5F, 0x4FCC, 0x87, 0xEB, 0xE5, 0x51, 0x5A, 0x09, 0x35, 0xC0);

    // CTL_CODE(FILE_DEVICE_UNKNOWN=0x22, function, METHOD_BUFFERED=0, FILE_READ_DATA|FILE_WRITE_DATA=3)
    public const uint IoctlPluginHardware = 0x0022E000;       // 0x800
    public const uint IoctlPlugoutHardware = 0x0022E004;      // 0x801
    public const uint IoctlGetImportedDevices = 0x0022E008;   // 0x802
    public const uint IoctlStopAttachAttempts = 0x0022E014;   // 0x805
    public const uint IoctlPluginHardwareOnce = 0x0022E018;   // 0x806

    internal const int BusIdSize = 32;
    internal const int ServiceSize = 32;
    internal const int HostSize = 1025;
    internal const int SerialBufSize = 16;

    // Exact MSVC x64 default-packed struct sizes across vadimgrn/usbip-win2 releases:
    // - V0981  (v.0.9.8.1, commit 6b3af1f2): plugin_hardware = 1124, imported_device = 1132 (get_imported_devices.size = 1136)
    // - Master (post-09/27/2026, commit f363ba24+): plugin_hardware = 1120, imported_device = 1132 (get_imported_devices.size = 1136)
    // - V0980  (v.0.9.8.0): plugin_hardware = 1120 (no location_hash), imported_device = 1128 (size = 1132)
    // - V0978  (<= v.0.9.7.8): plugin_hardware = 1116 (no location_hash/wsk_events), imported_device = 1128 (size = 1132)
    public const int PluginHardwareSizeV0981 = 1124;
    public const int PluginHardwareSizeMaster = 1120;
    public const int PluginHardwareSizeV0980 = 1120;
    public const int PluginHardwareSizeV0978 = 1116;
    internal const int PluginHardwareOutSize = 8; // offsetof(port) + sizeof(port)
    internal const int PlugoutHardwareSize = 8;
    public const int ImportedDeviceSizeModern = 1132;
    public const int ImportedDeviceSizeLegacy = 1128;
    internal const int ImportedDevicesHeaderSize = 4;

    private const uint DigcfPresent = 0x00000002;
    private const uint DigcfDeviceInterface = 0x00000010;
    private const uint GenericReadWrite = 0xC0000000;
    private const uint FileShareReadWrite = 0x00000003;
    private const uint OpenExisting = 3;
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorBadLength = 24;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorInvalidUserBuffer = 1784;

    private VhciAbiLayout? _detectedAbi;

    public enum VhciAbiLayout
    {
        V0981,
        Master,
        V0980,
        V0978
    }

    public VirtualDriverDiagnostics ProbeDiagnostics()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new(false, false, false, false, 0, string.Empty, "仅支持 Windows 系统。", "Unsupported OS");
        }

        var isAdmin = CheckAdministrator();
        var usbIpService = RegistryKeyExists(@"SYSTEM\CurrentControlSet\Services\usbip2_ude");
        var usbSerService = RegistryKeyExists(@"SYSTEM\CurrentControlSet\Services\usbser");
        var interfacePath = FindVhciDevicePath() ?? string.Empty;
        var vhciAvailable = false;
        var activeDevices = 0;
        string? error = null;

        if (!string.IsNullOrEmpty(interfacePath))
        {
            try
            {
                using var handle = OpenVhciHandle(interfacePath);
                vhciAvailable = true;
                activeDevices = ReadImportedDevices(handle).Count;
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
        }

        var summary = vhciAvailable
            ? $"usbip-win2 虚拟 USB 控制器就绪（当前挂载 {activeDevices} 台虚拟设备）"
            : usbIpService
                ? "已安装 usbip2_ude 驱动服务，但未检测到活动 VHCI 设备接口（请确认设备管理器中 USBip 虚拟控制器已启用）。"
                : "未检测到 usbip-win2 驱动：物理串口、TCP/UDP、文件与 NMEA 路由可直接使用；创建系统虚拟 COM 需先安装微软签名的 usbip-win2。";

        return new VirtualDriverDiagnostics(
            isAdmin,
            usbIpService,
            vhciAvailable,
            usbSerService,
            activeDevices,
            interfacePath,
            summary,
            error);
    }

    public int Attach(string host, int tcpPort, string busId, string? serialNumber, bool once = true)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("虚拟串口驱动仅支持 Windows。");
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("USB/IP 主机地址不能为空。", nameof(host));
        if (tcpPort is <= 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(tcpPort));
        if (string.IsNullOrWhiteSpace(busId)) throw new ArgumentException("BusId 不能为空。", nameof(busId));

        var path = FindVhciDevicePath()
            ?? throw new IOException("未检测到 usbip-win2 虚拟 USB 控制器（usbip2_ude）。请先在“诊断”中自动下载安装驱动。");

        var service = tcpPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var response = new byte[PluginHardwareOutSize];

        using var handle = OpenVhciHandle(path);
        var ioctl = once ? IoctlPluginHardwareOnce : IoctlPluginHardware;

        // Probe get_imported_devices once if ABI is unknown so we distinguish modern (1132 B) vs legacy (1128 B) layouts.
        var candidates = GetAttachAbiCandidates(handle);
        Win32Exception? lastAbiError = null;

        foreach (var layout in candidates)
        {
            // Our software CDC-ACM device already serves its own UTF-16LE USB String Descriptor #3 (iSerialNumber),
            // so leave the kernel serial-override field empty to let usbhub3 read descriptor #3 directly.
            var request = BuildPluginHardwareBuffer(host, service, busId, serial: null, wskEvents: false, layout);
            Array.Clear(response);
            if (Native.DeviceIoControl(handle, ioctl, request, request.Length, response, response.Length, out var returned, IntPtr.Zero))
            {
                if (returned != PluginHardwareOutSize)
                    throw new IOException($"usbip-win2 驱动响应长度异常（期望 {PluginHardwareOutSize}，实际 {returned}）。");

                var port = BinaryPrimitives.ReadInt32LittleEndian(response.AsSpan(4, 4));
                if (port <= 0)
                    throw new IOException("usbip-win2 未返回有效的虚拟控制器端口号。");

                _detectedAbi = layout;
                return port;
            }

            var err = Marshal.GetLastWin32Error();
            if (IsAbiOrBufferLengthError(err))
            {
                lastAbiError = new Win32Exception(err, $"usbip-win2 挂载虚拟串口失败（Win32 错误 {err}，ABI={layout}）。");
                continue;
            }

            throw new Win32Exception(err, $"usbip-win2 挂载虚拟串口失败（Win32 错误 {err}）。");
        }

        if (lastAbiError is not null) throw lastAbiError;
        throw new IOException("usbip-win2 驱动 ABI 不匹配，未能挂载虚拟串口。");
    }

    public bool Detach(int vhciPort)
    {
        if (!OperatingSystem.IsWindows() || vhciPort <= 0) return false;
        var path = FindVhciDevicePath();
        if (string.IsNullOrEmpty(path)) return false;

        using var handle = OpenVhciHandle(path);
        var request = BuildPlugoutHardwareBuffer(vhciPort);
        return Native.DeviceIoControl(handle, IoctlPlugoutHardware, request, request.Length, null, 0, out _, IntPtr.Zero);
    }

    public IReadOnlyList<VhciImportedDevice> GetImportedDevices()
    {
        if (!OperatingSystem.IsWindows()) return [];
        var path = FindVhciDevicePath();
        if (string.IsNullOrEmpty(path)) return [];
        using var handle = OpenVhciHandle(path);
        return ReadImportedDevices(handle);
    }

    public string? FindComPortByUsbSerial(string serialNumber, ushort vendorId = UsbIpCdcAcmConstants.VendorId, ushort productId = UsbIpCdcAcmConstants.ProductId)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(serialNumber)) return null;
        var activePorts = ReadActiveSerialCommPorts();
        var enumPrefix = $@"SYSTEM\CurrentControlSet\Enum\USB\VID_{vendorId:X4}&PID_{productId:X4}";
        using var vidPidKey = Registry.LocalMachine.OpenSubKey(enumPrefix);
        if (vidPidKey is null) return null;

        foreach (var instanceName in vidPidKey.GetSubKeyNames())
        {
            if (!instanceName.Equals(serialNumber, StringComparison.OrdinalIgnoreCase)
                && !instanceName.Contains(serialNumber, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            using var instanceKey = vidPidKey.OpenSubKey(instanceName);
            var port = ReadPortNameFromInstance(instanceKey);
            if (!string.IsNullOrEmpty(port) && activePorts.Contains(port))
                return port;
        }

        // Also check composite MI_00 subkeys if Windows loaded usbccgp.
        var compositePrefix = $@"SYSTEM\CurrentControlSet\Enum\USB\VID_{vendorId:X4}&PID_{productId:X4}&MI_00";
        using var compositeKey = Registry.LocalMachine.OpenSubKey(compositePrefix);
        if (compositeKey is not null)
        {
            foreach (var instanceName in compositeKey.GetSubKeyNames())
            {
                using var instanceKey = compositeKey.OpenSubKey(instanceName);
                var parentPrefix = instanceKey?.GetValue("ParentIdPrefix") as string;
                var port = ReadPortNameFromInstance(instanceKey);
                if (!string.IsNullOrEmpty(port) && activePorts.Contains(port)
                    && (instanceName.Contains(serialNumber, StringComparison.OrdinalIgnoreCase)
                        || MatchesParentSerial(vidPidKey, serialNumber, parentPrefix)))
                {
                    return port;
                }
            }
        }

        return null;
    }

    public bool TryRenameComPort(string serialNumber, string targetComPort, ushort vendorId, ushort productId, out string error)
    {
        error = string.Empty;
        if (!OperatingSystem.IsWindows()) { error = "仅支持 Windows 系统。"; return false; }
        targetComPort = targetComPort.Trim().ToUpperInvariant();
        if (!VirtualSerialPortNames.IsComName(targetComPort) || !int.TryParse(targetComPort.AsSpan(3), out var targetNum) || targetNum is < 1 or > 256)
        {
            error = "目标端口号必须为 COM1–COM256。";
            return false;
        }

        var activePorts = ReadActiveSerialCommPorts();
        if (activePorts.Contains(targetComPort))
        {
            error = $"{targetComPort} 当前已被系统或设备占用，请选择其他空闲编号。";
            return false;
        }

        var enumPrefix = $@"SYSTEM\CurrentControlSet\Enum\USB\VID_{vendorId:X4}&PID_{productId:X4}";
        try
        {
            using var vidPidKey = Registry.LocalMachine.OpenSubKey(enumPrefix, writable: true);
            if (vidPidKey is null) { error = "未在注册表中找到该虚拟串口设备记录。"; return false; }

            var instanceName = vidPidKey.GetSubKeyNames()
                .FirstOrDefault(n => n.Equals(serialNumber, StringComparison.OrdinalIgnoreCase));
            if (instanceName is null) { error = $"未找到序列号为 {serialNumber} 的虚拟设备节点。"; return false; }

            using var instanceKey = vidPidKey.OpenSubKey(instanceName, writable: true);
            using var paramsKey = instanceKey?.OpenSubKey("Device Parameters", writable: true)
                ?? instanceKey?.CreateSubKey("Device Parameters", writable: true);
            if (instanceKey is null || paramsKey is null)
            {
                error = "无法写入设备参数注册表项（需要管理员权限）。";
                return false;
            }

            var oldPort = paramsKey.GetValue("PortName") as string;
            TryUpdateComDb(oldPort, targetNum);

            paramsKey.SetValue("PortName", targetComPort, RegistryValueKind.String);
            instanceKey.SetValue("FriendlyName", $"EmbedDesk Virtual COM Port ({targetComPort})", RegistryValueKind.String);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            error = $"修改 COM 编号失败：{ex.Message}";
            return false;
        }
    }

    public static byte[] BuildPluginHardwareBuffer(
        string host,
        string service,
        string busId,
        string? serial,
        bool wskEvents,
        VhciAbiLayout layout = VhciAbiLayout.V0981)
    {
        return layout switch
        {
            VhciAbiLayout.V0981 => BuildPluginHardware(PluginHardwareSizeV0981, busIdOffset: 12, serviceOffset: 44, hostOffset: 76, serialOffset: 1104, wskEventsOffset: 1120, host, service, busId, serial, wskEvents),
            VhciAbiLayout.Master => BuildPluginHardware(PluginHardwareSizeMaster, busIdOffset: 12, serviceOffset: 44, hostOffset: 76, serialOffset: 1101, wskEventsOffset: 1117, host, service, busId, serial, wskEvents),
            VhciAbiLayout.V0980 => BuildPluginHardware(PluginHardwareSizeV0980, busIdOffset: 8, serviceOffset: 40, hostOffset: 72, serialOffset: 1100, wskEventsOffset: 1116, host, service, busId, serial, wskEvents),
            VhciAbiLayout.V0978 => BuildPluginHardware(PluginHardwareSizeV0978, busIdOffset: 8, serviceOffset: 40, hostOffset: 72, serialOffset: 1100, wskEventsOffset: -1, host, service, busId, serial, wskEvents),
            _ => throw new ArgumentOutOfRangeException(nameof(layout))
        };
    }

    private static byte[] BuildPluginHardware(
        int structSize,
        int busIdOffset,
        int serviceOffset,
        int hostOffset,
        int serialOffset,
        int wskEventsOffset,
        string host,
        string service,
        string busId,
        string? serial,
        bool wskEvents)
    {
        var buffer = new byte[structSize];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), (uint)structSize);
        WriteUtf8Field(buffer.AsSpan(busIdOffset, BusIdSize), busId);
        WriteUtf8Field(buffer.AsSpan(serviceOffset, ServiceSize), service);
        WriteUtf8Field(buffer.AsSpan(hostOffset, HostSize), host);
        if (!string.IsNullOrWhiteSpace(serial))
            WriteUtf8Field(buffer.AsSpan(serialOffset, SerialBufSize), serial);
        if (wskEventsOffset >= 0)
            buffer[wskEventsOffset] = wskEvents ? (byte)1 : (byte)0;
        return buffer;
    }

    public static byte[] BuildPlugoutHardwareBuffer(int vhciPort)
    {
        var buffer = new byte[PlugoutHardwareSize];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), PlugoutHardwareSize);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4, 4), vhciPort);
        return buffer;
    }

    public static IReadOnlyList<VhciImportedDevice> ParseImportedDevicesBuffer(
        ReadOnlySpan<byte> buffer,
        VhciAbiLayout layout = VhciAbiLayout.V0981)
    {
        if (buffer.Length < ImportedDevicesHeaderSize) return [];
        var payload = buffer[ImportedDevicesHeaderSize..];
        var entrySize = layout is VhciAbiLayout.V0980 or VhciAbiLayout.V0978
            ? ImportedDeviceSizeLegacy
            : ImportedDeviceSizeModern;
        if (payload.Length % entrySize != 0) return [];

        var count = payload.Length / entrySize;
        var list = new List<VhciImportedDevice>(count);
        for (var i = 0; i < count; i++)
        {
            var entry = payload.Slice(i * entrySize, entrySize);
            var port = BinaryPrimitives.ReadInt32LittleEndian(entry.Slice(0, 4));
            if (layout == VhciAbiLayout.Master)
            {
                var hash = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(4, 4));
                var busId = ReadNullTerminatedUtf8(entry.Slice(8, BusIdSize));
                var service = ReadNullTerminatedUtf8(entry.Slice(40, ServiceSize));
                var host = ReadNullTerminatedUtf8(entry.Slice(72, HostSize));
                var serial = ReadNullTerminatedUtf8(entry.Slice(1097, SerialBufSize));
                var devId = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(1116, 4));
                var speed = BinaryPrimitives.ReadInt32LittleEndian(entry.Slice(1120, 4));
                var vendor = BinaryPrimitives.ReadUInt16LittleEndian(entry.Slice(1124, 2));
                var product = BinaryPrimitives.ReadUInt16LittleEndian(entry.Slice(1126, 2));
                list.Add(new VhciImportedDevice(port, hash, busId, service, host, serial, devId, speed, vendor, product));
            }
            else if (layout == VhciAbiLayout.V0981)
            {
                var hash = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(4, 4));
                var busId = ReadNullTerminatedUtf8(entry.Slice(8, BusIdSize));
                var service = ReadNullTerminatedUtf8(entry.Slice(40, ServiceSize));
                var host = ReadNullTerminatedUtf8(entry.Slice(72, HostSize));
                var devId = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(1100, 4));
                var speed = BinaryPrimitives.ReadInt32LittleEndian(entry.Slice(1104, 4));
                var vendor = BinaryPrimitives.ReadUInt16LittleEndian(entry.Slice(1108, 2));
                var product = BinaryPrimitives.ReadUInt16LittleEndian(entry.Slice(1110, 2));
                var serial = ReadNullTerminatedUtf8(entry.Slice(1112, SerialBufSize));
                list.Add(new VhciImportedDevice(port, hash, busId, service, host, serial, devId, speed, vendor, product));
            }
            else
            {
                var busId = ReadNullTerminatedUtf8(entry.Slice(4, BusIdSize));
                var service = ReadNullTerminatedUtf8(entry.Slice(36, ServiceSize));
                var host = ReadNullTerminatedUtf8(entry.Slice(68, HostSize));
                var devId = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(1096, 4));
                var speed = BinaryPrimitives.ReadInt32LittleEndian(entry.Slice(1100, 4));
                var vendor = BinaryPrimitives.ReadUInt16LittleEndian(entry.Slice(1104, 2));
                var product = BinaryPrimitives.ReadUInt16LittleEndian(entry.Slice(1106, 2));
                var serial = ReadNullTerminatedUtf8(entry.Slice(1108, SerialBufSize));
                list.Add(new VhciImportedDevice(port, 0, busId, service, host, serial, devId, speed, vendor, product));
            }
        }
        return list;
    }

    private IReadOnlyList<VhciAbiLayout> GetAttachAbiCandidates(SafeFileHandle handle)
    {
        if (_detectedAbi is { } cached)
            return [cached];

        if (TryReadImportedDevicesWithSize(handle, ImportedDeviceSizeModern, out _))
            return [VhciAbiLayout.V0981, VhciAbiLayout.Master, VhciAbiLayout.V0980, VhciAbiLayout.V0978];
        if (TryReadImportedDevicesWithSize(handle, ImportedDeviceSizeLegacy, out _))
            return [VhciAbiLayout.V0980, VhciAbiLayout.V0978, VhciAbiLayout.V0981, VhciAbiLayout.Master];

        return [VhciAbiLayout.V0981, VhciAbiLayout.Master, VhciAbiLayout.V0980, VhciAbiLayout.V0978];
    }

    private static bool IsAbiOrBufferLengthError(int win32Error) =>
        win32Error is ErrorInsufficientBuffer or ErrorBadLength or ErrorInvalidParameter or ErrorInvalidUserBuffer or 0x20000005;

    private IReadOnlyList<VhciImportedDevice> ReadImportedDevices(SafeFileHandle handle)
    {
        var preferredLayout = _detectedAbi ?? VhciAbiLayout.V0981;
        var preferredEntrySize = preferredLayout is VhciAbiLayout.V0980 or VhciAbiLayout.V0978
            ? ImportedDeviceSizeLegacy
            : ImportedDeviceSizeModern;

        if (TryReadImportedDevicesWithSize(handle, preferredEntrySize, out var bytes))
            return ParseImportedDevicesBuffer(bytes, preferredLayout);

        var altLayout = preferredEntrySize == ImportedDeviceSizeModern ? VhciAbiLayout.V0980 : VhciAbiLayout.V0981;
        var altEntrySize = preferredEntrySize == ImportedDeviceSizeModern ? ImportedDeviceSizeLegacy : ImportedDeviceSizeModern;
        if (TryReadImportedDevicesWithSize(handle, altEntrySize, out bytes))
            return ParseImportedDevicesBuffer(bytes, altLayout);

        return [];
    }

    private static bool TryReadImportedDevicesWithSize(SafeFileHandle handle, int entrySize, out byte[] rawResponse)
    {
        var capacity = 16;
        var baseStructSize = (uint)(ImportedDevicesHeaderSize + entrySize);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var buffer = new byte[ImportedDevicesHeaderSize + capacity * entrySize];
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), baseStructSize);
            if (Native.DeviceIoControl(handle, IoctlGetImportedDevices, buffer, ImportedDevicesHeaderSize, buffer, buffer.Length, out var returned, IntPtr.Zero))
            {
                rawResponse = buffer[..returned];
                return true;
            }
            var err = Marshal.GetLastWin32Error();
            if (err != ErrorInsufficientBuffer)
            {
                rawResponse = [];
                return false;
            }
            capacity *= 2;
        }
        rawResponse = [];
        return false;
    }

    private static string? FindVhciDevicePath()
    {
        var guid = VhciInterfaceGuid;
        var devInfo = Native.SetupDiGetClassDevsW(ref guid, null, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1)) return null;
        try
        {
            var ifaceData = new Native.SpDeviceInterfaceData { CbSize = (uint)Marshal.SizeOf<Native.SpDeviceInterfaceData>() };
            if (!Native.SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref guid, 0, ref ifaceData))
                return null;

            Native.SetupDiGetDeviceInterfaceDetailW(devInfo, ref ifaceData, null, 0, out var requiredSize, IntPtr.Zero);
            if (requiredSize <= 4 || requiredSize > 65536) return null;

            var detailBuffer = new byte[requiredSize];
            // On x64, sizeof(SP_DEVICE_INTERFACE_DETAIL_DATA_W) is 8 (4-byte cbSize + 2-byte WCHAR + 2-byte align); on x86 it is 6.
            BinaryPrimitives.WriteUInt32LittleEndian(detailBuffer.AsSpan(0, 4), IntPtr.Size == 8 ? 8u : 6u);
            if (!Native.SetupDiGetDeviceInterfaceDetailW(devInfo, ref ifaceData, detailBuffer, requiredSize, out _, IntPtr.Zero))
                return null;

            var pathBytes = detailBuffer.AsSpan(4);
            var charCount = pathBytes.Length / 2;
            var chars = MemoryMarshal.Cast<byte, char>(pathBytes[..(charCount * 2)]);
            var nul = chars.IndexOf('\0');
            return new string(nul >= 0 ? chars[..nul] : chars);
        }
        finally
        {
            Native.SetupDiDestroyDeviceInfoList(devInfo);
        }
    }

    private static SafeFileHandle OpenVhciHandle(string path)
    {
        var handle = Native.CreateFileW(path, GenericReadWrite, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(err, $"无法打开 usbip-win2 控制器接口（Win32 错误 {err}，请确认已使用管理员权限运行）。");
        }
        return handle;
    }

    private static HashSet<string> ReadActiveSerialCommPorts()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var map = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
        if (map is null) return set;
        foreach (var valueName in map.GetValueNames())
        {
            if (map.GetValue(valueName) is string port && VirtualSerialPortNames.IsComName(port))
                set.Add(port);
        }
        return set;
    }

    private static string? ReadPortNameFromInstance(RegistryKey? instanceKey)
    {
        using var devParams = instanceKey?.OpenSubKey("Device Parameters");
        var port = devParams?.GetValue("PortName") as string;
        return VirtualSerialPortNames.IsComName(port) ? port : null;
    }

    private static bool MatchesParentSerial(RegistryKey vidPidKey, string serialNumber, string? parentPrefix)
    {
        if (string.IsNullOrEmpty(parentPrefix)) return false;
        using var parentKey = vidPidKey.OpenSubKey(serialNumber);
        return string.Equals(parentKey?.GetValue("ParentIdPrefix") as string, parentPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryUpdateComDb(string? oldPort, int newComNumber)
    {
        try
        {
            if (Native.ComDBOpen(out var hComDb) != 0 || hComDb == IntPtr.Zero) return;
            try
            {
                if (!string.IsNullOrEmpty(oldPort) && oldPort.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(oldPort.AsSpan(3), out var oldNum) && oldNum > 0)
                {
                    Native.ComDBReleasePort(hComDb, (uint)oldNum);
                }
                Native.ComDBClaimPort(hComDb, (uint)newComNumber, forceClaim: false, out _);
            }
            finally
            {
                Native.ComDBClose(hComDb);
            }
        }
        catch
        {
            // ComDB is best-effort; registry PortName update still takes effect.
        }
    }

    private static bool RegistryKeyExists(string subKey)
    {
        using var key = Registry.LocalMachine.OpenSubKey(subKey);
        return key is not null;
    }

    private static bool CheckAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private static void WriteUtf8Field(Span<byte> target, string value)
    {
        target.Clear();
        if (string.IsNullOrEmpty(value)) return;
        var bytes = Encoding.UTF8.GetBytes(value);
        var copyLen = Math.Min(bytes.Length, target.Length - 1);
        bytes.AsSpan(0, copyLen).CopyTo(target);
    }

    private static string ReadNullTerminatedUtf8(ReadOnlySpan<byte> field)
    {
        var nul = field.IndexOf((byte)0);
        return Encoding.UTF8.GetString(nul >= 0 ? field[..nul] : field);
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct SpDeviceInterfaceData
        {
            public uint CbSize;
            public Guid InterfaceClassGuid;
            public uint Flags;
            public IntPtr Reserved;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SpDeviceInterfaceData deviceInterfaceData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr deviceInfoSet, ref SpDeviceInterfaceData deviceInterfaceData, [Out] byte[]? deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeviceIoControl(SafeFileHandle device, uint ioControlCode, byte[]? inBuffer, int inBufferSize, [Out] byte[]? outBuffer, int outBufferSize, out int bytesReturned, IntPtr overlapped);

        [DllImport("msports.dll", SetLastError = false)]
        public static extern int ComDBOpen(out IntPtr phComDB);

        [DllImport("msports.dll", SetLastError = false)]
        public static extern int ComDBClose(IntPtr hComDB);

        [DllImport("msports.dll", SetLastError = false)]
        public static extern int ComDBClaimPort(IntPtr hComDB, uint comNumber, [MarshalAs(UnmanagedType.Bool)] bool forceClaim, [MarshalAs(UnmanagedType.Bool)] out bool forced);

        [DllImport("msports.dll", SetLastError = false)]
        public static extern int ComDBReleasePort(IntPtr hComDB, uint comNumber);
    }
}
