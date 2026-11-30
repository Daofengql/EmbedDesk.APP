using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using EmbedDesk.App.ViewModels;
using EmbedDesk.Infrastructure.Connections;
using EmbedDesk.Mcp;

namespace EmbedDesk.App;

public partial class SettingsWindow : Window
{
    private static readonly Type HarnessInstallerType = Type.GetType("EmbedDesk.Harness.McpHarnessInstaller, EmbedDesk.Harness", throwOnError: true)!;
    private readonly MainWindowViewModel _model;
    private readonly McpServerCoordinator _mcp;
    internal ObservableCollection<RelayServerStatus> RelayStatuses { get; } = [];
    internal ObservableCollection<object> McpHarnesses { get; } = [];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<Task> _probes = [];
    private readonly Dictionary<string, string> _relayTokens = new(StringComparer.Ordinal);
    private string? _editingId;
    private bool _refreshing;
    internal Task ProbeTask { get; private set; } = Task.CompletedTask;

    public SettingsWindow(MainWindowViewModel model) : this(model, new McpServerCoordinator(model)) { }

    public SettingsWindow(MainWindowViewModel model, McpServerCoordinator mcp)
    {
        InitializeComponent();
        _model = model;
        _mcp = mcp;
        WindowTheme.ApplyDarkTitleBar(this);
        var p = model.Connections.Preferences;
        PreferDirect.IsChecked = p.PreferDirect;
        TimeoutSeconds.Text = p.TimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        RetrySeconds.Text = p.RetrySeconds.ToString(CultureInfo.InvariantCulture);
        ProxyMode.SelectedIndex = p.ProxyMode == "System" ? 1 : p.ProxyMode == "Custom" ? 2 : 0;
        ProxyUrl.Text = p.ProxyUrl; ProxyUser.Text = p.ProxyUser;
        ManualOnly.IsChecked = p.ManualApprovalOnly; StaticPassword.IsChecked = p.StaticPassword;
        TrustedRoot.Text = p.TrustedRootFile; CloseAction.SelectedIndex = (int)p.CloseAction;
        foreach (var profile in p.RelayServers)
        {
            var token = model.Connections.ReadRelayAdmissionToken(profile);
            _relayTokens[profile.Id] = token;
            RelayStatuses.Add(new RelayServerStatus(profile, token.Length > 0) { IsDefault = profile.Id == p.DefaultRelayServerId });
        }
        RelayServers.ItemsSource = RelayStatuses;
        RelayServers.SelectedItem = RelayStatuses.FirstOrDefault(status => status.IsDefault);
        var mcpSettings = model.McpSettings;
        McpEnabled.IsChecked = mcpSettings.Enabled;
        McpPort.Text = mcpSettings.Port.ToString(CultureInfo.InvariantCulture);
        McpSerialWrites.IsChecked = mcpSettings.AllowSerialWrites;
        McpTransportWrites.IsChecked = mcpSettings.AllowTransportWrites;
        McpDeviceControl.IsChecked = mcpSettings.AllowDeviceControl;
        McpTerminalWrites.IsChecked = mcpSettings.AllowTerminalWrites;
        McpRemoteExec.IsChecked = mcpSettings.AllowRemoteExec;
        McpRemoteFiles.IsChecked = mcpSettings.AllowRemoteFiles;
        McpRemoteFileWrites.IsChecked = mcpSettings.AllowRemoteFileWrites;
        McpActiveProbes.IsChecked = mcpSettings.AllowActiveProbes;
        McpIperf3.IsChecked = mcpSettings.AllowIperf3;
        McpNetworkDiscovery.IsChecked = mcpSettings.AllowNetworkDiscovery;
        McpSystemInfo.IsChecked = mcpSettings.AllowSystemInfo;
        McpS3.IsChecked = mcpSettings.AllowS3;
        McpDownloads.IsChecked = mcpSettings.AllowDownloads;
        McpLanFiles.IsChecked = mcpSettings.AllowLanFiles;
        McpPidTools.IsChecked = mcpSettings.AllowPidTools;
        McpCameraTools.IsChecked = mcpSettings.AllowCameraTools;
        McpAppManagement.IsChecked = mcpSettings.AllowAppManagement;
        McpRecordingTools.IsChecked = mcpSettings.AllowRecordingTools;
        McpDesktopScreenshots.IsChecked = mcpSettings.AllowDesktopScreenshots;
        McpDesktopInput.IsChecked = mcpSettings.AllowDesktopInput;
        McpHighRisk.IsChecked = mcpSettings.AllowHighRiskOperations;
        UpdateMcpStatus();
        McpHarnessTargetBox.ItemsSource = McpHarnesses;
        RefreshMcpHarnesses();
        Loaded += (_, _) => ProbeTask = RefreshRelayStatusesAsync();
        Closing += (_, _) => _lifetime.Cancel();
        Closed += async (_, _) => { _relayTokens.Clear(); RelayTokenInput.Clear(); await Task.WhenAll(_probes); _lifetime.Dispose(); };
    }

