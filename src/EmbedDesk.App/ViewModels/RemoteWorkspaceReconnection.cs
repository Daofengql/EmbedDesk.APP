namespace EmbedDesk.App.ViewModels;

public sealed partial class RemoteWorkspaceViewModel
{
    private readonly SemaphoreSlim _localShellGate = new(1, 1);
    private LocalShellViewModel? _localShell;
    private bool _localShellRequested;
    private bool _hasConnected;
    private bool _disconnectRequested;
    private CancellationTokenSource? _connectionOperations;
    private Task _disconnectedCleanup = Task.CompletedTask;
    private CancellationToken OperationToken => _connectionOperations?.Token ?? _fileOperations.Token;

    public bool IsLocalShellActive => _localShellRequested;
    public bool IsTerminalAvailable => IsWorkspaceReady || IsLocalShellActive;
    public string TerminalTitle => IsLocalShellActive ? "本地 Shell · 远程连接已断开" : "远程终端";

    private void NotifyTerminalMode()
    {
        OnPropertyChanged(nameof(IsLocalShellActive));
        OnPropertyChanged(nameof(IsTerminalAvailable));
        OnPropertyChanged(nameof(TerminalTitle));
    }

    private async Task EnterLocalShellAsync()
    {
        if (_disposed || !_hasConnected || IsConnected || _connectCancellation is not null || _disconnectRequested) return;
        _localShellRequested = true;
        NotifyTerminalMode();
        await _localShellGate.WaitAsync();
        try
        {
            if (_disposed || !_localShellRequested || IsConnected || _connectCancellation is not null || _localShell is not null) return;
            Terminal.BeginSession("\r\n" +
                (string.IsNullOrWhiteSpace(LastError) ? string.Empty : $"{LastError}\r\n") +
                $"连接已断开（{DateTime.Now:HH:mm:ss}），已返回本地 Shell。点击“重新连接”可连接远端。\r\n");
            var shell = _localShell = new LocalShellViewModel(1, null, false, Terminal);
            await shell.ResizeAsync(_terminalColumns, _terminalRows);
            await shell.StartAsync();
        }
        catch (Exception ex)
        {
            if (!_disposed) LastError = $"本地 Shell 启动失败：{ex.Message}";
        }
        finally { _localShellGate.Release(); }
    }

    private async Task StopLocalShellAsync()
    {
        _localShellRequested = false;
        NotifyTerminalMode();
        await _localShellGate.WaitAsync();
        try
        {
            var shell = _localShell;
            _localShell = null;
            if (shell is not null) await shell.DisposeAsync();
        }
        finally { _localShellGate.Release(); }
    }

    private async Task CleanupDisconnectedSessionAsync()
    {
        try { await DisposeSessionAsync(); }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                LastError = $"远程连接清理失败：{ex.Message}";
                ConnectionLogText += LastError + "\n";
            }
        }
    }
}
