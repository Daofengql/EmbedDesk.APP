using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Media;
using EmbedDesk.App.Controls;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Remote;
using Microsoft.Web.WebView2.Wpf;

namespace EmbedDesk.App.SmokeTests;

internal static class RemoteReconnectChecks
{
    internal static async Task RunAsync()
    {
        using var log = new StreamWriter(Path.Combine(Path.GetTempPath(), "embeddesk-remote-reconnect-check.txt")) { AutoFlush = true };
        var previousOutput = Console.Out;
        Console.SetOut(log);
        var directory = Path.Combine(Path.GetTempPath(), "EmbedDesk-Reconnect-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            await ShellAndTabReuseAsync(directory);
            await LatestProfileTabAsync(Path.Combine(directory, "bindings"));
            await TelnetEofAsync();
            await RestoredAndDesktopTabsAsync(directory);
        }
        catch (Exception ex) { Console.WriteLine(ex); throw; }
        finally { Directory.Delete(directory, recursive: true); Console.SetOut(previousOutput); }
    }

    private static async Task ShellAndTabReuseAsync(string directory)
    {
        using (var state = new WorkspaceStateStore(directory)) state.SaveRemote([], -1);
        var service = new TestService();
        await using var manager = new RemoteDebugWorkspaceViewModel(service, directory);
        var profile = manager.Profiles.Single();
        profile.Name = "回环 SSH";
        var workspace = new RemoteDebugWorkspace { DataContext = manager };
        var window = new Window { Title = "远程会话重连检查", Width = 1100, Height = 740, MinWidth = 900, MinHeight = 600, Content = workspace };
        window.Show();
        try
        {
            await manager.OpenOrReconnectProfileAsync(profile);
            var vm = manager.SelectedSession!;
            vm.NetworkStatus.DisableCommand.Execute(null);
            manager.SetTabTitle(vm, "构建服务器");
            workspace.UpdateLayout();
            var browser = Descendants<WebView2>(workspace).Single();
            await UntilAsync(async () => browser.CoreWebView2 is not null && await browser.ExecuteScriptAsync("typeof terminal !== 'undefined'") == "true");
            var core = browser.CoreWebView2;
            var control = Descendants<RemoteWorkspace>(workspace).Single();
            var reconnect = (Button)control.FindName("ReconnectButton");
            var disconnect = (Button)control.FindName("DisconnectButton");
            Require(disconnect.IsVisible && disconnect.IsEnabled && new ButtonAutomationPeer(disconnect).GetName() == "断开连接",
                "A connected terminal exposes an enabled, named disconnect button");
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-remote-reconnect-connected.png");
            service.Sessions[0].Emit("remote@loopback:~$ exit\r\nlogout\r\n");
            service.Sessions[0].SetState(RemoteSessionState.Disconnected);
            await vm.SendTerminalInputAsync("Write-Output ('LOCAL-' + 'COMMAND-OK')\r");
            await UntilAsync(() => Task.FromResult(Received(vm).Contains("LOCAL-COMMAND-OK", StringComparison.Ordinal)));
            Require(vm.IsLocalShellActive && vm.IsTerminalAvailable && !vm.IsConnected && vm.ConnectionStatus == "已断开"
                && service.Sessions[0].SendCount == 0, "Remote logout returns to a working local Shell in the same terminal and routes commands locally");
            Require(Received(vm).Contains("logout", StringComparison.Ordinal) && Received(vm).Contains("已返回本地 Shell", StringComparison.Ordinal), "Logout and disconnection output remain in the terminal history");
            await UntilAsync(async () =>
            {
                var visible = await browser.ExecuteScriptAsync("(()=>{const b=terminal.buffer.normal;return Array.from({length:terminal.rows},(_,i)=>b.getLine(b.viewportY+i)?.translateToString(true)??'').join('\\n')})()");
                return visible.Contains("logout", StringComparison.Ordinal) && visible.Contains("LOCAL-COMMAND-OK", StringComparison.Ordinal);
            });
            Require(true, "The rendered terminal keeps logout above the working local prompt instead of clearing it");
            Require(service.Sessions[0].DisposeCount == 1, "Returning to local Shell also releases the disconnected remote transport");
            Require(reconnect.IsVisible && reconnect.IsEnabled && new ButtonAutomationPeer(reconnect).GetName() == "重新连接" && !disconnect.IsEnabled,
                "The disconnected terminal enables its named reconnect icon and disables disconnect");
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-remote-reconnect-local.png");
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            await Task.Delay(200);
            Require(reconnect.IsVisible && reconnect.ActualWidth >= 28 && reconnect.TranslatePoint(new(), window).X + reconnect.ActualWidth <= window.ActualWidth,
                "Reconnect remains reachable at the minimum window size");
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-remote-reconnect-small.png");

            service.NextError = new IOException("loopback reconnect rejected");
            ((IInvokeProvider)new ButtonAutomationPeer(reconnect)).Invoke();
            await UntilAsync(() => Task.FromResult(service.Sessions.Count == 2 && !vm.IsBusy && vm.IsLocalShellActive));
            Require(!vm.IsConnected && vm.LastError.Contains("reconnect rejected", StringComparison.Ordinal), "A failed retry retains the original tab and returns to local Shell");
            await vm.SendTerminalInputAsync("Write-Output ('RETRY-' + 'LOCAL-OK')\r");
            await UntilAsync(() => Task.FromResult(Received(vm).Contains("RETRY-LOCAL-OK", StringComparison.Ordinal)));
            service.NextError = null;
            await manager.OpenOrReconnectProfileAsync(profile);
            Require(manager.Sessions.Count == 1 && ReferenceEquals(manager.SelectedSession, vm) && vm.IsConnected && !vm.IsLocalShellActive
                && vm.TabTitle == "构建服务器" && ReferenceEquals(core, browser.CoreWebView2), "Reopening the profile reconnects the same tab and WebView, preserving its name");
            Require(service.Sessions.Take(2).All(session => session.DisposeCount == 1), "Each replaced transport is disposed exactly once");
            var current = service.Sessions[^1];
            service.Sessions[0].Emit("STALE-REMOTE-OUTPUT");
            service.Sessions[0].SetState(RemoteSessionState.Disconnected);
            Require(vm.IsConnected && !Received(vm).Contains("STALE-REMOTE-OUTPUT", StringComparison.Ordinal), "Late events from the old transport cannot replace the reconnected session");

            var listingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            current.Listing = async token => { listingStarted.TrySetResult(); await Task.Delay(Timeout.Infinite, token); };
            var listing = vm.RefreshDirectoryCommand.ExecuteAsync(null);
            await listingStarted.Task;
            current.SetState(RemoteSessionState.Disconnected);
            await listing.WaitAsync(TimeSpan.FromSeconds(5));
            Require(!vm.IsBusy && vm.ConnectCommand.CanExecute(null) && vm.IsLocalShellActive, "Connection loss cancels a blocked directory operation so reconnect remains usable");
            await manager.OpenOrReconnectProfileAsync(profile);

            await manager.DuplicateTabAsync(vm);
            var duplicate = manager.SelectedSession!;
            Require(manager.Sessions.Count == 2 && !ReferenceEquals(vm, duplicate) && duplicate.IsConnected && vm.IsConnected,
                "Duplicate tab still explicitly opens an independent connection");
            manager.SelectTab(vm);
            service.Sessions[^1].SetState(RemoteSessionState.Disconnected);
            Require(ReferenceEquals(manager.ActiveTab, vm) && duplicate.IsLocalShellActive, "A background disconnection does not steal the active tab");
            await manager.CloseTabAsync(duplicate);
            Require(duplicate.IsDisposed && !duplicate.IsLocalShellActive && vm.IsConnected, "Closing a disconnected tab releases its local Shell without affecting another session");

            ((IInvokeProvider)new ButtonAutomationPeer(disconnect)).Invoke();
            await UntilAsync(() => Task.FromResult(vm.IsLocalShellActive && !vm.IsBusy));
            Require(vm.IsLocalShellActive && Received(vm).Contains("logout", StringComparison.Ordinal), "Manual disconnect also returns to local Shell and retains history");
            var handshake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Connecting = async token => { handshake.TrySetResult(); await Task.Delay(Timeout.Infinite, token); };
            var pending = manager.OpenOrReconnectProfileAsync(profile);
            await handshake.Task;
            await manager.OpenOrReconnectProfileAsync(profile);
            Require(manager.Sessions.Count == 1 && vm.IsBusy, "Opening an in-flight connection selects it without creating another tab or handshake");
            await Task.WhenAll(pending, vm.DisconnectCommand.ExecuteAsync(null)).WaitAsync(TimeSpan.FromSeconds(5));
            Require(!vm.IsBusy && vm.IsLocalShellActive && vm.ConnectCommand.CanExecute(null), "Cancelling a retry restores local Shell and allows another attempt");
            await manager.CloseTabAsync(vm);
            await vm.SendTerminalInputAsync("late input");
            Require(vm.IsDisposed && !vm.IsLocalShellActive && manager.Sessions.Count == 0, "Closing the last disconnected session prevents the local Shell from restarting");
        }
        finally { window.Close(); }
    }