    private DeviceNodeOptions ProbeOptions(string url)
    {
        var p = _model.Connections.Preferences;
        return new DeviceNodeOptions
        {
            ServerUrl = url, ProxyMode = p.ProxyMode, ProxyUrl = p.ProxyUrl,
            ProxyUser = p.ProxyUser, ProxyPassword = _model.Connections.ReadSecret("proxy"), TrustedRootFile = p.TrustedRootFile
        };
    }

    private Task QueueProbe(RelayServerStatus status)
    {
        _probes.RemoveAll(task => task.IsCompleted);
        var task = ProbeRelayAsync(status); _probes.Add(task); return task;
    }

    private async Task RefreshRelayStatusesAsync()
    {
        if (_refreshing || _lifetime.IsCancellationRequested) return;
        _refreshing = true; RefreshRelaysButton.IsEnabled = false;
        try { await Task.WhenAll(RelayStatuses.Select(QueueProbe).ToArray()); }
        finally { _refreshing = false; RefreshRelaysButton.IsEnabled = true; }
    }

    private async Task ProbeRelayAsync(RelayServerStatus status)
    {
        status.State = "测速中…"; status.LatencyText = "—"; status.Error = string.Empty; status.IsAvailable = false;
        try
        {
            var result = await RelayHealthProbe.CheckAsync(ProbeOptions(status.Profile.Url), _lifetime.Token);
            if (_lifetime.IsCancellationRequested) return;
            status.IsAvailable = result.Available;
            status.LatencyText = result.Available ? result.Milliseconds.ToString(CultureInfo.InvariantCulture) + " ms" : "—";
            status.State = result.Available ? "在线" : "不可用"; status.Error = result.Error;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is Win32Exception or ArgumentException or IOException or InvalidOperationException)
        { status.State = "不可用"; status.Error = ex.Message; }
    }

