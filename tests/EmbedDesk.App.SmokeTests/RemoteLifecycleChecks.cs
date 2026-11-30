using System.IO;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using EmbedDesk.App.Controls;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Models;
using Renci.SshNet.Common;
using EmbedDesk.Infrastructure.Remote;
using Microsoft.Web.WebView2.Wpf;

namespace EmbedDesk.App.SmokeTests;

internal static class RemoteLifecycleChecks
{
    public static async Task RunAsync()
    {
        await TerminalFailuresAsync();
        await CloseDuringConnectAsync();
        await CloseDuringDirectoryReadAsync();
        await CloseDuringSaveAsync();
        await CloseFailureAsync();
        await WorkspaceDisposeToleratesSessionFailureAsync();
        await ProtocolCloseDuringHandshakeAsync();
        await TelnetDisconnectAsync();
        await TerminalDisposalAsync();
    }

    private static async Task TerminalFailuresAsync()
    {
        var service = new TestService();
        await using var vm = CreateWorkspace(service);
        await vm.ConnectCommand.ExecuteAsync(null);
        service.Session.SendError = new SshConnectionException("loopback connection lost");
        await vm.SendTerminalInputAsync("test");
        Require(vm.LastError.Contains("发送失败"), "SSH transport errors stay in the session instead of escaping the input event");
        service.Session.ResizeError = new SshConnectionException("loopback connection lost");
        await vm.ResizeTerminalAsync(81, 24);
        Require(vm.LastError.Contains("终端调整失败"), "SSH resize errors stay in the session");

        service.Session.SendError = new ObjectDisposedException("shell");
        await vm.SendTerminalInputAsync("test");
        Require(vm.LastError.Contains("发送失败"), "Late input tolerates an already disposed shell");

        var cancelled = new TestService();
        cancelled.Session.ConnectError = new OperationCanceledException("loopback handshake cancelled");
        await using var failed = CreateWorkspace(cancelled);
        await failed.ConnectCommand.ExecuteAsync(null);
        Require(!string.IsNullOrWhiteSpace(failed.LastError), "Unexpected handshake cancellation is reported without escaping the connect command");
    }

