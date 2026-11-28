using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using EmbedDesk.App.Controls;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Core.Models;
using EmbedDesk.Infrastructure.Remote;
using Microsoft.Web.WebView2.Wpf;

namespace EmbedDesk.App.SmokeTests;

// Run with loopback_ssh.py to exercise actual SSH.NET, terminal replay and awk.
internal static class SshIntegrationChecks
{
    // Protocol-only check for isolated publish builds; independent of desktop input focus.
    public static async Task RunProtocolAsync(int port)
    {
        using var log = new StreamWriter(Path.Combine(Path.GetTempPath(), "embeddesk-ssh-protocol-check.txt")) { AutoFlush = true };
        var previousOutput = Console.Out;
        Console.SetOut(log);
        try { await RunProtocolCoreAsync(port); }
        catch (Exception ex) { Console.WriteLine(ex); throw; }
        finally { Console.SetOut(previousOutput); }
    }

    private static async Task RunProtocolCoreAsync(int port)
    {
        await using var session = new RemoteDebugService().CreateSession(new RemoteConnectionProfile
        {
            Host = "127.0.0.1", Port = port, Username = "regression", Password = "loopback-only", AcceptUnknownHostKey = true
        });
        var output = new StringBuilder();
        var gate = new object();
        EmbedDesk.Core.Models.RemotePerformanceSnapshot? latest = null;
        session.TextReceived += (_, text) => { lock (gate) output.Append(text); };
        session.PerformanceChanged += (_, snapshot) => { lock (gate) latest = snapshot; };
        await session.ResizeAsync(91, 23);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        await session.ConnectAsync();
        Console.WriteLine($"METRIC isolated SSH connect (includes intentional fixture delays): {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.0} ms");
        await WaitAsync(() => { lock (gate) return Task.FromResult(output.ToString().Contains("MOTD-END")); });
        string received; lock (gate) received = output.ToString();
        Require(session.State == RemoteSessionState.Connected && received.Contains("PTY=91x23") && received.Contains("拆包中文"), "Published SSH authenticates and preserves PTY size and split UTF-8");
        Require(Enumerable.Range(0, 600).All(i => received.Split($"MOTD-{i:000}:").Length == 2), "Published SSH receives all 600 MOTD lines exactly once");
        await WaitAsync(() => { lock (gate) return Task.FromResult(latest?.CpuPercent is not null); });
        lock (gate) Require(Math.Abs(latest!.CpuPercent!.Value - 40) < .01 && latest.MemoryPercent == 60, "Published SSH collects real remote command output");
        await session.ResizeAsync(83, 19);
        await session.SendAsync("__tty_size__PACKED\r");
        await WaitAsync(() => { lock (gate) return Task.FromResult(output.ToString().Contains("TTY_SIZE_PACKED=83,19")); });
        Require(true, "Published SSH sends terminal input and resizes the remote TTY");
        await session.SendAsync("__exit__\r");
        await WaitAsync(() => Task.FromResult(session.State == RemoteSessionState.Disconnected));
        lock (gate) Require(output.ToString().Contains("SHELL-CLOSED"), "A remote shell exit drains its final output and marks SSH disconnected");
        await Task.WhenAll(session.DisconnectAsync(), session.DisconnectAsync()).WaitAsync(TimeSpan.FromSeconds(5));
        await session.ConnectAsync();
        await session.SendAsync("__disconnect__\r");
        await WaitAsync(() => Task.FromResult(session.State == RemoteSessionState.Disconnected));
        await session.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Require(true, "An SSH session reconnects after shell exit and closes safely after transport loss");
        await CloseWhileInitializingAsync(port);
        await SftpLifecycleAsync(port);
        await RemoteReconnectChecks.SshFallbackAsync(port);
    }

    private static async Task CloseWhileInitializingAsync(int port)
    {
        await using var vm = new RemoteWorkspaceViewModel(new RemoteDebugService(), new()
        {
            Host = "127.0.0.1", Port = port, Username = "regression", Password = "loopback-only", AcceptUnknownHostKey = true
        });
        vm.NetworkStatus.DisableCommand.Execute(null);
        var connecting = vm.ConnectCommand.ExecuteAsync(null);
        await WaitAsync(() => Task.FromResult(vm.IsWorkspaceReady));
        Require(!connecting.IsCompleted, "Lifecycle check reaches a live shell while optional initialization is pending");
        var operations = Enumerable.Range(0, 30).SelectMany(i => new[]
        {
            vm.SendTerminalInputAsync("test\r"), vm.ResizeTerminalAsync(80 + i, 24 + i)
        }).ToList();
        operations.Add(connecting);
        operations.Add(vm.DisposeAsync().AsTask());
        operations.Add(vm.DisposeAsync().AsTask());
        await Task.WhenAll(operations).WaitAsync(TimeSpan.FromSeconds(10));
        Require(!vm.IsConnected && !vm.IsWorkspaceReady && !vm.IsBusy,
            "Closing a real SSH tab joins initialization, queued sends and resizes without crashing");
    }

