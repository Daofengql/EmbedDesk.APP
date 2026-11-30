using System.Net.Sockets;
using System.Text;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Models;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace EmbedDesk.Infrastructure.Remote;

public sealed class RemoteDebugService : IRemoteDebugService
{
    public IRemoteDebugSession CreateSession(RemoteConnectionProfile profile) => profile.Protocol is RemoteProtocol.Ssh or RemoteProtocol.Telnet
        ? new RemoteDebugSession(profile) : throw new NotSupportedException("图形远程桌面通过桌面会话打开。");
}

internal sealed class RemoteDebugSession : IRemoteDebugSession
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly SemaphoreSlim _resizeGate = new(1, 1);
    private readonly SemaphoreSlim _sftpGate = new(1, 1);
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private SshClient? _ssh;
    private SftpClient? _sftp;
    private ShellStream? _shell;
    private TcpClient? _tcp;
    private NetworkStream? _networkStream;
    private CancellationTokenSource? _sessionCts;
    private Task? _receiveTask;
    private Task? _performanceTask;
    private RemoteSessionState _state;
    private readonly object _logGate = new();
    private int _columns = 120;
    private int _rows = 40;
    private LinuxPerformanceReader _performanceReader = new();
    private string? _lastPerformanceError;
    private bool _disposed;

    private void Log(string text)
    {
        lock (_logGate) ConnectionLogReceived?.Invoke(this, $"[{DateTime.Now:HH:mm:ss.fff}] {text}");
    }

    public RemoteDebugSession(RemoteConnectionProfile profile)
    {
        Profile = profile;
        _state = RemoteSessionState.Disconnected;
    }

    public RemoteConnectionProfile Profile { get; }
    public RemoteSessionState State { get { lock (_gate) return _state; } private set { lock (_gate) _state = value; StateChanged?.Invoke(this, value); } }
    public string? HomeDirectory { get; private set; }
    public string? HostPlatform { get; private set; }
    public bool SupportsDirectoryManagement => _sftp?.IsConnected == true;
    public event EventHandler<string>? TextReceived;
    public event EventHandler<string>? ConnectionLogReceived;
    public event EventHandler<RemotePerformanceSnapshot>? PerformanceChanged;
    public event EventHandler<RemoteSessionState>? StateChanged;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (State == RemoteSessionState.Connected) return;
            await DisconnectCoreAsync();
            CancellationToken token;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                token = _sessionCts.Token;
            }
            try
            {
                State = RemoteSessionState.Connecting;
                if (Profile.Protocol == RemoteProtocol.Ssh) await ConnectSshAsync(token);
                else
                {
                    await ConnectTelnetAsync(token);
                    StartReceiving(token);
                }
            }
            catch (Exception ex)
            {
                var cancelled = ex is OperationCanceledException && token.IsCancellationRequested;
                Log(cancelled ? "连接已取消" : $"连接失败：{ex.Message}");
                await DisconnectCoreAsync();
                if (!cancelled) State = RemoteSessionState.Faulted;
                throw;
            }
        }
        finally { _lifecycleGate.Release(); }
    }

    private async Task ConnectSshAsync(CancellationToken cancellationToken)
    {
        Log($"连接 {Profile.Host}:{Profile.Port}，用户 {Profile.Username}");
        var logger = new SshConnectionLogger(Log);
        _ssh = new SshClient(CreateConnectionInfo(logger, true));
        _ssh.HostKeyReceived += (_, args) =>
        {
            Log($"主机密钥 {args.HostKeyName} · {args.KeyLength} 位 · SHA256:{args.FingerPrintSHA256}");
            if (Profile.AcceptUnknownHostKey) args.CanTrust = true;
        };
        // SSH.NET authentication contains synchronous waits even in ConnectAsync.
        // Keep those off WPF's dispatcher so handshake output can render live.
        await Task.Run(() => _ssh.ConnectAsync(cancellationToken), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        Log("身份验证成功，申请 PTY 与交互 Shell");
        await _resizeGate.WaitAsync(cancellationToken);
        try
        {
            _shell = await Task.Run(() => _ssh.CreateShellStream("xterm-256color", (uint)_columns, (uint)_rows, 0, 0, 4096,
                new Dictionary<TerminalModes, uint>
                {
                    [TerminalModes.VERASE] = 127,
                    [TerminalModes.IUTF8] = 1
                }), cancellationToken);
        }
        finally { _resizeGate.Release(); }
        logger.Handshaking = false;
        Log("PTY 与交互 Shell 已就绪");
        StartReceiving(cancellationToken);
        _performanceReader = new LinuxPerformanceReader();
        _lastPerformanceError = null;
        _performanceTask = Task.Run(() => PerformanceLoopAsync(cancellationToken), cancellationToken);
        HostPlatform = await DetectHostPlatformAsync(cancellationToken);
        // Optional services must never delay reception of the login output.
        try
        {
            Log("正在初始化 SFTP 文件服务");
            _sftp = new SftpClient(CreateConnectionInfo(new SshConnectionLogger(line => Log("SFTP · " + line)) { Handshaking = false }, false));
            await Task.Run(() => _sftp.ConnectAsync(cancellationToken), cancellationToken);
            HomeDirectory = _sftp.WorkingDirectory;
            Log("SFTP 文件服务已就绪");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is SshException or IOException or SocketException)
        {
            _sftp?.Dispose();
            _sftp = null;
            HomeDirectory = null;
            Log($"SFTP 不可用：{ex.Message}");
        }
    }

    private ConnectionInfo CreateConnectionInfo(SshConnectionLogger logger, bool forwardBanner)
    {
        AuthenticationMethod authentication = Profile.AuthenticationMode == RemoteAuthenticationMode.PrivateKey
            ? new PrivateKeyAuthenticationMethod(Profile.Username, CreatePrivateKeyFile(Profile))
            : new PasswordAuthenticationMethod(Profile.Username, Profile.Password);
        var connection = new ConnectionInfo(Profile.Host, Profile.Port, Profile.Username, authentication)
        {
            Timeout = TimeSpan.FromSeconds(12), LoggerFactory = logger
        };
        connection.AuthenticationBanner += (_, args) =>
        {
            Log($"{(forwardBanner ? "SSH" : "SFTP")} Banner: {args.BannerMessage}");
            if (forwardBanner) TextReceived?.Invoke(this, args.BannerMessage.Replace("\r\n", "\n").Replace("\n", "\r\n"));
        };
        return connection;
    }

    private void StartReceiving(CancellationToken cancellationToken)
    {
        State = RemoteSessionState.Connected;
        _receiveTask = Task.Run(() => ReceiveLoopAsync(cancellationToken), cancellationToken);
    }

    private async Task<string?> DetectHostPlatformAsync(CancellationToken cancellationToken)
    {
        foreach (var commandText in new[] { "cat /etc/os-release", "uname -s", "cmd /c ver" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var command = _ssh!.CreateCommand(commandText);
                command.CommandTimeout = TimeSpan.FromSeconds(3);
                var output = await Task.Run(command.Execute, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (commandText == "cat /etc/os-release")
                {
                    var id = output.Split('\n').Select(line => line.Trim())
                        .FirstOrDefault(line => line.StartsWith("ID=", StringComparison.Ordinal));
                    if (id is not null)
                    {
                        var platform = id[3..].Trim().Trim('"', '\'').ToLowerInvariant();
                        if (platform.Length > 0) return platform;
                    }
                }
                else if (commandText == "uname -s")
                {
                    var kernel = output.Trim().ToLowerInvariant();
                    if (kernel is "linux" or "darwin" or "freebsd") return kernel;
                    if (kernel.StartsWith("mingw", StringComparison.Ordinal) || kernel.StartsWith("msys", StringComparison.Ordinal) || kernel.StartsWith("cygwin", StringComparison.Ordinal)) return "windows";
                }
                else if (output.Contains("Windows", StringComparison.OrdinalIgnoreCase)) return "windows";
            }
            catch (Exception ex) when (ex is SshException or IOException or SocketException or ObjectDisposedException)
            {
                // System identification is optional; it must not prevent a usable shell.
            }
        }
        return null;
    }

    private static PrivateKeyFile CreatePrivateKeyFile(RemoteConnectionProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.PrivateKeyPath)) throw new InvalidOperationException("未选择 SSH 私钥文件");
        if (!File.Exists(profile.PrivateKeyPath)) throw new FileNotFoundException("SSH 私钥文件不存在", profile.PrivateKeyPath);
        return string.IsNullOrEmpty(profile.PrivateKeyPassphrase)
            ? new PrivateKeyFile(profile.PrivateKeyPath)
            : new PrivateKeyFile(profile.PrivateKeyPath, profile.PrivateKeyPassphrase);
    }

    private async Task ConnectTelnetAsync(CancellationToken cancellationToken)
    {
        _tcp = new TcpClient();
        await _tcp.ConnectAsync(Profile.Host, Profile.Port, cancellationToken);
        _networkStream = _tcp.GetStream();
        HomeDirectory = null;
        HostPlatform = null;
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CancelSession();
        await _lifecycleGate.WaitAsync(cancellationToken);
        try { await DisconnectCoreAsync(); }
        finally { _lifecycleGate.Release(); }
    }

    private void CancelSession()
    {
        lock (_gate) _sessionCts?.Cancel();
    }

    private CancellationTokenSource CreateOperationCancellation(CancellationToken cancellationToken)
    {
        lock (_gate) return CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _sessionCts?.Token ?? CancellationToken.None);
    }

    private static bool IsTransportFailure(Exception exception) => exception is SshException or IOException or SocketException or InvalidOperationException or TimeoutException;

    private async Task DisconnectCoreAsync()
    {
        if (_sessionCts is null && _ssh is null && _tcp is null && _sftp is null && _shell is null) return;
        State = RemoteSessionState.Disconnecting;
        var errors = new List<Exception>();
        void Release(Action action)
        {
            try { action(); }
            catch (Exception ex) when (ex is OperationCanceledException || IsTransportFailure(ex)) { Log($"断开时连接已不可用：{ex.Message}"); }
            catch (Exception ex) { errors.Add(ex); }
        }
        try
        {
            CancelSession();
            // Stop the transports first to unblock reads and synchronous SSH.NET
            // operations. Keep the streams alive until all their users have exited.
            await Task.Run(() =>
            {
                if (_sftp is { } sftp) Release(sftp.Disconnect);
                if (_ssh is { } ssh) Release(ssh.Disconnect);
                if (_networkStream is { } network) Release(network.Close);
                if (_tcp is { } tcp) Release(tcp.Close);
            });
            var tasks = new[] { _receiveTask, _performanceTask }.Where(task => task is not null).Cast<Task>().ToArray();
            try { await Task.WhenAll(tasks); }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (IsTransportFailure(ex)) { Log($"后台任务已停止：{ex.Message}"); }
            catch (Exception ex) { errors.Add(ex); }
            await _sendGate.WaitAsync();
            try
            {
                await _resizeGate.WaitAsync();
                try
                {
                    await _sftpGate.WaitAsync();
                    try
                    {
                        await _commandGate.WaitAsync();
                        try
                        {
                            await Task.Run(() =>
                            {
                                if (_shell is { } shell) Release(shell.Dispose);
                                if (_networkStream is { } network) Release(network.Dispose);
                                if (_tcp is { } tcp) Release(tcp.Dispose);
                                if (_sftp is { } sftp) Release(sftp.Dispose);
                                if (_ssh is { } ssh) Release(ssh.Dispose);
                            });
                        }
                        finally { _commandGate.Release(); }
                    }
                    finally { _sftpGate.Release(); }
                }
                finally { _resizeGate.Release(); }
            }
            finally { _sendGate.Release(); }
        }
        finally
        {
            _shell = null;
            _networkStream = null;
            _tcp = null;
            _sftp = null;
            _ssh = null;
            HomeDirectory = null;
            HostPlatform = null;
            lock (_gate)
            {
                _sessionCts?.Dispose();
                _sessionCts = null;
            }
            _receiveTask = null;
            _performanceTask = null;
            State = RemoteSessionState.Disconnected;
        }
        if (errors.Count > 0) throw new AggregateException("远程会话资源清理失败", errors);
    }

    public async Task SendAsync(string text, CancellationToken cancellationToken = default)
    {
        using var cancellation = CreateOperationCancellation(cancellationToken);
        var token = cancellation.Token;
        await _sendGate.WaitAsync(token);
        try
        {
            if (State != RemoteSessionState.Connected) throw new InvalidOperationException("远程会话尚未连接");
            var bytes = Encoding.UTF8.GetBytes(text);
            if (Profile.Protocol == RemoteProtocol.Ssh)
            {
                var shell = _shell ?? throw new InvalidOperationException("远程终端已关闭");
                await Task.Run(() =>
                {
                    shell.Write(text);
                    shell.Flush();
                }, token);
            }
            else
            {
                var stream = _networkStream ?? throw new InvalidOperationException("远程终端已关闭");
                await stream.WriteAsync(bytes, token);
                await stream.FlushAsync(token);
            }
        }
        finally { _sendGate.Release(); }
    }

    public async Task<RemoteCommandResult> ExecuteCommandAsync(string commandText, TimeSpan timeout, int maxOutputBytes, CancellationToken cancellationToken = default)
    {
        if (Profile.Protocol != RemoteProtocol.Ssh) throw new NotSupportedException("非交互命令执行仅支持 SSH；Telnet 请使用终端工具。");
        if (string.IsNullOrWhiteSpace(commandText)) throw new ArgumentException("命令不能为空。", nameof(commandText));
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(5)) throw new ArgumentOutOfRangeException(nameof(timeout));
        maxOutputBytes = Math.Clamp(maxOutputBytes, 1024, 4 * 1024 * 1024);
        using var cancellation = CreateOperationCancellation(cancellationToken);
        var token = cancellation.Token;
        await _commandGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (State != RemoteSessionState.Connected) throw new InvalidOperationException("远程会话尚未连接");
            var ssh = _ssh ?? throw new InvalidOperationException("SSH 会话已关闭");
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var stdout = string.Empty;
            var stderr = string.Empty;
            var exitCode = -1;
            await Task.Run(() =>
            {
                using var command = ssh.CreateCommand(commandText);
                command.CommandTimeout = timeout;
                stdout = command.Execute();
                stderr = command.Error;
                exitCode = command.ExitStatus ?? -1;
            }, token).ConfigureAwait(false);
            var stdoutTruncated = Encoding.UTF8.GetByteCount(stdout) > maxOutputBytes;
            var stderrTruncated = Encoding.UTF8.GetByteCount(stderr) > maxOutputBytes;
            if (stdoutTruncated) stdout = LimitUtf8(stdout, maxOutputBytes);
            if (stderrTruncated) stderr = LimitUtf8(stderr, maxOutputBytes);
            return new RemoteCommandResult(exitCode, stdout, stderr, stdoutTruncated, stderrTruncated,
                (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        finally { _commandGate.Release(); }
    }

    private static string LimitUtf8(string text, int maxBytes)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes) return text;
        var count = maxBytes;
        while (count > 0 && (bytes[count] & 0xC0) == 0x80) count--;
        return Encoding.UTF8.GetString(bytes, 0, count);
    }
    public async Task ResizeAsync(int columns, int rows, CancellationToken cancellationToken = default)
    {
        using var cancellation = CreateOperationCancellation(cancellationToken);
        var token = cancellation.Token;
        await _resizeGate.WaitAsync(token);
        try
        {
            _columns = Math.Clamp(columns, 2, ushort.MaxValue);
            _rows = Math.Clamp(rows, 1, ushort.MaxValue);
            var shell = _shell;
            if (Profile.Protocol != RemoteProtocol.Ssh || shell is null || State != RemoteSessionState.Connected) return;
            var width = (uint)_columns;
            var height = (uint)_rows;
            await Task.Run(() => shell.ChangeWindowSize(width, height, 0, 0), token);
        }
        finally { _resizeGate.Release(); }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        var decoder = Encoding.UTF8.GetDecoder();
        var characters = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        void Publish(int count)
        {
            var length = decoder.GetChars(buffer, 0, count, characters, 0);
            if (length > 0) TextReceived?.Invoke(this, new string(characters, 0, length));
        }
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (Profile.Protocol == RemoteProtocol.Ssh)
                {
                    var shell = _shell;
                    if (shell is null) break;
                    if (!shell.DataAvailable)
                    {
                        if (!shell.CanWrite || _ssh?.IsConnected != true) break;
                        await Task.Delay(25, cancellationToken);
                        continue;
                    }
                    var count = shell.Read(buffer, 0, buffer.Length);
                    if (count == 0) break;
                    Publish(count);
                }
                else
                {
                    var count = await _networkStream!.ReadAsync(buffer, cancellationToken);
                    if (count == 0) break;
                    Publish(count);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (IsTransportFailure(ex))
        {
            if (!cancellationToken.IsCancellationRequested) Log($"终端连接已中断：{ex.Message}");
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                var changed = false;
                lock (_gate)
                {
                    if (_state == RemoteSessionState.Connected) { _state = RemoteSessionState.Disconnected; changed = true; }
                }
                if (changed)
                {
                    Log("远程终端连接已断开");
                    StateChanged?.Invoke(this, RemoteSessionState.Disconnected);
                    CancelSession();
                }
            }
        }
    }

    private async Task PerformanceLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var command = _ssh!.CreateCommand(LinuxPerformanceReader.Command);
                command.CommandTimeout = TimeSpan.FromSeconds(5);
                await command.ExecuteAsync(cancellationToken);
                if (command.ExitStatus != 0)
                    throw new IOException(string.IsNullOrWhiteSpace(command.Error) ? "远程主机不支持 Linux /proc 采集" : command.Error.Trim());
                var snapshot = _performanceReader.Parse(command.Result);
                _lastPerformanceError = null;
                PerformanceChanged?.Invoke(this, snapshot);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception ex) when (cancellationToken.IsCancellationRequested || ex is SshException or InvalidOperationException or IOException or SocketException or TimeoutException or OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested) break;
                if (_lastPerformanceError != ex.Message) Log($"性能采集失败：{ex.Message}");
                _lastPerformanceError = ex.Message;
                PerformanceChanged?.Invoke(this, new RemotePerformanceSnapshot(DateTimeOffset.Now, null, null, null, null, null, null, "读取失败：" + ex.Message));
            }
            try { await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    public async Task<IReadOnlyList<RemoteDirectoryEntry>> ListDirectoryAsync(string path, CancellationToken cancellationToken = default)
    {
        var entries = await RunSftpAsync(async (sftp, token) =>
        {
            var files = new List<RemoteDirectoryEntry>();
            await foreach (var item in sftp.ListDirectoryAsync(path, token))
                if (item.Name is not "." and not "..") files.Add(ToDirectoryEntry(item));
            return files.OrderByDescending(item => item.IsDirectory).ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }, cancellationToken);
        return entries;
    }

    public Task DownloadFileAsync(string remotePath, string localPath, CancellationToken cancellationToken = default)
    {
        return RunSftpAsync(async (sftp, token) =>
        {
            await using var stream = new FileStream(localPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
            await sftp.DownloadFileAsync(remotePath, stream, token);
        }, cancellationToken);
    }

    public Task DownloadFileAsync(string remotePath, string localPath, IProgress<long>? progress,
        CancellationToken cancellationToken = default)
    {
        return RunSftpAsync(async (sftp, token) =>
        {
            await using var stream = new FileStream(localPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
            await sftp.DownloadFileAsync(remotePath, stream,
                progress is null ? null : new Progress<DownloadFileProgressReport>(value => progress.Report((long)value.TotalBytesDownloaded)),
                token);
        }, cancellationToken);
    }
    public Task UploadFileAsync(string localPath, string remotePath, CancellationToken cancellationToken = default)
    {
        return RunSftpAsync(async (sftp, token) =>
        {
            await using var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
            await sftp.UploadFileAsync(stream, remotePath, true, null, token);
        }, cancellationToken);
    }

    public Task UploadFileAsync(string localPath, string remotePath, IProgress<long>? progress,
        CancellationToken cancellationToken = default)
    {
        return RunSftpAsync(async (sftp, token) =>
        {
            await using var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
            await sftp.UploadFileAsync(stream, remotePath, true,
                progress is null ? null : new Progress<UploadFileProgressReport>(value => progress.Report((long)value.TotalBytesUploaded)),
                token);
        }, cancellationToken);
    }
    public Task DownloadPreviewAsync(string remotePath, string localPath, long maxBytes, CancellationToken cancellationToken = default)
    {
        return RunSftpAsync(async (sftp, token) =>
        {
            await using var source = await sftp.OpenAsync(remotePath, FileMode.Open, FileAccess.Read, token);
            await using var destination = new FileStream(localPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
            var buffer = new byte[64 * 1024];
            long total = 0;
            int count;
            while ((count = await source.ReadAsync(buffer, token)) > 0)
            {
                token.ThrowIfCancellationRequested();
                total += count;
                if (total > maxBytes) throw new IOException("文件超过预览大小上限，请使用下载功能。");
                await destination.WriteAsync(buffer.AsMemory(0, count), token);
            }
        }, cancellationToken);
    }

    public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default)
    {
        return RunSftpAsync((sftp, token) => sftp.CreateDirectoryAsync(path, token), cancellationToken);
    }

    public Task DeleteAsync(string path, bool directory, CancellationToken cancellationToken = default)
    {
        return RunSftpAsync((sftp, token) => directory ? sftp.DeleteDirectoryAsync(path, token) : sftp.DeleteFileAsync(path, token), cancellationToken);
    }

    public Task RenameAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default)
    {
        return RunSftpAsync((sftp, token) => sftp.RenameFileAsync(sourcePath, destinationPath, token), cancellationToken);
    }
    private async Task<T> RunSftpAsync<T>(Func<SftpClient, CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        using var cancellation = CreateOperationCancellation(cancellationToken);
        var token = cancellation.Token;
        await _sftpGate.WaitAsync(token);
        try
        {
            if (Profile.Protocol != RemoteProtocol.Ssh) throw new NotSupportedException("Telnet 不支持远程目录管理");
            var sftp = _sftp;
            if (State != RemoteSessionState.Connected || sftp?.IsConnected != true) throw new NotSupportedException("该 SSH 服务未启用 SFTP");
            var result = await Task.Run(() => action(sftp, token), token);
            token.ThrowIfCancellationRequested();
            return result;
        }
        finally { _sftpGate.Release(); }
    }

    private async Task RunSftpAsync(Func<SftpClient, CancellationToken, Task> action, CancellationToken cancellationToken) =>
        await RunSftpAsync(async (sftp, token) => { await action(sftp, token); return true; }, cancellationToken);

    private static RemoteDirectoryEntry ToDirectoryEntry(ISftpFile item) => new(item.Name, item.FullName, item.IsDirectory, item.Attributes.Size, item.Attributes.LastWriteTimeUtc == DateTime.MinValue ? null : new DateTimeOffset(item.Attributes.LastWriteTimeUtc), FormatPermissions(item));
    private static string FormatPermissions(ISftpFile item)
    {
        static string Flags(bool read, bool write, bool execute) => $"{(read ? 'r' : '-').ToString()}{(write ? 'w' : '-').ToString()}{(execute ? 'x' : '-').ToString()}";
        return Flags(item.OwnerCanRead, item.OwnerCanWrite, item.OwnerCanExecute) + Flags(item.GroupCanRead, item.GroupCanWrite, item.GroupCanExecute) + Flags(item.OthersCanRead, item.OthersCanWrite, item.OthersCanExecute);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate) _disposed = true;
        await DisconnectAsync();
    }
}