    private static async Task LatestProfileTabAsync(string directory)
    {
        using (var state = new WorkspaceStateStore(directory)) state.SaveRemote([], -1);
        var service = new TestService();
        var profile = new RemoteConnectionProfile { Name = "linked loopback", Host = "127.0.0.1", Protocol = RemoteProtocol.Ssh, Port = 22 };
        await using (var manager = new RemoteDebugWorkspaceViewModel(service, directory))
        {
            manager.Profiles.Add(profile);
            await manager.OpenOrReconnectProfileAsync(profile);
            var first = manager.SelectedSession!;
            first.NetworkStatus.DisableCommand.Execute(null);
            await manager.OpenOrReconnectProfileAsync(profile);
            var second = manager.SelectedSession!;
            second.NetworkStatus.DisableCommand.Execute(null);
            Require(manager.Sessions.Count == 2 && service.Sessions.Count == 2 && !ReferenceEquals(first, second) && first.IsConnected && second.IsConnected,
                "Opening a connected profile creates and selects a new independent tab");

            await first.DisconnectCommand.ExecuteAsync(null);
            manager.SelectTab(first);
            await manager.OpenOrReconnectProfileAsync(profile);
            var latest = manager.SelectedSession!;
            latest.NetworkStatus.DisableCommand.Execute(null);
            Require(manager.Sessions.Count == 3 && !first.IsConnected && second.IsConnected && latest.IsConnected && !ReferenceEquals(latest, second),
                "An older disconnected active tab cannot replace the connection list's latest connected binding");

            await latest.DisconnectCommand.ExecuteAsync(null);
            manager.SelectTab(first);
            await manager.OpenOrReconnectProfileAsync(profile);
            Require(manager.Sessions.Count == 3 && ReferenceEquals(manager.ActiveTab, latest) && latest.IsConnected && !first.IsConnected,
                "The connection list reconnects only its latest bound tab even when an older disconnected tab is selected");
            await first.ConnectCommand.ExecuteAsync(null);
            await latest.DisconnectCommand.ExecuteAsync(null);
            await manager.OpenOrReconnectProfileAsync(profile);
            Require(manager.Sessions.Count == 3 && ReferenceEquals(manager.ActiveTab, latest) && latest.IsConnected && first.IsConnected,
                "An older tab's own reconnect does not take over the connection list binding");
            await manager.DuplicateTabAsync(latest);
            var duplicate = manager.SelectedSession!;
            duplicate.NetworkStatus.DisableCommand.Execute(null);
            await latest.DisconnectCommand.ExecuteAsync(null);
            await manager.OpenOrReconnectProfileAsync(profile);
            Require(manager.Sessions.Count == 4 && ReferenceEquals(manager.ActiveTab, latest) && latest.IsConnected && duplicate.IsConnected,
                "Explicit duplication preserves the connection list binding");
            await manager.CloseTabAsync(duplicate);
            await manager.CloseTabAsync(latest);
            await first.DisconnectCommand.ExecuteAsync(null);
            manager.SelectTab(first);
            await manager.OpenOrReconnectProfileAsync(profile);
            latest = manager.SelectedSession!;
            latest.NetworkStatus.DisableCommand.Execute(null);
            Require(manager.Sessions.Count == 3 && latest.IsConnected && !first.IsConnected && !ReferenceEquals(latest, second),
                "Closing the linked tab makes the next list open create a new tab without reviving older tabs");
            manager.SetTabTitle(latest, "列表关联标签");
            manager.MoveTab(latest, first, after: false);
            manager.SelectTab(first);
        }

        service = new TestService();
        await using (var manager = new RemoteDebugWorkspaceViewModel(service, directory))
        {
            var linked = manager.Sessions.Single(session => session.TabTitle == "列表关联标签");
            var saved = manager.Profiles.Single(item => item.Name == profile.Name);
            await manager.OpenOrReconnectProfileAsync(saved);
            linked.NetworkStatus.DisableCommand.Execute(null);
            Require(manager.Sessions.Count == 3 && service.Sessions.Count == 1 && ReferenceEquals(manager.ActiveTab, linked) && linked.IsConnected,
                "Restoring reordered tabs preserves the exact connection list binding without reconnecting older tabs");
            await manager.CloseTabAsync(linked);
        }
        service = new TestService();
        await using (var manager = new RemoteDebugWorkspaceViewModel(service, directory))
        {
            var older = manager.Sessions.ToArray();
            await manager.OpenOrReconnectProfileAsync(manager.Profiles.Single(item => item.Name == profile.Name));
            var latest = manager.SelectedSession!;
            latest.NetworkStatus.DisableCommand.Execute(null);
            Require(manager.Sessions.Count == 3 && latest.IsConnected && older.All(session => !session.IsConnected && !ReferenceEquals(session, latest)),
                "Restarting after the linked tab was closed keeps older tabs unbound");
        }
    }