    private void RefreshRelays_Click(object sender, RoutedEventArgs e) => ProbeTask = RefreshRelayStatusesAsync();
    private void AddRelay_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var name = RelayNameInput.Text.Trim();
            if (name.Length is < 1 or > 64 || name.Any(char.IsControl)) throw new ArgumentException("服务器名称长度应为 1–64 个字符。");
            if (!RelayServerProfile.TryNormalizeUrl(RelayUrlInput.Text, out var url))
                throw new ArgumentException("中继地址须为 HTTP 或 HTTPS URL，不能包含账号、查询参数或片段。");
            var token = RelayTokenInput.Password;
            if (!RelayConnectionInfo.IsValidToken(token)) throw new ArgumentException("准入 Token 最多 2048 个 ASCII 字符，不能包含空格或控制字符。");
            if (RelayStatuses.Any(status => status.Profile.Id != _editingId && string.Equals(status.Profile.Url, url, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("该中继地址已经存在。");
            if (_editingId is null && RelayStatuses.Count >= 64) throw new ArgumentException("最多保存 64 个中继服务器。");
            var existing = RelayStatuses.FirstOrDefault(status => status.Profile.Id == _editingId);
            var profile = new RelayServerProfile { Id = existing?.Profile.Id ?? Guid.NewGuid().ToString("N"), Name = name, Url = url };
            var next = new RelayServerStatus(profile, token.Length > 0) { IsDefault = existing?.IsDefault ?? RelayStatuses.Count == 0 };
            _relayTokens[profile.Id] = token;
            if (existing is not null) RelayStatuses[RelayStatuses.IndexOf(existing)] = next; else RelayStatuses.Add(next);
            RelayServers.SelectedItem = next; ResetEditor(); ErrorText.Text = string.Empty;
            ProbeTask = QueueProbe(next);
        }
        catch (ArgumentException ex) { ErrorText.Text = ex.Message; }
    }

    private void EditRelay_Click(object sender, RoutedEventArgs e)
    {
        if (RelayServers.SelectedItem is not RelayServerStatus { CanDelete: true } status) return;
        if (HasEditorInput) { ErrorText.Text = "请先添加、更新或重置上方编辑内容。"; return; }
        _editingId = status.Profile.Id; RelayNameInput.Text = status.Profile.Name; RelayUrlInput.Text = status.Profile.Url;
        RelayTokenInput.Password = _relayTokens[status.Profile.Id];
        AddRelayButton.Content = "更新"; RelayNameInput.Focus();
        RelayHint.Text = "正在编辑所选中继；清空 Token 后点击“更新”可移除准入凭据。";
    }

    private bool HasEditorInput => _editingId is not null || RelayNameInput.Text.Length > 0 || RelayUrlInput.Text.Length > 0 || RelayTokenInput.Password.Length > 0;
    private void ResetEditor()
    {
        _editingId = null; RelayNameInput.Clear(); RelayUrlInput.Clear(); RelayTokenInput.Clear(); AddRelayButton.Content = "添加";
        RelayHint.Text = "连接代码包含准入 Token，请仅交给获准接入的人。测速只检查 HTTP 响应与延迟。";
    }
    private void ResetRelay_Click(object sender, RoutedEventArgs e) { ResetEditor(); ErrorText.Text = string.Empty; }

    internal void ImportRelayCode(string code)
    {
        if (HasEditorInput) throw new ArgumentException("请先添加、更新或重置上方编辑内容，再导入连接代码。");
        var info = RelayConnectionInfo.Parse(code);
        var existing = RelayStatuses.FirstOrDefault(status => string.Equals(status.Profile.Url, info.Url, StringComparison.OrdinalIgnoreCase));
        if (existing is { CanDelete: false }) throw new ArgumentException("不能通过连接代码覆盖内置中继。");
        if (existing is null && RelayStatuses.Count >= 64) throw new ArgumentException("最多保存 64 个中继服务器。");
        _editingId = existing?.Profile.Id;
        RelayNameInput.Text = info.Name; RelayUrlInput.Text = info.Url; RelayTokenInput.Password = info.AdmissionToken;
        AddRelayButton.Content = existing is null ? "添加" : "更新";
        if (existing is not null) RelayServers.SelectedItem = existing;
        RelayHint.Text = existing is null ? "已读取连接代码，请核对名称和地址后点击“添加”，最后保存设置。"
            : "该地址已存在；请核对后点击“更新”替换其名称和 Token，最后保存设置。";
        ErrorText.Text = string.Empty; RelayNameInput.Focus();
    }
    private void ImportRelay_Click(object sender, RoutedEventArgs e)
    {
        try { ImportRelayCode(Clipboard.GetText()); }
        catch (COMException) { ErrorText.Text = "剪贴板正被占用，请重试。"; }
        catch (Exception ex) when (ex is FormatException or ArgumentException) { ErrorText.Text = ex.Message; }
    }
    internal string ExportRelayCode(RelayServerStatus status)
        => RelayConnectionInfo.Encode(status.Profile.Name, status.Profile.Url, _relayTokens[status.Profile.Id]);
    private void CopyRelay_Click(object sender, RoutedEventArgs e)
    {
        if (HasEditorInput) { ErrorText.Text = "请先添加、更新或重置上方编辑内容，再复制连接代码。"; return; }
        if (RelayServers.SelectedItem is not RelayServerStatus status) { ErrorText.Text = "请先选择要复制的中继。"; return; }
        try
        {
            Clipboard.SetText(ExportRelayCode(status)); ErrorText.Text = string.Empty;
            RelayHint.Text = "已复制所选中继的连接代码（含准入 Token），请仅交给获准接入的人。";
        }
        catch (COMException) { ErrorText.Text = "剪贴板正被占用，请重试。"; }
        catch (FormatException ex) { ErrorText.Text = ex.Message; }
    }

    private void SetDefaultRelay_Click(object sender, RoutedEventArgs e)
    {
        if (RelayServers.SelectedItem is not RelayServerStatus selected) return;
        foreach (var status in RelayStatuses) status.IsDefault = status == selected;
    }

    private void DeleteRelay_Click(object sender, RoutedEventArgs e)
    {
        if (RelayServers.SelectedItem is not RelayServerStatus { CanDelete: true } status) return;
        if (new ConfirmationWindow("删除中继服务器", $"删除“{status.Profile.Name}”？当前连接会继续保持。", "删除") { Owner = this }.ShowDialog() != true) return;
        RelayStatuses.Remove(status);
        _relayTokens.Remove(status.Profile.Id);
        if (status.IsDefault && RelayStatuses.Count > 0) RelayStatuses[0].IsDefault = true;
        if (_editingId == status.Profile.Id) ResetEditor();
        RelayServers.SelectedItem = RelayStatuses.FirstOrDefault(item => item.IsDefault);
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (HasEditorInput)
                throw new ArgumentException("请先点击“添加”或“更新”保存上方服务器条目。");
            if (!int.TryParse(TimeoutSeconds.Text, out var timeout) || timeout is < 2 or > 120
                || !int.TryParse(RetrySeconds.Text, out var retry) || retry is < 1 or > 300)
                throw new ArgumentException("超时范围 2–120 秒，首次重连等待范围 1–300 秒。");
            if (ProxyMode.SelectedIndex == 2 && (!Uri.TryCreate(ProxyUrl.Text.Trim(), UriKind.Absolute, out var proxy)
                || proxy.UserInfo.Length > 0 || proxy.Scheme is not ("http" or "https" or "socks5")))
                throw new ArgumentException("请输入有效的代理 URL，口令请单独填写。");
            if (StaticPassword.IsChecked == true && ManualOnly.IsChecked != true
                && (ConnectionPassword.Password.Length > 0 ? ConnectionPassword.Password : _model.Connections.ReadSecret("password")).Length < 8)
                throw new ArgumentException("静态连接密码至少 8 个字符。");
            if (ConnectionPassword.Password.Length > 128) throw new ArgumentException("连接密码不能超过 128 个字符。");
            if (TrustedRoot.Text.Trim().Length > 0)
            { using var cert = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(File.ReadAllText(TrustedRoot.Text.Trim())); }
            var defaultStatus = RelayStatuses.FirstOrDefault(status => status.IsDefault) ?? RelayStatuses.FirstOrDefault();
            _model.Connections.SaveConnectionPreferences(new ConnectionPreferences
            {
                ServerUrl = defaultStatus?.Profile.Url ?? string.Empty,
                RelayServers = RelayStatuses.Select(status => status.Profile).ToList(),
                DefaultRelayServerId = defaultStatus?.Profile.Id ?? string.Empty,
                RelayTokensMigrated = true,
                PreferDirect = PreferDirect.IsChecked == true, TimeoutSeconds = timeout, RetrySeconds = retry,
                ProxyMode = ProxyMode.SelectedIndex == 1 ? "System" : ProxyMode.SelectedIndex == 2 ? "Custom" : "Direct",
                ProxyUrl = ProxyUrl.Text.Trim(), ProxyUser = ProxyUser.Text.Trim(),
                StaticPassword = StaticPassword.IsChecked == true, ManualApprovalOnly = ManualOnly.IsChecked == true,
                TrustedRootFile = TrustedRoot.Text.Trim(), CloseAction = (MainWindowCloseAction)Math.Clamp(CloseAction.SelectedIndex, 0, 2)
            }, _relayTokens, ConnectionPassword.Password.Length > 0 ? ConnectionPassword.Password : null,
                ClearProxy.IsChecked == true ? string.Empty : ProxyPassword.Password.Length > 0 ? ProxyPassword.Password : null);
            var mcpSettings = ReadMcpSettings();
            _model.AppSettings.Update(document => document.Mcp = mcpSettings);
            _model.AppSettings.SaveNow();
            await _mcp.ApplySettingsAsync(mcpSettings);
            UpdateMcpStatus();
            CloseSaved();
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or System.Security.Cryptography.CryptographicException or System.Net.Sockets.SocketException)
        { ErrorText.Text = ex.Message; }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void CloseSaved()
    {
        if (System.Windows.Interop.ComponentDispatcher.IsThreadModal)
        {
            try { DialogResult = true; return; }
            catch (InvalidOperationException) { }
        }
        Close();
    }
    private void RefreshMcpHarnesses()
    {
        var selectedId = McpHarnessTargetBox.SelectedItem is { } selected ? HarnessProperty(selected, "Id") as string : null;
        McpHarnesses.Clear();
        foreach (var target in DiscoverHarnesses()) McpHarnesses.Add(target);
        McpHarnessTargetBox.SelectedItem = McpHarnesses.FirstOrDefault(target => HarnessProperty(target, "Id") as string == selectedId)
            ?? McpHarnesses.FirstOrDefault();
        UpdateMcpHarnessButtons();
    }

    private void RefreshMcpHarnesses_Click(object sender, RoutedEventArgs e) => RefreshMcpHarnesses();

    private void McpHarnessTarget_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        UpdateMcpHarnessButtons();

    private void UpdateMcpHarnessButtons()
    {
        var target = McpHarnessTargetBox.SelectedItem;
        var configured = target is not null && HarnessProperty(target, "Configured") is true;
        var supportsSkill = target is not null && HarnessProperty(target, "SupportsSkill") is true;
        var skillConfigured = target is not null && HarnessProperty(target, "SkillConfigured") is true;
        var skillPath = target is not null ? HarnessProperty(target, "SkillPath") as string : null;
        InstallMcpHarnessButton.IsEnabled = target is not null;
        RemoveMcpHarnessButton.IsEnabled = configured || skillConfigured;
        InstallMcpSkillBox.IsEnabled = supportsSkill;
        InstallMcpSkillBox.IsChecked = supportsSkill && (!configured || skillConfigured);
        InstallMcpSkillBox.ToolTip = supportsSkill
            ? $"引导 Skill 路径：{skillPath}"
            : "该客户端当前未提供统一用户级 SKILL.md 路径，仅安装 MCP 配置。";
        McpHarnessHint.Text = target is null
            ? "未检测到 Codex CLI、Claude Code、DSH、OpenCode、OMP 或 Antigravity。安装并启动一次对应客户端后重新检测。"
            : supportsSkill
                ? $"配置文件：{HarnessProperty(target, "ConfigPath")}\n引导 Skill：{skillPath}（{(skillConfigured ? "已安装" : "未安装")}）。安装或移除后请重启客户端。"
                : "安装 / 更新会写入该客户端的用户级配置，安装后请重启客户端。配置可能包含访问令牌，请勿同步到公开仓库。";
    }

    private void InstallMcpHarness_Click(object sender, RoutedEventArgs e)
    {
        var target = McpHarnessTargetBox.SelectedItem;
        if (target is null) return;
        if (!int.TryParse(McpPort.Text, out var port) || port is < 1024 or > 65535)
        {
            ErrorText.Text = "MCP 端口应为 1024–65535。";
            return;
        }
        var name = HarnessProperty(target, "Name") as string ?? "MCP 客户端";
        var path = HarnessProperty(target, "ConfigPath") as string ?? "用户级配置";
        var installSkill = InstallMcpSkillBox.IsEnabled && InstallMcpSkillBox.IsChecked == true;
        var removeStaleSkill = InstallMcpSkillBox.IsEnabled && InstallMcpSkillBox.IsChecked != true
            && HarnessProperty(target, "SkillConfigured") is true;
        var skillPath = HarnessProperty(target, "SkillPath") as string;
        var detail = $"将安装或更新「{name}」的 MCP 配置：\n{path}";
        if (installSkill && !string.IsNullOrWhiteSpace(skillPath))
            detail += $"\n\n并同时写入配套引导 Skill：\n{skillPath}";
        else if (removeStaleSkill && !string.IsNullOrWhiteSpace(skillPath))
            detail += $"\n\n并移除现有引导 Skill：\n{skillPath}";
        if (new ConfirmationWindow("安装 MCP 配置", detail + "\n\n是否继续？", "安装 / 更新") { Owner = this }.ShowDialog() != true) return;
        try
        {
            var updated = InvokeHarness("Install", target, $"http://127.0.0.1:{port}/mcp", _mcp.GetOrCreateToken()) ?? target;
            if (installSkill) InvokeHarness("InstallSkill", updated);
            else if (removeStaleSkill) InvokeHarness("RemoveSkill", updated);
            RefreshMcpHarnesses();
            McpHarnessHint.Text = installSkill
                ? "已安装 MCP 配置与配套引导 Skill。请重启对应 AI 工具使其生效。"
                : "安装完成。请重启对应 AI 工具，使 MCP 配置生效。";
            ErrorText.Text = string.Empty;
        }
        catch (Exception ex) when (UnwrapHarnessException(ex) is ArgumentException or IOException or UnauthorizedAccessException
            or InvalidOperationException or System.Text.Json.JsonException)
        {
            ErrorText.Text = "安装 MCP 配置失败：" + UnwrapHarnessException(ex).Message;
        }
    }

    private void RemoveMcpHarness_Click(object sender, RoutedEventArgs e)
    {
        var target = McpHarnessTargetBox.SelectedItem;
        if (target is null) return;
        var name = HarnessProperty(target, "Name") as string ?? "MCP 客户端";
        var path = HarnessProperty(target, "ConfigPath") as string ?? "用户级配置";
        var skillConfigured = HarnessProperty(target, "SkillConfigured") is true;
        var skillPath = HarnessProperty(target, "SkillPath") as string;
        var detail = $"将从「{name}」移除 EmbedDesk MCP 配置：\n{path}";
        if (skillConfigured && !string.IsNullOrWhiteSpace(skillPath))
            detail += $"\n\n并同步移除配套引导 Skill：\n{skillPath}";
        if (new ConfirmationWindow("移除 MCP 配置", detail + "\n\n是否继续？", "移除") { Owner = this }.ShowDialog() != true) return;
        try
        {
            var updated = InvokeHarness("Remove", target) ?? target;
            if (HarnessProperty(target, "SupportsSkill") is true) InvokeHarness("RemoveSkill", updated);
            RefreshMcpHarnesses();
            McpHarnessHint.Text = "已移除。请重启对应 AI 工具，使配置变更生效。";
            ErrorText.Text = string.Empty;
        }
        catch (Exception ex) when (UnwrapHarnessException(ex) is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.Text.Json.JsonException)
        {
            ErrorText.Text = "移除 MCP 配置失败：" + UnwrapHarnessException(ex).Message;
        }
    }

    private static IReadOnlyList<object> DiscoverHarnesses()
    {
        var method = HarnessInstallerType.GetMethod("Discover", BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException("MCP harness discovery is unavailable.");
        return ((IEnumerable)(method.Invoke(null, null)
            ?? throw new InvalidOperationException("MCP harness discovery returned no result."))).Cast<object>().ToArray();
    }

    private static object? InvokeHarness(string methodName, params object?[] arguments)
    {
        var method = HarnessInstallerType.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException($"MCP harness method {methodName} is unavailable.");
        return method.Invoke(null, arguments);
    }

    private static object? HarnessProperty(object target, string propertyName) =>
        target.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance)?.GetValue(target);

    private static Exception UnwrapHarnessException(Exception exception) =>
        exception is TargetInvocationException { InnerException: { } inner } ? inner : exception;
    private McpServerSettings ReadMcpSettings()
    {
        if (!int.TryParse(McpPort.Text, out var port) || port is < 1024 or > 65535)
            throw new ArgumentException("MCP 端口应为 1024–65535。");
        return new McpServerSettings
        {
            Enabled = McpEnabled.IsChecked == true, Port = port,
            AllowSerialWrites = McpSerialWrites.IsChecked == true,
            AllowTransportWrites = McpTransportWrites.IsChecked == true,
            AllowDeviceControl = McpDeviceControl.IsChecked == true,
            AllowTerminalWrites = McpTerminalWrites.IsChecked == true,
            AllowRemoteExec = McpRemoteExec.IsChecked == true,
            AllowRemoteFiles = McpRemoteFiles.IsChecked == true,
            AllowRemoteFileWrites = McpRemoteFileWrites.IsChecked == true,
            AllowActiveProbes = McpActiveProbes.IsChecked == true,
            AllowIperf3 = McpIperf3.IsChecked == true,
            AllowNetworkDiscovery = McpNetworkDiscovery.IsChecked == true,
            AllowSystemInfo = McpSystemInfo.IsChecked == true,
            AllowS3 = McpS3.IsChecked == true,
            AllowDownloads = McpDownloads.IsChecked == true,
            AllowLanFiles = McpLanFiles.IsChecked == true,
            AllowPidTools = McpPidTools.IsChecked == true,
            AllowCameraTools = McpCameraTools.IsChecked == true,
            AllowAppManagement = McpAppManagement.IsChecked == true,
            AllowRecordingTools = McpRecordingTools.IsChecked == true,
            AllowDesktopScreenshots = McpDesktopScreenshots.IsChecked == true,
            AllowDesktopInput = McpDesktopInput.IsChecked == true,
            AllowHighRiskOperations = McpHighRisk.IsChecked == true
        };
    }
    private void McpSelectAllCapabilities_Click(object sender, RoutedEventArgs e) => SetMcpCapabilities(true);

    private void McpSelectNoneCapabilities_Click(object sender, RoutedEventArgs e) => SetMcpCapabilities(false);

    private void SetMcpCapabilities(bool enabled)
    {
        McpSerialWrites.IsChecked = enabled;
        McpTransportWrites.IsChecked = enabled;
        McpDeviceControl.IsChecked = enabled;
        McpTerminalWrites.IsChecked = enabled;
        McpRemoteExec.IsChecked = enabled;
        McpRemoteFiles.IsChecked = enabled;
        McpRemoteFileWrites.IsChecked = enabled;
        McpIperf3.IsChecked = enabled;
        McpNetworkDiscovery.IsChecked = enabled;
        McpSystemInfo.IsChecked = enabled;
        McpS3.IsChecked = enabled;
        McpDownloads.IsChecked = enabled;
        McpLanFiles.IsChecked = enabled;
        McpPidTools.IsChecked = enabled;
        McpCameraTools.IsChecked = enabled;
        McpAppManagement.IsChecked = enabled;
        McpRecordingTools.IsChecked = enabled;
        McpDesktopScreenshots.IsChecked = enabled;
        McpDesktopInput.IsChecked = enabled;
        McpActiveProbes.IsChecked = enabled;
        McpHint.Text = enabled
            ? "已选择普通能力；高权限模式仍由下方独立开关控制。"
            : "已关闭普通能力；高权限模式保持原状态。";
    }

    private void McpHighRisk_Click(object sender, RoutedEventArgs e)
    {
        if (McpHighRisk.IsChecked != true) return;
        var approved = new ConfirmationWindow("启用 MCP 高权限模式",
            "高权限模式会让 AI 通过本机 MCP 直接执行通常需要人工确认的操作，包括强制释放外部串口占用、修改设备映射和 Hosts、删除或重命名远程文件，以及写入或格式化可移动磁盘。\n\n这些操作可能中断程序、改变网络解析、删除数据或覆盖磁盘。请只在你明确知道当前 Agent 和调试目标时继续。",
            "确认启用") { Owner = this }.ShowDialog() == true;
        if (!approved)
        {
            McpHighRisk.IsChecked = false;
            McpHint.Text = "已取消高权限模式，普通能力开关未改变。";
        }
        else McpHint.Text = "高权限模式已勾选；保存或立即应用后，危险工具会出现在 tools/list 并由执行端单独校验。";
    }
    private void UpdateMcpStatus()
    {
        if (_mcp.IsRunning && !string.IsNullOrWhiteSpace(_mcp.Endpoint))
            McpStatus.Text = $"运行中：{_mcp.Endpoint}";
        else if (!string.IsNullOrWhiteSpace(_mcp.LastError))
            McpStatus.Text = $"未运行：{_mcp.LastError}";
        else
            McpStatus.Text = "未运行。启用后仅在本机回环地址监听。";
    }
    private async void ApplyMcp_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = ReadMcpSettings();
            _model.AppSettings.Update(document => document.Mcp = settings);
            await _mcp.ApplySettingsAsync(settings);
            UpdateMcpStatus();
            ErrorText.Text = string.Empty;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or System.Net.Sockets.SocketException)
        { ErrorText.Text = ex.Message; }
    }
    private void CopyMcpConfiguration_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var port = int.TryParse(McpPort.Text, out var parsed) ? parsed : _model.McpSettings.Port;
            Clipboard.SetText(_mcp.CreateClientConfiguration(port));
            McpHint.Text = "已复制 MCP 客户端配置。配置包含访问令牌，请勿粘贴到公开位置。";
            ErrorText.Text = string.Empty;
        }
        catch (Exception ex) when (ex is ArgumentException or Win32Exception or InvalidOperationException or System.Runtime.InteropServices.COMException)
        { ErrorText.Text = ex.Message; }
    }
    private async void ResetMcpToken_Click(object sender, RoutedEventArgs e)
    {
        if (new ConfirmationWindow("重置 MCP 令牌", "重置后现有 AI 客户端将立即失去访问权限，是否继续？", "重置令牌") { Owner = this }.ShowDialog() != true) return;
        try
        {
            _mcp.ResetToken();
            await _mcp.ApplySettingsAsync(ReadMcpSettings());
            UpdateMcpStatus();
            McpHint.Text = "令牌已重置。请重新复制客户端配置，并重新安装已接入的 AI 工具配置。";
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or System.Net.Sockets.SocketException)
        { ErrorText.Text = ex.Message; }
    }

}
