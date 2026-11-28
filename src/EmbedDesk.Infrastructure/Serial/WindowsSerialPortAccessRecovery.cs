using System.ComponentModel;
using System.Runtime.InteropServices;
using EmbedDesk.Core.Abstractions;
using Microsoft.Win32.SafeHandles;

namespace EmbedDesk.Infrastructure.Serial;

/// <summary>Best-effort release of confirmed foreign COM handles; never terminates a process.</summary>
public sealed class WindowsSerialPortAccessRecovery : ISerialPortAccessRecovery
{
    public Task<ISerialPortRecoveryAttempt> InspectAsync(string portName, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("强制释放串口仅支持 Windows。");
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);
        if (portName.Length > 12 || !portName.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
            || portName.Length == 3 || portName.AsSpan(3).ContainsAnyExceptInRange('0', '9'))
            throw new ArgumentException("只能检查本机 COM 串口。", nameof(portName));
        return Task.Run<ISerialPortRecoveryAttempt>(() => Inspect(portName, cancellationToken), cancellationToken);
    }

    private static Attempt Inspect(string portName, CancellationToken token)
    {
        var deviceName = ResolveDevice(portName);
        var owners = new List<OwnerHandles>();
        try
        {
            using var fileTypeProbe = Native.CreateFile("NUL", 0, 3, 0, 3, 0, 0);
            if (fileTypeProbe.IsInvalid) throw new IOException("无法检查串口占用句柄类型。", new Win32Exception(Marshal.GetLastWin32Error()));
            var handles = ReadHandles(token);
            var fileType = handles.FirstOrDefault(entry => entry.ProcessId == (nuint)Environment.ProcessId
                && entry.Handle == (nuint)fileTypeProbe.DangerousGetHandle()).ObjectTypeIndex;
            if (fileType == 0) throw new IOException("系统句柄类型不可用，已停止检查。");
            foreach (var group in handles.Where(entry => entry.ObjectTypeIndex == fileType).GroupBy(entry => (long)entry.ProcessId))
            {
                token.ThrowIfCancellationRequested();
                if (group.Key <= 4 || group.Key > int.MaxValue || group.Key == Environment.ProcessId) continue;
                var process = Native.OpenProcess(0x0040 | 0x1000, false, (int)group.Key); // DUP_HANDLE | QUERY_LIMITED_INFORMATION
                OwnerHandles? owner = null;
                try
                {
                    if (process.IsInvalid || !Native.IsProcessCritical(process, out var critical) || critical) continue;
                    foreach (var entry in group)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!Native.DuplicateHandle(process, (nint)entry.Handle, Native.CurrentProcess, out var duplicate, 0, false, 2))
                        { duplicate.Dispose(); continue; }
                        var keep = false;
                        try
                        {
                            // Object-name queries on pipes can block indefinitely. Query only character devices.
                            if (Native.GetFileType(duplicate) != 2 || !string.Equals(ReadObjectName(duplicate), deviceName, StringComparison.OrdinalIgnoreCase)) continue;
                            owner ??= new OwnerHandles(process, (int)group.Key, ReadProcessName(process));
                            owner.Handles.Add(new((nint)entry.Handle, duplicate));
                            keep = true;
                        }
                        finally { if (!keep) duplicate.Dispose(); }
                    }
                    if (owner is not null) { owners.Add(owner); owner = null; process = null!; }
                }
                finally { owner?.Dispose(); process?.Dispose(); }
            }
            return new Attempt(portName, deviceName, owners);
        }
        catch { foreach (var owner in owners) owner.Dispose(); throw; }
    }

    private static string ResolveDevice(string portName)
    {
        var buffer = new char[32768];
        if (Native.QueryDosDevice(portName, buffer, buffer.Length) == 0)
            throw new IOException($"无法定位串口 {portName}，请确认设备仍在线。", new Win32Exception(Marshal.GetLastWin32Error()));
        // Only the first mapping is current; later MULTI_SZ entries can be historical mappings.
        var end = Array.IndexOf(buffer, '\0');
        if (end <= 0) throw new IOException("串口设备路径无效。");
        return new string(buffer, 0, end);
    }

    private static List<SystemHandle> ReadHandles(CancellationToken token)
    {
        var size = 1024 * 1024;
        while (size <= 64 * 1024 * 1024)
        {
            token.ThrowIfCancellationRequested();
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = Native.NtQuerySystemInformation(64, buffer, size, out var required);
                if (status == unchecked((int)0xC0000004)) // STATUS_INFO_LENGTH_MISMATCH
                { size = (int)Math.Min(Math.Max((long)size * 2, (long)required + 65536), 65L * 1024 * 1024); continue; }
                if (status < 0) throw new IOException($"无法枚举串口占用句柄（NTSTATUS 0x{status:X8}）。");
                var count = (long)Marshal.ReadIntPtr(buffer);
                var entrySize = Marshal.SizeOf<SystemHandle>();
                var headerSize = IntPtr.Size * 2;
                if (count < 0 || count > (size - headerSize) / entrySize) throw new IOException("系统句柄快照无效。");
                var handles = new List<SystemHandle>((int)count);
                for (var i = 0; i < count; i++)
                {
                    if (i % 1024 == 0) token.ThrowIfCancellationRequested();
                    handles.Add(Marshal.PtrToStructure<SystemHandle>(buffer + headerSize + (int)i * entrySize));
                }
                return handles;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        throw new IOException("系统句柄过多，已停止检查串口占用。");
    }

    private static string? ReadObjectName(SafeFileHandle handle)
    {
        var size = 1024;
        while (size <= 65536)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = Native.NtQueryObject(handle, 1, buffer, size, out var required);
                if (status is unchecked((int)0xC0000004) or unchecked((int)0x80000005) or unchecked((int)0xC0000023))
                { size = Math.Max(size * 2, required); continue; }
                if (status < 0) return null;
                var name = Marshal.PtrToStructure<UnicodeString>(buffer);
                var offset = (long)name.Buffer - (long)buffer;
                if (name.Length == 0 || name.Length % 2 != 0 || offset < 0 || offset + name.Length > size) return null;
                return Marshal.PtrToStringUni(name.Buffer, name.Length / 2);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        return null;
    }

    private static string ReadProcessName(SafeProcessHandle process)
    {
        var path = new char[32768]; var size = path.Length;
        return Native.QueryFullProcessImageName(process, 0, path, ref size) ? Path.GetFileName(new string(path, 0, size)) : "未知程序";
    }

    private sealed record Candidate(nint Handle, SafeFileHandle Reference);
    private sealed class OwnerHandles(SafeProcessHandle process, int id, string name) : IDisposable
    {
        public SafeProcessHandle Process { get; } = process;
        public int Id { get; } = id;
        public string Name { get; } = name;
        public List<Candidate> Handles { get; } = [];
        public void Dispose() { foreach (var handle in Handles) handle.Reference.Dispose(); Process.Dispose(); }
    }

    private sealed class Attempt(string portName, string deviceName, List<OwnerHandles> owners) : ISerialPortRecoveryAttempt
    {
        private int _released, _disposed;
        public string PortName { get; } = portName;
        public IReadOnlyList<SerialPortLockOwner> Owners { get; } = owners.Select(owner => new SerialPortLockOwner(owner.Id, owner.Name, owner.Handles.Count)).ToArray();
        public Task<SerialPortReleaseResult> ReleaseAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (Interlocked.Exchange(ref _released, 1) != 0) throw new InvalidOperationException("本次占用快照已经使用，请重新检查。");
            return Task.Run(() => Release(cancellationToken), cancellationToken);
        }
        private SerialPortReleaseResult Release(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!string.Equals(ResolveDevice(PortName), deviceName, StringComparison.OrdinalIgnoreCase))
                throw new IOException("串口设备映射已变化，请重新连接并检查占用。");
            var released = 0;
            var errors = new List<string>();
            foreach (var owner in owners)
            {
                if (!Native.IsProcessCritical(owner.Process, out var critical) || critical)
                {
                    errors.Add($"{owner.Name}（PID {owner.Id}）：程序已退出、受保护或为系统关键进程，请重新检查。");
                    continue;
                }
                foreach (var candidate in owner.Handles)
                {
                    token.ThrowIfCancellationRequested();
                    // Keep the original process and file objects alive across confirmation. Revalidate
                    // immediately before closing to reduce the unavoidable foreign-handle reuse race.
                    if (!Native.DuplicateHandle(owner.Process, candidate.Handle, Native.CurrentProcess, out var current, 0, false, 2))
                    {
                        var error = Marshal.GetLastWin32Error(); current.Dispose();
                        if (error != 6) errors.Add($"{owner.Name}（PID {owner.Id}）：{new Win32Exception(error).Message}");
                        continue;
                    }
                    using (current)
                    {
                        if (!Native.CompareObjectHandles(candidate.Reference, current)) continue;
                        if (Native.GetFileType(current) != 2 || !string.Equals(ReadObjectName(current), deviceName, StringComparison.OrdinalIgnoreCase)) continue;
                        // DUPLICATE_CLOSE_SOURCE is only used here, after the UI's explicit risk confirmation.
                        var closed = Native.DuplicateHandle(owner.Process, candidate.Handle, Native.CurrentProcess, out var closing, 0, false, 3);
                        var error = Marshal.GetLastWin32Error();
                        closing.Dispose();
                        if (closed) released++;
                        else errors.Add($"{owner.Name}（PID {owner.Id}）：{new Win32Exception(error).Message}");
                    }
                }
            }
            return new(released, errors.Distinct().ToArray());
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) foreach (var owner in owners) owner.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemHandle
    {
        public nint Object;
        public nuint ProcessId;
        public nuint Handle;
        public uint GrantedAccess;
        public ushort CreatorBackTraceIndex, ObjectTypeIndex;
        public uint HandleAttributes, Reserved;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { public ushort Length, MaximumLength; public nint Buffer; }

    private static class Native
    {
        internal static readonly nint CurrentProcess = new(-1);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsProcessCritical(SafeProcessHandle process, [MarshalAs(UnmanagedType.Bool)] out bool critical);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, [Out] char[] name, ref int size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern uint QueryDosDevice(string name, [Out] char[] target, int maxLength);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool DuplicateHandle(SafeProcessHandle source, nint sourceHandle, nint target, out SafeFileHandle targetHandle, uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint GetFileType(SafeFileHandle handle);
        [DllImport("kernelbase.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool CompareObjectHandles(SafeFileHandle first, SafeFileHandle second);
        [DllImport("ntdll.dll")] internal static extern int NtQuerySystemInformation(int infoClass, nint data, int size, out int required);
        [DllImport("ntdll.dll")] internal static extern int NtQueryObject(SafeFileHandle handle, int infoClass, nint data, int size, out int required);
    }
}