    private static async Task TelnetEofAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        await using var vm = new RemoteWorkspaceViewModel(new RemoteDebugService(), new() { Protocol = RemoteProtocol.Telnet, Host = "127.0.0.1", Port = port });
        vm.NetworkStatus.DisableCommand.Execute(null);
        await vm.ConnectCommand.ExecuteAsync(null);
        using var peer = await listener.AcceptTcpClientAsync();
        await peer.GetStream().WriteAsync(Encoding.UTF8.GetBytes("telnet-final-output\r\nlogout\r\n"));
        peer.Client.Shutdown(SocketShutdown.Send);
        await UntilAsync(() => Task.FromResult(vm.IsLocalShellActive));
        await vm.SendTerminalInputAsync("Write-Output ('TELNET-' + 'LOCAL-OK')\r");
        await UntilAsync(() => Task.FromResult(Received(vm).Contains("TELNET-LOCAL-OK", StringComparison.Ordinal)));
        Require(!vm.IsConnected && Received(vm).Contains("telnet-final-output", StringComparison.Ordinal), "A real loopback Telnet EOF preserves final output and returns to a working local Shell");
        await vm.ConnectCommand.ExecuteAsync(null);
        using var second = await listener.AcceptTcpClientAsync();
        Require(vm.IsConnected && !vm.IsLocalShellActive, "A real transport reconnects after EOF in the original session");
    }

    internal static async Task SshFallbackAsync(int port)
    {
        await using var vm = new RemoteWorkspaceViewModel(new RemoteDebugService(), new()
        {
            Name = "loopback SSH", Host = "127.0.0.1", Port = port, Username = "regression", Password = "loopback-only", AcceptUnknownHostKey = true
        });
        vm.NetworkStatus.DisableCommand.Execute(null);
        await vm.ConnectCommand.ExecuteAsync(null);
        Require(vm.IsConnected, "The SSH fallback regression establishes a real SSH.NET session");
        await vm.SendTerminalInputAsync("__exit__\r");
        await UntilAsync(() => Task.FromResult(vm.IsLocalShellActive));
        await vm.SendTerminalInputAsync("Write-Output ('SSH-' + 'LOCAL-OK')\r");
        await UntilAsync(() => Task.FromResult(Received(vm).Contains("SSH-LOCAL-OK", StringComparison.Ordinal)));
        Require(!vm.IsConnected && Received(vm).Contains("SHELL-CLOSED", StringComparison.Ordinal), "A real SSH shell exit preserves final output and enters a working local Shell");
        await vm.ConnectCommand.ExecuteAsync(null);
        Require(vm.IsConnected && !vm.IsLocalShellActive, "The same SSH tab reconnects after remote shell exit");
        await vm.SendTerminalInputAsync("__disconnect__\r");
        await UntilAsync(() => Task.FromResult(vm.IsLocalShellActive));
        await vm.SendTerminalInputAsync("Write-Output ('SSH-DROP-' + 'LOCAL-OK')\r");
        await UntilAsync(() => Task.FromResult(Received(vm).Contains("SSH-DROP-LOCAL-OK", StringComparison.Ordinal)));
        Require(!vm.IsConnected, "A real SSH transport loss also returns to a working local Shell");
        await vm.ConnectCommand.ExecuteAsync(null);
        Require(vm.IsConnected && !vm.IsLocalShellActive, "The same SSH tab reconnects after a dropped transport");
    }

    private static async Task RestoredAndDesktopTabsAsync(string directory)
    {
        var profile = new RemoteConnectionProfile { Name = "restored loopback", Host = "127.0.0.1", Protocol = RemoteProtocol.Ssh };
        using (var state = new WorkspaceStateStore(directory)) state.SaveRemote([new() { Profile = RemoteTabProfile.Capture(profile), CustomTitle = "恢复的标签" }], 0);
        var service = new TestService();
        await using var manager = new RemoteDebugWorkspaceViewModel(service, directory);
        var restored = manager.SelectedSession!;
        Require(!restored.IsConnected && !restored.IsLocalShellActive && service.Sessions.Count == 0, "Restoring a remote tab starts neither a remote connection nor a fallback process");
        await manager.OpenOrReconnectProfileAsync(profile);
        Require(manager.Sessions.Count == 1 && ReferenceEquals(manager.ActiveTab, restored) && restored.IsConnected && restored.TabTitle == "恢复的标签", "Opening a matching saved profile reuses the restored tab");
        profile = new() { Name = "loopback desktop", Host = "127.0.0.1", Protocol = RemoteProtocol.Vnc, Port = 5900 };
        manager.OpenDesktop(profile);
        var desktop = manager.SelectedDesktop!;
        desktop.SetState("已断开", "loopback disconnected");
        var requests = 0;
        desktop.ConnectRequested += (_, _) => { requests++; desktop.SetState("连接中", "loopback handshake"); };
        await manager.OpenOrReconnectProfileAsync(profile);
        await manager.OpenOrReconnectProfileAsync(profile);
        Require(manager.DesktopSessions.Count == 1 && requests == 1 && ReferenceEquals(manager.ActiveTab, desktop), "A disconnected desktop reuses its tab and suppresses repeat handshakes");
        desktop.SetState("已连接", "loopback connected");
        await manager.OpenOrReconnectProfileAsync(profile);
        var latest = manager.SelectedDesktop!;
        desktop.SetState("已断开", "old loopback disconnected");
        manager.SelectTab(desktop);
        await manager.OpenOrReconnectProfileAsync(profile);
        Require(manager.DesktopSessions.Count == 2 && !ReferenceEquals(desktop, latest) && ReferenceEquals(manager.ActiveTab, latest) && requests == 1,
            "A connected desktop opens a new bound tab and its older disconnected tab cannot take over");
        var latestRequests = 0;
        latest.ConnectRequested += (_, _) => { latestRequests++; latest.SetState("连接中", "new loopback handshake"); };
        latest.SetState("已断开", "new loopback disconnected");
        await manager.OpenOrReconnectProfileAsync(profile);
        Require(manager.DesktopSessions.Count == 2 && latestRequests == 1 && requests == 1 && ReferenceEquals(manager.ActiveTab, latest),
            "The connection list reconnects the newest desktop binding");
    }

    private static string Received(RemoteWorkspaceViewModel vm) => string.Concat(vm.Terminal.Entries.Where(entry => entry.IsReceived).Select(entry => Encoding.UTF8.GetString(entry.Data)));
    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!await condition()) { if (DateTime.UtcNow > deadline) throw new TimeoutException("Reconnect regression timed out"); await Task.Delay(40); }
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T match) yield return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(parent, i))) yield return child;
    }
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }

    private sealed class TestService : IRemoteDebugService
    {
        public List<TestSession> Sessions { get; } = [];
        public Exception? NextError { get; set; }
        public Func<CancellationToken, Task>? Connecting { get; set; }
        public IRemoteDebugSession CreateSession(RemoteConnectionProfile profile)
        {
            var session = new TestSession(profile, this);
            Sessions.Add(session);
            return session;
        }
    }

    private sealed class TestSession(RemoteConnectionProfile profile, TestService owner) : IRemoteDebugSession
    {
        public RemoteConnectionProfile Profile => profile;
        public RemoteSessionState State { get; private set; }
        public string? HomeDirectory => "/";
        public string? HostPlatform => "linux";
        public bool SupportsDirectoryManagement => State == RemoteSessionState.Connected;
        public int DisposeCount { get; private set; }
        public int SendCount { get; private set; }
        public Func<CancellationToken, Task>? Listing { get; set; }
        public event EventHandler<string>? TextReceived;
        public event EventHandler<string>? ConnectionLogReceived;
#pragma warning disable CS0067
        public event EventHandler<RemotePerformanceSnapshot>? PerformanceChanged;
#pragma warning restore CS0067
        public event EventHandler<RemoteSessionState>? StateChanged;
        public void SetState(RemoteSessionState state) { State = state; StateChanged?.Invoke(this, state); }
        public void Emit(string text) => TextReceived?.Invoke(this, text);
        public async Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            SetState(RemoteSessionState.Connecting);
            if (owner.Connecting is { } connecting) await connecting(cancellationToken);
            if (owner.NextError is { } error)
            {
                ConnectionLogReceived?.Invoke(this, error.Message);
                SetState(RemoteSessionState.Faulted);
                throw error;
            }
            cancellationToken.ThrowIfCancellationRequested();
            SetState(RemoteSessionState.Connected);
            Emit("Connected to loopback regression host.\r\nremote@loopback:~$ ");
        }
        public Task DisconnectAsync(CancellationToken cancellationToken = default) { SetState(RemoteSessionState.Disconnected); return Task.CompletedTask; }
        public Task SendAsync(string text, CancellationToken cancellationToken = default) { SendCount++; return Task.CompletedTask; }
        public Task ResizeAsync(int columns, int rows, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public async Task<IReadOnlyList<RemoteDirectoryEntry>> ListDirectoryAsync(string path, CancellationToken cancellationToken = default) { if (Listing is { } listing) await listing(cancellationToken); return []; }
        public Task DownloadFileAsync(string remotePath, string localPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DownloadPreviewAsync(string remotePath, string localPath, long maxBytes, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UploadFileAsync(string localPath, string remotePath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string path, bool directory, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() { DisposeCount++; State = RemoteSessionState.Disconnected; return ValueTask.CompletedTask; }
    }
}
