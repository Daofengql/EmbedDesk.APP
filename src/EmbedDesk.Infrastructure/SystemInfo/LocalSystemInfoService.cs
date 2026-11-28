using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace EmbedDesk.Infrastructure.SystemInfo;

public sealed record LocalNetworkAdapterInfo(
    string Name,
    string Description,
    string Status,
    string MacAddress,
    IReadOnlyList<string> Addresses,
    IReadOnlyList<string> Gateways,
    IReadOnlyList<string> DnsServers);

public sealed record LocalDiskInfo(
    string Name,
    string DriveType,
    string Format,
    long TotalBytes,
    long AvailableBytes,
    string VolumeLabel);

public sealed record LocalSystemInfoSnapshot(
    string MachineName,
    string CpuName,
    int LogicalProcessorCount,
    double? CpuUsagePercent,
    long? TotalMemoryBytes,
    long? AvailableMemoryBytes,
    string OperatingSystem,
    string Architecture,
    string DotNetVersion,
    long UptimeMilliseconds,
    IReadOnlyList<string> SerialPorts,
    IReadOnlyList<LocalNetworkAdapterInfo> Adapters,
    IReadOnlyList<LocalDiskInfo> Disks);

/// <summary>Read-only local inventory using Windows APIs and .NET, with no external commands.</summary>
public static class LocalSystemInfoService
{
    public static async Task<LocalSystemInfoSnapshot> CaptureAsync(CancellationToken cancellationToken = default)
    {
        var cpuUsage = await TrySampleCpuUsageAsync(cancellationToken);
        var memory = TryReadMemory();
        var ports = System.IO.Ports.SerialPort.GetPortNames().Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return new LocalSystemInfoSnapshot(
            Environment.MachineName,
            ReadCpuName(),
            Environment.ProcessorCount,
            cpuUsage,
            memory?.Total,
            memory?.Available,
            ReadWindowsName(),
            RuntimeInformation.OSArchitecture.ToString(),
            Environment.Version.ToString(),
            Environment.TickCount64,
            ports,
            ReadAdapters(),
            ReadDisks());
    }

    private static async Task<double?> TrySampleCpuUsageAsync(CancellationToken cancellationToken)
    {
        if (!GetSystemTimes(out var idle1, out var kernel1, out var user1)) return null;
        await Task.Delay(200, cancellationToken);
        if (!GetSystemTimes(out var idle2, out var kernel2, out var user2)) return null;
        var idle = FileTimeToInt64(idle2) - FileTimeToInt64(idle1);
        var total = FileTimeToInt64(kernel2) + FileTimeToInt64(user2) - FileTimeToInt64(kernel1) - FileTimeToInt64(user1);
        return total <= 0 ? 0 : Math.Clamp(100d * (total - idle) / total, 0, 100);
    }

    private static (long Total, long Available)? TryReadMemory()
    {
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref memory) ? ((long)memory.TotalPhysical, (long)memory.AvailablePhysical) : null;
    }

    private static IReadOnlyList<LocalNetworkAdapterInfo> ReadAdapters()
    {
        var result = new List<LocalNetworkAdapterInfo>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces().OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var properties = adapter.GetIPProperties();
                var addresses = properties.UnicastAddresses
                    .Where(item => item.Address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                    .Select(item => $"{item.Address}/{item.PrefixLength}").ToArray();
                var gateways = properties.GatewayAddresses.Select(item => item.Address.ToString())
                    .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct().ToArray();
                var dns = properties.DnsAddresses.Select(item => item.ToString()).Distinct().ToArray();
                var mac = adapter.GetPhysicalAddress().GetAddressBytes();
                result.Add(new LocalNetworkAdapterInfo(adapter.Name, adapter.Description,
                    adapter.OperationalStatus == OperationalStatus.Up ? "已连接" : adapter.OperationalStatus.ToString(),
                    mac.Length == 0 ? "—" : string.Join("-", mac.Select(value => value.ToString("X2", System.Globalization.CultureInfo.InvariantCulture))),
                    addresses, gateways, dns));
            }
            catch (NetworkInformationException)
            {
                result.Add(new LocalNetworkAdapterInfo(adapter.Name, adapter.Description, "信息不可用", "—", [], [], []));
            }
        }
        return result;
    }

    private static IReadOnlyList<LocalDiskInfo> ReadDisks()
    {
        var result = new List<LocalDiskInfo>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady) continue;
                result.Add(new LocalDiskInfo(drive.Name, drive.DriveType.ToString(), drive.DriveFormat,
                    drive.TotalSize, drive.AvailableFreeSpace, drive.VolumeLabel));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return result;
    }

    private static string ReadCpuName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return key?.GetValue("ProcessorNameString") as string is { Length: > 0 } name ? name.Trim() : "处理器名称不可用";
        }
        catch (UnauthorizedAccessException) { return "处理器名称不可用"; }
    }

    private static string ReadWindowsName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var product = key?.GetValue("ProductName") as string ?? "Windows";
            var displayVersion = key?.GetValue("DisplayVersion") as string;
            var build = key?.GetValue("CurrentBuildNumber") as string;
            return string.Join(" · ", new[] { product, displayVersion, build is null ? null : $"Build {build}" }.Where(value => !string.IsNullOrWhiteSpace(value)));
        }
        catch (UnauthorizedAccessException) { return $"Windows {Environment.OSVersion.Version}"; }
    }

    private static long FileTimeToInt64(System.Runtime.InteropServices.ComTypes.FILETIME time) =>
        ((long)(uint)time.dwHighDateTime << 32) | (uint)time.dwLowDateTime;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out System.Runtime.InteropServices.ComTypes.FILETIME idleTime,
        out System.Runtime.InteropServices.ComTypes.FILETIME kernelTime, out System.Runtime.InteropServices.ComTypes.FILETIME userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus buffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }
}