    private static async Task CloseDuringConnectAsync()
    {
        var service = new TestService();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Session.Connecting = async token =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        await using var vm = CreateWorkspace(service);
        var connect = vm.ConnectCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var firstClose = vm.DisposeAsync().AsTask();
        var secondClose = vm.DisposeAsync().AsTask();
        await Task.WhenAll(connect, firstClose, secondClose).WaitAsync(TimeSpan.FromSeconds(5));
        Require(service.Session.DisposeCount == 1 && !vm.IsConnected && !vm.IsWorkspaceReady,
            "Closing during a handshake cancels and joins it, then disposes the session once");
        Require(!vm.ConnectCommand.CanExecute(null), "A closed session cannot reconnect");
        var sends = service.Session.SendCount;
        await vm.SendTerminalInputAsync("late input");
        await vm.ResizeTerminalAsync(90, 25);
        Require(service.Session.SendCount == sends, "Closed tabs ignore late terminal events");

        var disconnectService = new TestService();
        var disconnectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        disconnectService.Session.Connecting = async token =>
        {
            disconnectStarted.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        await using var disconnectVm = CreateWorkspace(disconnectService);
        var pending = disconnectVm.ConnectCommand.ExecuteAsync(null);
        await disconnectStarted.Task;
        await Task.WhenAll(disconnectVm.DisconnectCommand.ExecuteAsync(null), pending).WaitAsync(TimeSpan.FromSeconds(5));
        Require(!disconnectVm.IsBusy && !disconnectVm.IsConnected && disconnectVm.ConnectCommand.CanExecute(null),
            "Disconnect cancels an in-flight handshake and allows retry");
    }

    private static async Task CloseDuringDirectoryReadAsync()
    {
        var service = new TestService();
        await using var vm = CreateWorkspace(service);
        await vm.ConnectCommand.ExecuteAsync(null);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Session.Listing = async token =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        var refresh = vm.RefreshDirectoryCommand.ExecuteAsync(null);
        await started.Task;
        await Task.WhenAll(refresh, vm.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(5));
        Require(service.Session.DisposeCount == 1 && !vm.IsBusy, "Closing cancels directory work before releasing the connection");
    }

    private static async Task CloseFailureAsync()
    {
        var service = new TestService();
        var directory = Path.Combine(Path.GetTempPath(), "EmbedDesk-Lifecycle", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using (var state = new WorkspaceStateStore(directory)) state.SaveRemote([], -1);
            await using var manager = new RemoteDebugWorkspaceViewModel(service, directory);
            await manager.OpenProfileInNewTabAsync(new() { Name = "Loopback", Host = "127.0.0.1" }, saveProfiles: false);
            var vm = manager.SelectedSession!;
            service.Session.DisposeError = new IOException("loopback teardown failed");
            await manager.CloseTabAsync(vm);
            Require(manager.Status.Contains("失败"), "A close failure is reported without escaping the tab click event");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task WorkspaceDisposeToleratesSessionFailureAsync()
    {
        var first = new TestSession { DisposeError = new IOException("loopback teardown failed") };
        var second = new TestSession();
        var sessions = new Queue<TestSession>([first, second]);
        var service = new DelegateService(() => sessions.Dequeue());
        var directory = Path.Combine(Path.GetTempPath(), "EmbedDesk-DisposeResilience-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using (var state = new WorkspaceStateStore(directory)) state.SaveRemote([], -1);
            var manager = new RemoteDebugWorkspaceViewModel(service, directory);
            await manager.OpenProfileInNewTabAsync(new() { Name = "Loopback 1", Host = "127.0.0.1" }, saveProfiles: false);
            await manager.OpenProfileInNewTabAsync(new() { Name = "Loopback 2", Host = "127.0.0.1" }, saveProfiles: false);
            await manager.DisposeAsync();
            Require(first.DisposeCount == 1 && second.DisposeCount == 1 && manager.Sessions.Count == 0,
                "Workspace shutdown isolates session disposal errors and still cleans up remaining sessions");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task CloseDuringSaveAsync()
    {
        var service = new TestService();
        var directory = Path.Combine(Path.GetTempPath(), "EmbedDesk-SaveLifecycle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using (var state = new WorkspaceStateStore(directory)) state.SaveRemote([], -1);
            await using var manager = new RemoteDebugWorkspaceViewModel(service, directory);
            await manager.OpenProfileInNewTabAsync(new() { Name = "Loopback", Host = "127.0.0.1" }, saveProfiles: false);
            var vm = manager.SelectedSession!;
            await vm.OpenEntryAsync(new(new("config.txt", "/config.txt", false, 10, null, "")));
            var document = manager.Documents.Single();
            document.Text = "changed loopback file";
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            service.Session.Uploading = async token => { started.SetResult(); await Task.Delay(Timeout.Infinite, token); };
            var saving = document.SaveCommand.ExecuteAsync(null);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.WhenAll(saving, manager.CloseTabAsync(vm)).WaitAsync(TimeSpan.FromSeconds(5));
            Require(manager.Documents.Count == 0 && manager.Sessions.Count == 0 && service.Session.DisposeCount == 1 && !File.Exists(document.CachePath),
                "Closing a session cancels and joins a stalled document save before deleting its preview and connection");
            Require(document.Status.StartsWith("保存失败", StringComparison.Ordinal), "A cancelled document save never reports success");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task ProtocolCloseDuringHandshakeAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        await using var session = new RemoteDebugService().CreateSession(new() { Host = "127.0.0.1", Port = port, Username = "regression" });
        var connecting = session.ConnectAsync();
        using var peer = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var closing = session.DisposeAsync().AsTask();
        try { await connecting.WaitAsync(TimeSpan.FromSeconds(5)); throw new InvalidOperationException("The cancelled handshake unexpectedly succeeded"); }
        catch (OperationCanceledException) { }
        await Task.WhenAll(closing, session.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(5));
        Require(session.State == RemoteSessionState.Disconnected, "Real SSH.NET teardown cancels a blocked banner exchange and joins concurrent closes");
    }

    private static async Task TelnetDisconnectAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        await using var session = new RemoteDebugService().CreateSession(new() { Protocol = RemoteProtocol.Telnet, Host = "127.0.0.1", Port = port });
        var output = new ConcurrentQueue<string>();
        session.TextReceived += (_, text) => output.Enqueue(text);
        await session.ConnectAsync();
        using var peer = await listener.AcceptTcpClientAsync();
        await peer.GetStream().WriteAsync(Encoding.UTF8.GetBytes("final output\r\n"));
        peer.Client.Shutdown(SocketShutdown.Send);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.StateChanged += (_, state) => { if (state == RemoteSessionState.Disconnected) disconnected.TrySetResult(); };
        if (session.State != RemoteSessionState.Disconnected) await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Require(string.Concat(output) == "final output\r\n", "Remote EOF drains pending terminal output and changes the session to disconnected");
        await Task.WhenAll(session.DisconnectAsync(), session.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(5));
        Require(session.State == RemoteSessionState.Disconnected, "Disconnected transports support concurrent disconnect and dispose");
    }

    private static async Task TerminalDisposalAsync()
    {
        await using var vm = CreateWorkspace(new TestService());
        await vm.ConnectCommand.ExecuteAsync(null);
        var control = new RemoteWorkspace { DataContext = vm };
        var window = new Window { Title = "Remote terminal lifecycle", Width = 800, Height = 600, Content = control };
        window.Show();
        try
        {
            var terminal = (ShellTerminal)control.FindName("TerminalControl");
            var browser = (WebView2)terminal.FindName("Browser");
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (browser.CoreWebView2 is null || await browser.ExecuteScriptAsync("typeof terminal !== 'undefined'") != "true")
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("Terminal initialization timed out");
                await Task.Delay(30);
            }
            // Start replay while closing, exercising the pending WebView2 callback.
            vm.Terminal.Add(DateTimeOffset.Now, true, Encoding.UTF8.GetBytes("closing output\r\n"));
            vm.Terminal.Clear();
            await vm.DisposeAsync();
            await Task.Delay(100);
            var browserDisposed = false;
            try { _ = browser.CoreWebView2; }
            catch (ObjectDisposedException) { browserDisposed = true; }
            Require(browserDisposed, "Closing an SSH tab releases its WebView2 and tolerates a pending terminal replay");
        }
        finally { window.Close(); }
    }

    private static RemoteWorkspaceViewModel CreateWorkspace(TestService service)
    {
        var vm = new RemoteWorkspaceViewModel(service, new() { Host = "127.0.0.1" });
        vm.NetworkStatus.DisableCommand.Execute(null);
        return vm;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }

    private sealed class DelegateService(Func<IRemoteDebugSession> factory) : IRemoteDebugService
    {
        public IRemoteDebugSession CreateSession(RemoteConnectionProfile profile) => factory();
    }

    private sealed class TestService : IRemoteDebugService
    {
        public TestSession Session { get; } = new();
        public IRemoteDebugSession CreateSession(RemoteConnectionProfile profile) => Session;
    }

    private sealed class TestSession : IRemoteDebugSession
    {
        public RemoteConnectionProfile Profile { get; } = new() { Host = "127.0.0.1" };
        public RemoteSessionState State { get; private set; }
        public string? HomeDirectory => "/";
        public string? HostPlatform => "linux";
        public bool SupportsDirectoryManagement => true;
        public Func<CancellationToken, Task>? Connecting { get; set; }
        public Func<CancellationToken, Task>? Listing { get; set; }
        public Exception? SendError { get; set; }
        public Exception? ResizeError { get; set; }
        public Exception? ConnectError { get; set; }
        public Exception? DisposeError { get; set; }
        public int DisposeCount { get; private set; }
        public int SendCount { get; private set; }
#pragma warning disable CS0067
        public event EventHandler<string>? TextReceived;
        public event EventHandler<string>? ConnectionLogReceived;
        public event EventHandler<RemotePerformanceSnapshot>? PerformanceChanged;
#pragma warning restore CS0067
        public event EventHandler<RemoteSessionState>? StateChanged;
        public async Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            if (ConnectError is { } error) throw error;
            if (Connecting is { } connecting) await connecting(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            State = RemoteSessionState.Connected;
            StateChanged?.Invoke(this, State);
        }
        public Task DisconnectAsync(CancellationToken cancellationToken = default) { State = RemoteSessionState.Disconnected; return Task.CompletedTask; }
        public Task SendAsync(string text, CancellationToken cancellationToken = default)
        {
            SendCount++;
            return SendError is { } error ? Task.FromException(error) : Task.CompletedTask;
        }
        public Task ResizeAsync(int columns, int rows, CancellationToken cancellationToken = default) => ResizeError is { } error ? Task.FromException(error) : Task.CompletedTask;
        public async Task<IReadOnlyList<RemoteDirectoryEntry>> ListDirectoryAsync(string path, CancellationToken cancellationToken = default)
        {
            if (Listing is { } listing) await listing(cancellationToken);
            return [];
        }
        public Task DownloadFileAsync(string remotePath, string localPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DownloadPreviewAsync(string remotePath, string localPath, long maxBytes, CancellationToken cancellationToken = default) => File.WriteAllTextAsync(localPath, "loopback preview", cancellationToken);
        public Func<CancellationToken, Task>? Uploading { get; set; }
        public Task UploadFileAsync(string localPath, string remotePath, CancellationToken cancellationToken = default) => Uploading?.Invoke(cancellationToken) ?? Task.CompletedTask;
        public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string path, bool directory, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            State = RemoteSessionState.Disconnected;
            // The simulated resource is released even when teardown reports an error.
            return DisposeError is { } error ? ValueTask.FromException(error) : ValueTask.CompletedTask;
        }
    }
}
