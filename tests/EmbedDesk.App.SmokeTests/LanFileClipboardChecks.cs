using System.IO;
using System.Reflection;
using System.Collections;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using EmbedDesk.App.Controls;
using EmbedDesk.Infrastructure.Networking;

namespace EmbedDesk.App.SmokeTests;

internal static class LanFileClipboardChecks
{
    public static async Task RunAsync(string shared)
    {
        var original = Clipboard.GetDataObject(); var host = new Window { Width = 300, Height = 180, ShowInTaskbar = false };
        var tools = new NetworkToolsWorkspace(); host.Content = tools; host.Show();
        var window = new LanFileShareWindow { Owner = host };
        try
        {
            window.Show();
            await Task.Delay(60);
            DeviceConnectionsChecks.Require(((Grid)window.FindName("ReceiveView")).IsVisible && !((Grid)window.FindName("BrowseView")).IsVisible,
                "LAN window defaults to the LocalSend-style receive view while keeping shared browse as a sub-feature");
            await CaptureAsync(window, "files-receive-default", 920, 660);
            await CaptureAsync(window, "files-receive-minimum", 740, 540);
            Click(window, "NavSendButton");
            window.AddDroppedPaths([Path.Combine(shared, "sub")]);
            await CaptureAsync(window, "files-send-default", 920, 660);
            await CaptureAsync(window, "files-send-minimum", 740, 540);
            Click(window, "ClearSelectionButton");
            Click(window, "NavSettingsButton");
            await CaptureAsync(window, "files-settings-minimum", 740, 540);
            Click(window, "NavBrowseButton");
            var copy = (Button)window.FindName("CopyConnectionButton");
            DeviceConnectionsChecks.Require(!copy.IsEnabled && ((TextBox)window.FindName("ServerCode")).IsReadOnly, "server credentials are selectable and sharing requires an active server");
            ((TextBox)window.FindName("Root")).Text = shared;
            Click(window, "StartServerButton"); await Operation(window);
            Click(window, "CopyConnectionButton"); var info = LanFileConnectionInfo.Parse(Clipboard.GetText());
            DeviceConnectionsChecks.Require(copy.IsEnabled && info.AccessCode == ((TextBox)window.FindName("ServerCode")).Text, "copy button exports the active server's current access code");
            ((TabControl)window.FindName("Modes")).SelectedIndex = 1;
            Click(window, "ImportConnectionButton");
            var address = (ComboBox)window.FindName("Server"); var code = (PasswordBox)window.FindName("Code");
            DeviceConnectionsChecks.Require(address.Text == info.Addresses[0] && code.Password == info.AccessCode && address.Items.Count == info.Addresses.Count, "clipboard import restores all candidate addresses and the access code");
            await Operation(window);
            DeviceConnectionsChecks.Require(((DataGrid)window.FindName("Entries")).Items.Count > 0 && ((Button)window.FindName("ConnectButton")).Background is not null,
                "clipboard import automatically browses the server and leaves an explicit connect action available");
            var oldItems = ((DataGrid)window.FindName("Entries")).ItemsSource; var oldAddress = address.Text; var oldCode = code.Password;
            Clipboard.SetText("malformed connection information"); Click(window, "ImportConnectionButton");
            DeviceConnectionsChecks.Require(address.Text == oldAddress && code.Password == oldCode && ReferenceEquals(((DataGrid)window.FindName("Entries")).ItemsSource, oldItems)
                && ((TextBlock)window.FindName("ErrorText")).Text.Length > 0, "invalid clipboard information leaves the current connection and listing intact");
            Click(window, "DiscoverButton");
            DeviceConnectionsChecks.Require(!((Button)window.FindName("ImportConnectionButton")).IsEnabled && !address.IsEnabled && !code.IsEnabled, "active operations prevent importing a different transfer target");
            await Operation(window);
            await CheckQueueAndBackgroundAsync(window, tools, shared, info.AccessCode);
            // Only synthetic values are rendered in screenshots; live addresses and access codes never reach artifacts.
            ((TabControl)window.FindName("Modes")).SelectedIndex = 0;
            ((TextBox)window.FindName("Root")).Text = "共享目录";
            ((TextBox)window.FindName("ServerStatus")).Text = "http://127.0.0.1:9100\nhttp://127.0.0.2:9100";
            ((TextBox)window.FindName("ServerCode")).Text = "012345ABCDEF";
            await CaptureAsync(window, "files-clipboard-server-default", 920, 660);
            await CaptureAsync(window, "files-clipboard-server-minimum", 740, 540);
            ((TabControl)window.FindName("Modes")).SelectedIndex = 1;
            Clipboard.SetText(LanFileConnectionInfo.Encode(["http://127.0.0.1:9100", "http://127.0.0.2:9100"], "012345ABCDEF"));
            Click(window, "ImportConnectionButton");
            await CaptureAsync(window, "files-clipboard-client-default", 920, 660);
            await CaptureAsync(window, "files-clipboard-client-minimum", 740, 540);
            DeviceConnectionsChecks.Require(((Button)window.FindName("ImportConnectionButton")).ActualWidth >= ((Button)window.FindName("ImportConnectionButton")).DesiredSize.Width && ((DataGrid)window.FindName("Entries")).ActualHeight > 60,
                "clipboard import controls and file listing fit the minimum window");
            await CheckIncomingConfirmUiAsync(window, shared);
            await CloseChoiceAsync(window, "StopButton");
            DeviceConnectionsChecks.Require(!window.IsVisible && !window.HasActiveWork && !window.IsBackgroundService, "stop and close waits for file service cleanup");
            Console.WriteLine("PASS LAN clipboard copy/import UI and default/minimum screenshots");
        }
        finally
        {
            await window.ShutdownAsync(); window.Close(); host.Close();
            if (original is null) Clipboard.Clear(); else Clipboard.SetDataObject(original, true);
        }
    }
    private static async Task CheckQueueAndBackgroundAsync(LanFileShareWindow window, NetworkToolsWorkspace tools, string shared, string accessCode)
    {
        var service = (LanFileService)typeof(LanFileShareWindow).GetField("_service", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        var endpoint = $"http://127.0.0.1:{service.Port}"; var address = (ComboBox)window.FindName("Server"); var code = (PasswordBox)window.FindName("Code");
        address.Text = endpoint; code.Password = accessCode;
        await Browse(window, "");
        DeviceConnectionsChecks.Require(!((Button)window.FindName("ParentButton")).IsEnabled, "root navigation disables going above the shared directory");
        var entries = (DataGrid)window.FindName("Entries"); entries.SelectedItem = entries.Items.Cast<object>().Single(e => Value<string>(e, "Name") == "sub");
        typeof(LanFileShareWindow).GetMethod("Entries_DoubleClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [entries, null]); await Operation(window);
        DeviceConnectionsChecks.Require(((TextBlock)window.FindName("CurrentPath")).Text == "/sub/" && ((Button)window.FindName("ParentButton")).IsEnabled, "double-click enters a shared child directory");
        Directory.CreateDirectory(Path.Combine(shared, "sub", "nested")); await Browse(window, "sub/nested/");
        Click(window, "ParentButton"); await Operation(window);
        DeviceConnectionsChecks.Require(((TextBlock)window.FindName("CurrentPath")).Text == "/sub/", "parent navigation remains inside the shared tree");
        Click(window, "ParentButton"); await Operation(window);
        DeviceConnectionsChecks.Require(((TextBlock)window.FindName("CurrentPath")).Text == "/" && !((Button)window.FindName("ParentButton")).IsEnabled, "parent navigation stops at the shared root");
        var sources = new List<string>();
        for (var index = 0; index < 4; index++)
        {
            var source = Path.Combine(Path.GetDirectoryName(shared)!, $"queue-{index}.bin");
            await File.WriteAllBytesAsync(source, RandomNumberGenerator.GetBytes(2 * LanFileService.TransferChunkSize + 17)); sources.Add(source);
        }
        var queuedBeforeInvalid = ((IEnumerable)typeof(LanFileShareWindow).GetField("_transferItems", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!).Cast<object>().Count();
        window.QueueUpload(sources[0], "C:/outside.bin", true);
        DeviceConnectionsChecks.Require(((IEnumerable)typeof(LanFileShareWindow).GetField("_transferItems", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!).Cast<object>().Count() == queuedBeforeInvalid,
            "client rejects an absolute remote target while allowing local source files from any directory");
        foreach (var source in sources) window.QueueUpload(source, "sub/" + Path.GetFileName(source), true);
        var tasks = ((IEnumerable)typeof(LanFileShareWindow).GetField("_transferItems", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!).Cast<object>().ToArray();
        DeviceConnectionsChecks.Require(tasks.Count(t => Value<string>(t, "Status") == "上传中") == 3 && Value<string>(tasks[3], "Status") == "等待中", "upload queue caps active files at three");
        ActionTask(window, tasks[0]); await Work(tasks[0]);
        DeviceConnectionsChecks.Require(Value<string>(tasks[0], "Status") == "已暂停", "pause awaits in-flight work and retains a resumable queue item");
        ((TextBlock)window.FindName("ErrorText")).Text = "";
        address.Text = "http://127.0.0.1:9100"; code.Password = "012345ABCDEF";
        ActionTask(window, tasks[0]);
        Click(window, "TransferButton");
        await CaptureAsync(window, "files-transfer-panel-default", 820, 620);
        await CaptureAsync(window, "files-transfer-panel-minimum", 700, 500);
        await Task.WhenAll(tasks.Select(Work));
        foreach (var source in sources)
            DeviceConnectionsChecks.Require((await File.ReadAllBytesAsync(source)).SequenceEqual(await File.ReadAllBytesAsync(Path.Combine(shared, "sub", Path.GetFileName(source)))), "queued transfers retain their original target when the displayed address changes");
        DeviceConnectionsChecks.Require(tasks.All(t => Value<string>(t, "Status") == "已完成"), "paused upload resumes and all queued files complete");
        Click(window, "TransferButton");
        ((TextBlock)window.FindName("ErrorText")).Text = "";
        address.Text = endpoint; code.Password = accessCode;
        code.Password = "invalid"; window.QueueUpload(sources[0], "retry-queue.bin", true);
        var retry = ((IEnumerable)typeof(LanFileShareWindow).GetField("_transferItems", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!).Cast<object>().Last();
        await Work(retry); DeviceConnectionsChecks.Require(Value<string>(retry, "Status") == "失败", "authentication failure remains visible in the transfer panel");
        code.Password = accessCode; ActionTask(window, retry); await Work(retry);
        DeviceConnectionsChecks.Require(Value<string>(retry, "Status") == "已完成", "failed transfer can retry with corrected credentials");
        await CloseChoiceAsync(window, "KeepButton", capture: true);
        DeviceConnectionsChecks.Require(window.IsBackgroundService && !window.IsVisible && window.HasActiveWork, "closing with background retention hides the window without stopping its service");
        await using var client = new LanFileService();
        DeviceConnectionsChecks.Require((await client.ListRemoteAsync(endpoint, accessCode, "sub/")).Count >= 4, "hidden file service remains reachable");
        typeof(NetworkToolsWorkspace).GetMethod("OpenTool_Click", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(tools, [new Button { Tag = "LanFiles" }, new RoutedEventArgs()]);
        DeviceConnectionsChecks.Require(window.IsVisible && !window.IsBackgroundService && window.Owner.OwnedWindows.OfType<LanFileShareWindow>().Single() == window, "opening the tool restores the same retained service instance");
        Console.WriteLine("PASS root navigation, parallel queue, pause/resume, target snapshots and background restore");
    }
    private static async Task CheckIncomingConfirmUiAsync(LanFileShareWindow window, string shared)
    {
        var service = (LanFileService)typeof(LanFileShareWindow).GetField("_service", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        await using var sender = new LanFileService();
        var endpoint = $"http://127.0.0.1:{service.Port}";
        var prepare = sender.PreparePeerSendAsync(endpoint, new LanPeerPrepareRequest(
            "SENDER01", "测试发送端", "Windows", 39210, "files", null,
            [new LanPeerFileOffer("f1", "folder/demo.txt", "demo.txt", 128)], null, null));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (((FrameworkElement)window.FindName("IncomingOfferPanel")).Visibility != Visibility.Visible)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Incoming confirm prompt did not appear");
            await Task.Delay(30);
        }
        await CaptureAsync(window, "files-incoming-confirm", 740, 540);
        Click(window, "IncomingDeclineButton");
        var resp = await prepare;
        DeviceConnectionsChecks.Require(!resp.Accepted, "declining incoming prompt rejects transfer cleanly");

        // Share invite flow: remote offers shared root, receiver accepts & browses directly without typing access code.
        await sender.StartServerAsync(shared, "远端共享端");
        var inviteTask = sender.PreparePeerSendAsync(endpoint, new LanPeerPrepareRequest(
            "SENDER01", "测试发送端", "Windows", sender.Port, "share-invite", null, null, null,
            new LanPeerShareInvite("远端共享端", [$"http://127.0.0.1:{sender.Port}"], sender.AccessCode)));
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (((FrameworkElement)window.FindName("IncomingOfferPanel")).Visibility != Visibility.Visible)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Incoming share-invite prompt did not appear");
            await Task.Delay(30);
        }
        Click(window, "IncomingAcceptButton");
        var inviteResp = await inviteTask;
        await Operation(window);
        var entriesGrid = (DataGrid)window.FindName("Entries");
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (entriesGrid.Items.Count == 0)
        {
            if (DateTime.UtcNow > deadline) break;
            await Task.Delay(30);
        }
        DeviceConnectionsChecks.Require(inviteResp.Accepted
            && ((Grid)window.FindName("BrowseView")).IsVisible
            && ((TabControl)window.FindName("Modes")).SelectedIndex == 1
            && entriesGrid.Items.Count > 0,
            "accepting a share-directory invite switches to Shared Browse and lists entries without copying access codes");
        Click(window, "NavBrowseButton");
        ((TabControl)window.FindName("Modes")).SelectedIndex = 0;
    }

    private static Task Browse(LanFileShareWindow window, string folder) => (Task)typeof(LanFileShareWindow).GetMethod("BrowseAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [folder])!;
    private static T Value<T>(object target, string name) => (T)target.GetType().GetProperty(name)!.GetValue(target)!;
    private static Task Work(object task) => (Task)task.GetType().GetField("Work", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(task)!;
    private static void ActionTask(LanFileShareWindow window, object task) => typeof(LanFileShareWindow).GetMethod("TransferAction_Click", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [new Button { Tag = task }, new RoutedEventArgs()]);
    private static async Task CloseChoiceAsync(LanFileShareWindow window, string button, bool capture = false)
    {
        var completed = new TaskCompletionSource(); var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        timer.Tick += async (_, _) =>
        {
            var dialog = window.OwnedWindows.OfType<LanFileCloseChoiceWindow>().SingleOrDefault(); if (dialog is null) return;
            timer.Stop();
            try { if (capture) await CaptureAsync(dialog, "files-background-close-choice", 520, 230); Click(dialog, button); completed.SetResult(); }
            catch (Exception ex) { dialog.Close(); completed.SetException(ex); }
        };
        timer.Start(); window.Close(); await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (button == "StopButton") { await window.ShutdownAsync(); await Task.Delay(100); }
    }
    private static Task Operation(LanFileShareWindow window) => (Task)typeof(LanFileShareWindow).GetField("_operation", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
    private static void Click(Window window, string name) => ((Button)window.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static async Task CaptureAsync(Window window, string name, double width, double height)
    {
        window.Width = width; window.Height = height; window.UpdateLayout(); await Task.Delay(120);
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); bitmap.Render(window);
        var directory = Path.Combine(Path.GetTempPath(), "EmbedDesk-Design-QA"); Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name + ".png");
        using var output = File.Create(path); new PngBitmapEncoder { Frames = { BitmapFrame.Create(bitmap) } }.Save(output);
        Console.WriteLine("UI SCREENSHOT " + path);
    }
}