    private static async Task SftpLifecycleAsync(int port)
    {
        await using var vm = new RemoteWorkspaceViewModel(new RemoteDebugService(), new()
        {
            Host = "127.0.0.1", Port = port, Username = "sftp-regression", Password = "loopback-only", AcceptUnknownHostKey = true
        });
        vm.NetworkStatus.DisableCommand.Execute(null);
        await vm.ConnectCommand.ExecuteAsync(null);
        Require(vm.SupportsDirectoryManagement && vm.DirectoryEntries.Any(entry => entry.Name == "config.txt"),
            "Real SFTP lists directories through cancellable operations");
        var entry = vm.DirectoryEntries.Single(entry => entry.Name == "config.txt");
        RemoteFileDocumentViewModel? preview = null;
        vm.DocumentOpened += (_, document) => preview = document;
        await vm.OpenEntryAsync(entry);
        Require(preview?.Text == "loopback file\n", "Real SFTP previews preserve file contents");
        var directory = Path.Combine(Path.GetTempPath(), "EmbedDesk-Sftp", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var localPath = Path.Combine(directory, "config.txt");
            await vm.DownloadAsync(entry, localPath);
            Require(await File.ReadAllTextAsync(localPath) == "loopback file\n", "Real SFTP downloads preserve file contents");
            await File.WriteAllTextAsync(localPath, "updated loopback file\n");
            await vm.UploadAsync(localPath);
            await vm.DownloadAsync(entry, localPath);
            Require(await File.ReadAllTextAsync(localPath) == "updated loopback file\n", "Real SFTP uploads can overwrite an existing file");

            var listing = vm.NavigateRemoteAsync("/slow");
            await Task.Delay(100);
            Require(!listing.IsCompleted, "SFTP close check has a directory request waiting on the server: " + vm.LastError);
            await Task.WhenAll(listing, vm.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(5));
            Require(!vm.IsBusy && !vm.IsConnected, "Closing an SSH tab cancels a stalled real SFTP request and releases the clients");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    public static async Task RunAsync(int port)
    {
        await using var vm = new RemoteWorkspaceViewModel(new RemoteDebugService(), new RemoteConnectionProfile
        {
            Name = "SSH 回归测试", Host = "127.0.0.1", Port = port, Username = "regression",
            Password = "loopback-only", AcceptUnknownHostKey = true
        });
        var control = new RemoteWorkspace { DataContext = vm };
        var window = new Window { Title = "SSH integration", Content = control, Width = 1120, Height = 780 };
        window.Show();
        try
        {
            var terminal = (ShellTerminal)control.FindName("TerminalControl");
            var browser = (WebView2)terminal.FindName("Browser");
            await WaitAsync(async () => browser.CoreWebView2 is not null && await browser.ExecuteScriptAsync("typeof terminal !== 'undefined' && terminal.rows > 0") == "true");
            await Task.Delay(200);
            var size = await browser.ExecuteScriptAsync("({columns:terminal.cols,rows:terminal.rows})");
            using var dimensions = JsonDocument.Parse(size);
            var columns = dimensions.RootElement.GetProperty("columns").GetInt32();
            var rows = dimensions.RootElement.GetProperty("rows").GetInt32();
            var connect = vm.ConnectCommand.ExecuteAsync(null);
            await WaitAsync(() => Task.FromResult(vm.ConnectionLogText.Contains("SSH_MSG_KEXINIT")));
            Require(!vm.IsWorkspaceReady && !browser.IsVisible, "Real handshake is shown before the native terminal becomes visible");
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-ssh-handshake.png");
            await WaitAsync(() => Task.FromResult(vm.IsWorkspaceReady && Output(vm).Contains("MOTD-END")));
            Require(!connect.IsCompleted, "Full MOTD arrives while optional SFTP setup is still pending");
            await connect;
            Require(vm.IsConnected && !vm.SupportsDirectoryManagement, "A rejected SFTP subsystem leaves the shell connected");
            var expected = "AUTH-BANNER\r\n" + string.Concat(Enumerable.Range(0, 600).Select(i => $"MOTD-{i:000}: welcome 欢迎\r\n")) + $"PTY={columns}x{rows}\r\n拆包中文\r\nMOTD-END\r\nuser@test:~$ ";
            await File.WriteAllTextAsync(Path.Combine(Path.GetTempPath(), "embeddesk-ssh-output.txt"), Output(vm));
            await File.WriteAllTextAsync(Path.Combine(Path.GetTempPath(), "embeddesk-ssh-expected.txt"), expected);
            await File.WriteAllTextAsync(Path.Combine(Path.GetTempPath(), "embeddesk-ssh-log.txt"), vm.ConnectionLogText);
            Require(Output(vm) == expected, "Auth banner, all 600 MOTD lines, initial PTY size and split UTF-8 are preserved exactly");
            Require(vm.ConnectionLogText.Contains("SSH_MSG_USERAUTH_SUCCESS") && vm.ConnectionLogText.Contains("SHA256:") && !vm.ConnectionLogText.Contains("loopback-only"), "Connection log includes actual key exchange/authentication and host fingerprint without the password");
            var stamps = vm.ConnectionLogText.Split('\n').Where(line => line.StartsWith('[')).Select(line => line[..14]).ToArray();
            Require(stamps.SequenceEqual(stamps.OrderBy(stamp => stamp, StringComparer.Ordinal)), "Cross-thread connection events appear in chronological order");
            await WaitAsync(() => Task.FromResult(vm.CpuPercent.HasValue));
            Require(Math.Abs(vm.CpuPercent!.Value - 40) < .01 && vm.MemoryPercent == 60 && Math.Abs(vm.LoadPercent - 30) < .01,
                "Actual awk output yields 40% CPU, 60% memory and 30% normalized load");
            Require(vm.ReceiveBytes == 1300 && vm.TransmitBytes == 900 && vm.Uptime == "1天 01:01:01", "Network totals exclude loopback and uptime is parsed without uptime -p");
            Require(Math.Abs(((ProgressBar)control.FindName("CpuProgress")).Value - 40) < .01, "Performance values reach the visible progress bar");
            await Task.Delay(150);
            var screen = JsonSerializer.Deserialize<string>(await browser.ExecuteScriptAsync("Array.from({length:terminal.buffer.active.length},(_,i)=>terminal.buffer.active.getLine(i).translateToString(true)).join('\\n')"))!;
            Require(Enumerable.Range(0, 600).All(i => screen.Split($"MOTD-{i:000}:").Length == 2) && screen.Contains("拆包中文") && screen.Contains("MOTD-END"), "Every MOTD line is present exactly once in rendered xterm scrollback");
            await FileWorkspaceChecks.CaptureAsync(window, "embeddesk-ssh-performance.png");
            await WaitAsync(() => Task.FromResult(vm.PerformanceSource.StartsWith("读取失败：")));
            Require(vm.CpuPercent is null && vm.MemoryPercent is null, "Failed polling clears stale values and shows the server error");
            await WaitAsync(() => Task.FromResult(vm.CpuPercent.HasValue));
            Require(vm.IsConnected, "Polling recovers after an error without reconnecting the shell");
            var query = 0;
            foreach (var key in new byte[] { 0xBD, 0xBD, 0xBB, 0x30 })
            {
                await TerminalRegressionChecks.NativeZoomAsync(window, browser, key);
                var marker = $"TTY_SIZE_{++query}=";
                await vm.SendTerminalInputAsync($"__tty_size__{query}\r");
                var pattern = Regex.Escape(marker) + @"(\d+),(\d+)";
                await WaitAsync(() => Task.FromResult(Regex.IsMatch(Output(vm), pattern)));
                var match = Regex.Match(Output(vm), pattern);
                using var grid = JsonDocument.Parse(await browser.ExecuteScriptAsync("({cols:terminal.cols,rows:terminal.rows})"));
                Require(browser.ZoomFactor == 1 && int.Parse(match.Groups[1].Value) == grid.RootElement.GetProperty("cols").GetInt32()
                    && int.Parse(match.Groups[2].Value) == grid.RootElement.GetProperty("rows").GetInt32(),
                    $"SSH server PTY matches xterm after zoom key {key:X2}: {match.Value}");
            }
            await File.WriteAllTextAsync(Path.Combine(Path.GetTempPath(), "embeddesk-ssh-log.txt"), vm.ConnectionLogText);
        }
        finally { window.Close(); }
    }

    private static string Output(RemoteWorkspaceViewModel vm) => Encoding.UTF8.GetString(vm.Terminal.Entries.Where(entry => entry.IsReceived).SelectMany(entry => entry.Data).ToArray());
    private static async Task WaitAsync(Func<Task<bool>> ready)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!await ready()) { if (DateTime.UtcNow > deadline) throw new TimeoutException("SSH integration condition timed out"); await Task.Delay(30); }
    }
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }
}
