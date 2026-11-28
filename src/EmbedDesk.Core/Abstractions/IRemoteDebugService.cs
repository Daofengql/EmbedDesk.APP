using EmbedDesk.Core.Models;

namespace EmbedDesk.Core.Abstractions;

public interface IRemoteDebugService
{
    IRemoteDebugSession CreateSession(RemoteConnectionProfile profile);
}

public interface IRemoteDebugSession : IAsyncDisposable
{
    RemoteConnectionProfile Profile { get; }
    RemoteSessionState State { get; }
    string? HomeDirectory { get; }
    string? HostPlatform { get; }
    bool SupportsDirectoryManagement { get; }
    event EventHandler<string>? TextReceived;
    event EventHandler<string>? ConnectionLogReceived;
    event EventHandler<RemotePerformanceSnapshot>? PerformanceChanged;
    event EventHandler<RemoteSessionState>? StateChanged;

    Task ConnectAsync(CancellationToken cancellationToken = default);
    Task DisconnectAsync(CancellationToken cancellationToken = default);
    Task SendAsync(string text, CancellationToken cancellationToken = default);
    Task ResizeAsync(int columns, int rows, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RemoteDirectoryEntry>> ListDirectoryAsync(string path, CancellationToken cancellationToken = default);
    Task DownloadFileAsync(string remotePath, string localPath, CancellationToken cancellationToken = default);
    Task DownloadFileAsync(string remotePath, string localPath, IProgress<long>? progress,
        CancellationToken cancellationToken = default) => DownloadFileAsync(remotePath, localPath, cancellationToken);
    Task DownloadPreviewAsync(string remotePath, string localPath, long maxBytes, CancellationToken cancellationToken = default);
    Task<RemoteCommandResult> ExecuteCommandAsync(string command, TimeSpan timeout, int maxOutputBytes, CancellationToken cancellationToken = default)
        => Task.FromException<RemoteCommandResult>(new NotSupportedException("当前远程会话不支持非交互命令执行。"));
    Task UploadFileAsync(string localPath, string remotePath, CancellationToken cancellationToken = default);
    Task UploadFileAsync(string localPath, string remotePath, IProgress<long>? progress,
        CancellationToken cancellationToken = default) => UploadFileAsync(localPath, remotePath, cancellationToken);
    Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default);
    Task DeleteAsync(string path, bool directory, CancellationToken cancellationToken = default);
    Task RenameAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default) =>
        Task.FromException(new NotSupportedException("当前远程会话不支持重命名。"));
}