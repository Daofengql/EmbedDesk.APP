using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using EmbedDesk.Infrastructure.Networking;
using Microsoft.Win32;

namespace EmbedDesk.App.Controls;

public partial class HttpServerView : UserControl, IAsyncDisposable
{
    private static readonly Brush RunningBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#4CC9B0"));
    private static readonly Brush ErrorBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#E36D78"));
    private static readonly Brush StoppedBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9AA5AF"));
    private static readonly JsonSerializerOptions PrettyJsonOptions = new() { WriteIndented = true };

    private readonly HttpMockServer _server = new();
    private readonly ObservableCollection<EditableRuleItem> _rules = [];
    private readonly ObservableCollection<RequestRowItem> _requestRows = [];
    private readonly DispatcherTimer _uiRefreshTimer;
    private readonly DispatcherTimer _saveDebounceTimer;

    private bool _initialized;
    private bool _loadingUi = true;
    private bool _dirtyRequests;
    private bool _dirtyStatus;
    private string _lastError = string.Empty;
    private Guid? _displayedRequestId;
    private bool _lastDisplayedPending;
    private int _lastDisplayedStatus;
    private Guid? _activeManualRequestId;
    private Task? _shutdown;

    public HttpServerView()
        : this(null, string.Empty)
    {
    }

    internal HttpServerView(HttpServerToolPreferences? preferences, string pfxPassword = "")
    {
        InitializeComponent();

        DispatcherTimer? saveDebounceTimer = null;
        saveDebounceTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(350), DispatcherPriority.Background, (_, _) =>
        {
            saveDebounceTimer?.Stop();
            SaveCurrentPreferences();
        }, Dispatcher);
        _saveDebounceTimer = saveDebounceTimer;

        _loadingUi = true;
        PopulateListenAddresses();
        ApplyPreferencesToUi(preferences ?? BuildDefaultPreferences(), pfxPassword);
        _loadingUi = false;
        _initialized = true;

        ListenAddressBox.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(EndpointField_TextChanged));
        PfxPasswordBox.PasswordChanged += LiveConfig_Changed;

        RuleListGrid.ItemsSource = _rules;
        RequestListGrid.ItemsSource = _requestRows;
        UpdateEmptyRulesState();
        if (_rules.Count > 0) RuleListGrid.SelectedIndex = 0;

        _server.StatusChanged += OnServerStatusChanged;
        _server.RequestRecorded += OnServerRequestChanged;
        _server.RequestUpdated += OnServerRequestChanged;
        IsVisibleChanged += OnViewIsVisibleChanged;

        _uiRefreshTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(150), DispatcherPriority.Background, (_, _) =>
        {
            if (!IsVisible) return;
            if (_dirtyStatus) { _dirtyStatus = false; RefreshStatus(); }
            if (_dirtyRequests && PauseRefreshBox.IsChecked != true) { _dirtyRequests = false; RefreshRequests(); }
        }, Dispatcher);
        _uiRefreshTimer.Start();

        _server.UpdateOptions(BuildServerOptions());
        RefreshStatus();
        RefreshRequests();
    }

    public bool HasActiveWork => _server.IsListening;
    public string ConnectionStatus => _server.IsListening ? "监听中" : string.IsNullOrEmpty(_lastError) ? "未连接" : "连接失败";
    internal HttpMockServer Server => _server;

    public string EndpointSummary
    {
        get
        {
            var status = _server.SnapshotStatus();
            if (status.IsListening && !string.IsNullOrWhiteSpace(status.BoundEndpoint))
                return status.Scheme == "https" ? $"HTTPS {status.BoundEndpoint}" : status.BoundEndpoint;
            var host = ResolveListenAddress(strict: false);
            var port = ResolvePortForLabel();
            return HttpsBox.IsChecked == true ? $"HTTPS {host}:{port}" : $"{host}:{port}";
        }
    }

    public event EventHandler? ActivityChanged;
    public event EventHandler? ConfigurationChanged;

    internal static HttpServerToolPreferences BuildDefaultPreferences() => new()
    {
        ListenAddress = "0.0.0.0",
        Port = 8080,
        EnableCors = true,
        InitializedRules = true,
        Rules =
        [
            new HttpMockRouteRule
            {
                Name = "状态健康检查",
                Method = "GET",
                PathPattern = "/api/health",
                Mode = HttpMockResponseMode.Template,
                StatusCode = 200,
                ContentType = "application/json; charset=utf-8",
                ResponseBody = "{\"status\":\"ok\",\"time\":\"{{iso_time}}\",\"client\":\"{{client_ip}}\"}"
            },
            new HttpMockRouteRule
            {
                Name = "Webhook 请求回显",
                Method = "POST",
                PathPattern = "/api/webhook",
                Mode = HttpMockResponseMode.Echo,
                StatusCode = 200,
                ContentType = "application/json; charset=utf-8"
            }
        ]
    };

    internal HttpServerToolPreferences ExportPreferences()
    {
        var opts = BuildServerOptions(strict: false);
        return new HttpServerToolPreferences
        {
            ListenAddress = opts.ListenAddress,
            Port = opts.Port,
            UseHttps = opts.UseHttps,
            CertificateMode = opts.CertificateMode,
            PfxPath = opts.PfxPath,
            EnableCors = opts.EnableCors,
            InitializedRules = true,
            ManualInterceptTimeoutMs = opts.ManualInterceptTimeoutMs,
            Fallback = opts.Fallback,
            Rules = opts.Rules
        };
    }

    internal async Task StartFromDialogAsync()
    {
        if (_shutdown is not null || _server.IsListening) return;
        StartStopButton.IsEnabled = false;
        _lastError = string.Empty;
        try
        {
            var options = BuildServerOptions(strict: true);
            FlushPendingSave();
            await _server.StartAsync(options);
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            StatusDot.Fill = ErrorBrush;
            StatusText.Text = $"启动失败：{ex.Message}";
        }
        finally
        {
            StartStopButton.IsEnabled = true;
            RefreshStatus();
            RaiseActivityChanged();
        }
    }

    internal void ApplyEndpointSettings(HttpServerToolPreferences settings, string pfxPassword = "")
    {
        if (_server.IsListening) return;
        _loadingUi = true;
        try
        {
            ListenAddressBox.Text = string.IsNullOrWhiteSpace(settings.ListenAddress) ? "0.0.0.0" : settings.ListenAddress;
            PortBox.Text = settings.Port.ToString(CultureInfo.InvariantCulture);
            CorsBox.IsChecked = settings.EnableCors;
            HttpsBox.IsChecked = settings.UseHttps;
            CertModeBox.SelectedIndex = settings.CertificateMode == HttpMockCertificateMode.PfxFile ? 1 : 0;
            PfxPathBox.Text = settings.PfxPath ?? string.Empty;
            PfxPasswordBox.Password = pfxPassword ?? string.Empty;
            UpdateHttpsUiVisibility();
            _lastError = string.Empty;
        }
        finally
        {
            _loadingUi = false;
        }

        CommitLiveOptions(saveImmediately: true);
        RefreshStatus();
        RaiseActivityChanged();
    }

    public Task ShutdownAsync() => _shutdown ??= ShutdownCoreAsync();
    public ValueTask DisposeAsync() => new(ShutdownAsync());

    private void OnViewIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!_initialized || !IsVisible) return;
        if (_dirtyStatus) { _dirtyStatus = false; RefreshStatus(); }
        if (_dirtyRequests && PauseRefreshBox.IsChecked != true) { _dirtyRequests = false; RefreshRequests(); }
    }

    private void PopulateListenAddresses()
    {
        var options = NetworkListenAddressOption.GetOptions()
            .Where(o => !o.IsCustom)
            .ToArray();
        ListenAddressBox.ItemsSource = options;
    }

    private void ApplyPreferencesToUi(HttpServerToolPreferences prefs, string pfxPassword)
    {
        ListenAddressBox.Text = string.IsNullOrWhiteSpace(prefs.ListenAddress) ? "0.0.0.0" : prefs.ListenAddress;
        PortBox.Text = prefs.Port.ToString(CultureInfo.InvariantCulture);
        CorsBox.IsChecked = prefs.EnableCors;
        HttpsBox.IsChecked = prefs.UseHttps;
        CertModeBox.SelectedIndex = prefs.CertificateMode == HttpMockCertificateMode.PfxFile ? 1 : 0;
        PfxPathBox.Text = prefs.PfxPath ?? string.Empty;
        PfxPasswordBox.Password = pfxPassword ?? string.Empty;
        UpdateHttpsUiVisibility();

        var fb = prefs.Fallback ?? new HttpMockFallbackConfig();
        FallbackEchoBox.IsChecked = fb.EchoRequest;
        FallbackStatusBox.Text = fb.StatusCode.ToString(CultureInfo.InvariantCulture);
        FallbackDelayBox.Text = fb.DelayMs.ToString(CultureInfo.InvariantCulture);
        FallbackContentTypeBox.Text = fb.ContentType;
        FallbackHeadersBox.Text = fb.CustomHeaders;
        FallbackBodyBox.Text = fb.ResponseBody;

        _rules.Clear();
        var rules = !prefs.InitializedRules && prefs.Rules.Count == 0
            ? BuildDefaultPreferences().Rules
            : prefs.Rules;
        foreach (var r in rules) _rules.Add(new EditableRuleItem(r));
    }

    private void ListenAddress_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || _loadingUi || ListenAddressBox.SelectedItem is not NetworkListenAddressOption option) return;
        if (!option.IsCustom) ListenAddressBox.Text = option.Address;
        RaiseActivityChanged();
        LiveConfig_Changed(sender, e);
    }

    private void EndpointField_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_initialized || _loadingUi) return;
        RaiseActivityChanged();
        LiveConfig_Changed(sender, e);
    }

    private void HttpsBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _loadingUi) return;
        UpdateHttpsUiVisibility();
        RaiseActivityChanged();
        LiveConfig_Changed(sender, e);
    }

    private void CertModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || _loadingUi) return;
        UpdateHttpsUiVisibility();
        LiveConfig_Changed(sender, e);
    }

    private void UpdateHttpsUiVisibility()
    {
        if (CertModeBox is null || PfxPanel is null) return;
        var https = HttpsBox.IsChecked == true;
        CertModeBox.Visibility = https ? Visibility.Visible : Visibility.Collapsed;
        PfxPanel.Visibility = https && CertModeBox.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BrowsePfx_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 PFX / PKCS#12 证书文件",
            Filter = "PKCS#12 证书|*.pfx;*.p12|所有文件|*.*"
        };
        var owner = Window.GetWindow(this);
        var ok = owner is not null ? dialog.ShowDialog(owner) == true : dialog.ShowDialog() == true;
        if (!ok) return;
        PfxPathBox.Text = dialog.FileName;
        LiveConfig_Changed(sender, e);
    }

    private async void StartStop_Click(object sender, RoutedEventArgs e)
    {
        if (_shutdown is not null) return;
        StartStopButton.IsEnabled = false;
        try
        {
            if (_server.IsListening)
            {
                _lastError = string.Empty;
                await _server.StopAsync();
                FlushPendingSave();
            }
            else
            {
                _lastError = string.Empty;
                var options = BuildServerOptions(strict: true);
                FlushPendingSave();
                await _server.StartAsync(options);
            }
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            StatusDot.Fill = ErrorBrush;
            StatusText.Text = $"启动失败：{ex.Message}";
        }
        finally
        {
            StartStopButton.IsEnabled = true;
            RefreshStatus();
            RaiseActivityChanged();
        }
    }

    private void CopyUrl_Click(object sender, RoutedEventArgs e)
    {
        var url = AccessibleUrlsBox.SelectedItem as string;
        if (string.IsNullOrWhiteSpace(url)) return;
        Clipboard.SetText(url);
        StatusText.Text = $"已复制访问地址：{url}";
    }

    private void AddRule_Click(object sender, RoutedEventArgs e)
    {
        var item = new EditableRuleItem(new HttpMockRouteRule
        {
            Name = $"规则 {_rules.Count + 1}",
            Method = "GET",
            PathPattern = $"/api/endpoint-{_rules.Count + 1}",
            ResponseBody = "{\"ok\":true,\"path\":\"{{path}}\",\"time\":\"{{iso_time}}\"}"
        });
        _rules.Add(item);
        UpdateEmptyRulesState();
        RuleListGrid.SelectedItem = item;
        CommitLiveOptions(saveImmediately: true);
    }

    private void InsertPreset_Click(object sender, RoutedEventArgs e)
    {
        if (PresetMenu is null) return;
        PresetMenu.PlacementTarget = InsertPresetButton;
        PresetMenu.IsOpen = true;
    }

    private void AddPresetRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag }) return;
        var rule = tag switch
        {
            "Status" => new HttpMockRouteRule
            {
                Name = "JSON 状态查询",
                Method = "GET",
                PathPattern = "/api/status",
                Mode = HttpMockResponseMode.Template,
                StatusCode = 200,
                ResponseBody = "{\"code\":0,\"device\":\"{{query.id}}\",\"ts\":{{unix_ms}}}"
            },
            "Webhook" => new HttpMockRouteRule
            {
                Name = "Webhook 抓包回显",
                Method = "POST",
                PathPattern = "/api/webhook/*",
                Mode = HttpMockResponseMode.Echo,
                StatusCode = 200
            },
            "Ota" => new HttpMockRouteRule
            {
                Name = "OTA 固件下载",
                Method = "GET",
                PathPattern = "/ota/*",
                Mode = HttpMockResponseMode.FileOrDirectory,
                StatusCode = 200,
                ContentType = "application/octet-stream",
                FileOrDirectoryPath = string.Empty
            },
            "Fault" => new HttpMockRouteRule
            {
                Name = "慢响应与 503 故障",
                Method = "ANY",
                PathPattern = "/api/slow",
                Mode = HttpMockResponseMode.Fault,
                StatusCode = 503,
                DelayMs = 2000,
                FaultAction = HttpMockFaultAction.None,
                ResponseBody = "{\"error\":\"simulated timeout/503\"}"
            },
            "Manual" => new HttpMockRouteRule
            {
                Name = "手动拦截应答",
                Method = "ANY",
                PathPattern = "/api/intercept",
                Mode = HttpMockResponseMode.ManualIntercept,
                StatusCode = 200,
                ResponseBody = "{\"approved\":true}"
            },
            _ => new HttpMockRouteRule()
        };
        var item = new EditableRuleItem(rule);
        _rules.Add(item);
        UpdateEmptyRulesState();
        RuleListGrid.SelectedItem = item;
        CommitLiveOptions(saveImmediately: true);
    }

    private void DuplicateRule_Click(object sender, RoutedEventArgs e)
    {
        if (RuleListGrid.SelectedItem is not EditableRuleItem selected) return;
        var copy = new EditableRuleItem(selected.ToModel() with
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = selected.Name + " (副本)"
        });
        var index = _rules.IndexOf(selected) + 1;
        _rules.Insert(index, copy);
        UpdateEmptyRulesState();
        RuleListGrid.SelectedItem = copy;
        CommitLiveOptions(saveImmediately: true);
    }

    private void MoveRuleUp_Click(object sender, RoutedEventArgs e) => MoveSelectedRule(-1);
    private void MoveRuleDown_Click(object sender, RoutedEventArgs e) => MoveSelectedRule(1);

    private void MoveSelectedRule(int delta)
    {
        if (RuleListGrid.SelectedItem is not EditableRuleItem selected) return;
        var index = _rules.IndexOf(selected);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= _rules.Count) return;
        _rules.Move(index, target);
        RuleListGrid.SelectedItem = selected;
        CommitLiveOptions(saveImmediately: true);
    }

    private void DeleteRule_Click(object sender, RoutedEventArgs e)
    {
        if (RuleListGrid.SelectedItem is not EditableRuleItem selected) return;
        var index = _rules.IndexOf(selected);
        _rules.Remove(selected);
        UpdateEmptyRulesState();
        if (_rules.Count > 0)
            RuleListGrid.SelectedIndex = Math.Clamp(index, 0, _rules.Count - 1);
        else
            LoadRuleIntoEditor(null);
        CommitLiveOptions(saveImmediately: true);
    }

    private void UpdateEmptyRulesState()
    {
        if (EmptyRulesNotice is null || RuleEditorScroll is null) return;
        var empty = _rules.Count == 0;
        EmptyRulesNotice.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        RuleEditorScroll.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ImportRules_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "导入 HTTP 路由规则",
            Filter = "JSON 规则文件|*.json|所有文件|*.*"
        };
        var owner = Window.GetWindow(this);
        var ok = owner is not null ? dialog.ShowDialog(owner) == true : dialog.ShowDialog() == true;
        if (!ok) return;
        try
        {
            var json = File.ReadAllText(dialog.FileName, Encoding.UTF8);
            var imported = HttpMockServer.ImportRulesJson(json);
            _rules.Clear();
            foreach (var r in imported) _rules.Add(new EditableRuleItem(r));
            UpdateEmptyRulesState();
            if (_rules.Count > 0) RuleListGrid.SelectedIndex = 0;
            else LoadRuleIntoEditor(null);
            CommitLiveOptions(saveImmediately: true);
            StatusText.Text = $"已导入 {_rules.Count} 条路由规则";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"导入规则失败：{ex.Message}";
        }
    }

    private void ExportRules_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出 HTTP 路由规则",
            Filter = "JSON 规则文件|*.json",
            FileName = $"http-mock-rules-{DateTime.Now:yyyyMMdd}.json"
        };
        var owner = Window.GetWindow(this);
        var ok = owner is not null ? dialog.ShowDialog(owner) == true : dialog.ShowDialog() == true;
        if (!ok) return;
        try
        {
            var json = HttpMockServer.ExportRulesJson(_rules.Select(r => r.ToModel()));
            File.WriteAllText(dialog.FileName, json, Encoding.UTF8);
            StatusText.Text = $"已导出 {_rules.Count} 条路由规则";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"导出规则失败：{ex.Message}";
        }
    }

    private void RuleListGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) return;
        LoadRuleIntoEditor(RuleListGrid.SelectedItem as EditableRuleItem);
    }

    private void RuleGridCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_initialized && !_loadingUi) CommitLiveOptions(saveImmediately: true);
    }

    private void LoadRuleIntoEditor(EditableRuleItem? item)
    {
        _loadingUi = true;
        try
        {
            RuleEditorPanel.IsEnabled = item is not null;
            if (item is null)
            {
                RuleNameBox.Text = string.Empty;
                RulePathBox.Text = string.Empty;
                RuleQueryFilterBox.Text = string.Empty;
                RuleHeaderFilterBox.Text = string.Empty;
                RuleStatusBox.Text = "200";
                RuleDelayBox.Text = "0";
                RuleFilePathBox.Text = string.Empty;
                RuleHeadersBox.Text = string.Empty;
                RuleBodyBox.Text = string.Empty;
                UpdateRuleModePanels(HttpMockResponseMode.Template);
                return;
            }
            RuleNameBox.Text = item.Name;
            SelectComboText(RuleMethodBox, item.Method);
            RulePathBox.Text = item.PathPattern;
            RuleQueryFilterBox.Text = item.QueryFilter;
            RuleHeaderFilterBox.Text = item.HeaderFilter;
            SelectComboTag(RuleModeBox, item.Mode.ToString());
            RuleStatusBox.Text = item.StatusCode.ToString(CultureInfo.InvariantCulture);
            RuleDelayBox.Text = item.DelayMs.ToString(CultureInfo.InvariantCulture);
            RuleFilePathBox.Text = item.FileOrDirectoryPath;
            SelectComboTag(RuleFaultActionBox, item.FaultAction.ToString());
            RuleContentTypeBox.Text = item.ContentType;
            RuleHeadersBox.Text = item.CustomHeaders;
            RuleBodyBox.Text = item.ResponseBody;
            UpdateRuleModePanels(item.Mode);
        }
        finally
        {
            _loadingUi = false;
        }
    }

    private void RuleModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) return;
        if (RuleModeBox.SelectedItem is ComboBoxItem { Tag: string tag }
            && Enum.TryParse<HttpMockResponseMode>(tag, out var mode))
        {
            UpdateRuleModePanels(mode);
        }
        RuleEditor_Changed(sender, e);
    }

    private void UpdateRuleModePanels(HttpMockResponseMode mode)
    {
        if (RuleFilePanel is null || RuleFaultPanel is null || RulePayloadPanel is null) return;
        RuleStatusBox.IsEnabled = mode != HttpMockResponseMode.FileOrDirectory;
        RuleFilePanel.Visibility = mode == HttpMockResponseMode.FileOrDirectory ? Visibility.Visible : Visibility.Collapsed;
        RuleFaultPanel.Visibility = mode == HttpMockResponseMode.Fault ? Visibility.Visible : Visibility.Collapsed;
        RulePayloadPanel.Visibility = mode is HttpMockResponseMode.Template or HttpMockResponseMode.Fault or HttpMockResponseMode.ManualIntercept
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void RuleEditor_Changed(object sender, EventArgs e)
    {
        if (!_initialized || _loadingUi || RuleListGrid.SelectedItem is not EditableRuleItem item) return;
        var modeChanged = false;
        item.Name = RuleNameBox.Text.Trim();
        var method = (RuleMethodBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "ANY";
        if (item.Method != method) { item.Method = method; modeChanged = true; }
        var pathPattern = RulePathBox.Text.Trim();
        if (item.PathPattern != pathPattern) { item.PathPattern = pathPattern; modeChanged = true; }
        item.QueryFilter = RuleQueryFilterBox.Text.Trim();
        item.HeaderFilter = RuleHeaderFilterBox.Text;
        if (RuleModeBox.SelectedItem is ComboBoxItem { Tag: string modeTag } && Enum.TryParse<HttpMockResponseMode>(modeTag, out var mode) && item.Mode != mode)
        {
            item.Mode = mode;
            modeChanged = true;
        }
        if (int.TryParse(RuleStatusBox.Text.Trim(), out var status))
        {
            var clampedStatus = Math.Clamp(status, 100, 599);
            if (item.StatusCode != clampedStatus)
            {
                item.StatusCode = clampedStatus;
                if (item.Mode == HttpMockResponseMode.Template) modeChanged = true;
            }
        }
        if (int.TryParse(RuleDelayBox.Text.Trim(), out var delay))
            item.DelayMs = Math.Clamp(delay, 0, 60_000);
        item.FileOrDirectoryPath = RuleFilePathBox.Text.Trim();
        if (RuleFaultActionBox.SelectedItem is ComboBoxItem { Tag: string faultTag } && Enum.TryParse<HttpMockFaultAction>(faultTag, out var fault))
            item.FaultAction = fault;
        item.ContentType = RuleContentTypeBox.Text.Trim();
        item.CustomHeaders = RuleHeadersBox.Text;
        item.ResponseBody = RuleBodyBox.Text;
        if (modeChanged) item.NotifyDisplay();
        CommitLiveOptions(saveImmediately: false);
    }

    private void PickRuleFile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "选择响应或 OTA 固件文件", Filter = "所有文件|*.*" };
        var owner = Window.GetWindow(this);
        var ok = owner is not null ? dialog.ShowDialog(owner) == true : dialog.ShowDialog() == true;
        if (ok) RuleFilePathBox.Text = dialog.FileName;
    }

    private void PickRuleDirectory_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择静态资源或 OTA 固件目录" };
        if (Directory.Exists(RuleFilePathBox.Text)) dialog.InitialDirectory = RuleFilePathBox.Text;
        var owner = Window.GetWindow(this);
        var ok = owner is not null ? dialog.ShowDialog(owner) == true : dialog.ShowDialog() == true;
        if (ok) RuleFilePathBox.Text = dialog.FolderName;
    }

    private void InsertVariable_Click(object sender, RoutedEventArgs e)
    {
        if (VariableMenu is null) return;
        VariableMenu.PlacementTarget = InsertVariableButton;
        VariableMenu.IsOpen = true;
    }

    private void VariableMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string key }) return;
        var token = "{{" + key + "}}";
        var caret = RuleBodyBox.CaretIndex;
        var current = RuleBodyBox.Text;
        RuleBodyBox.Text = current.Insert(Math.Clamp(caret, 0, current.Length), token);
        RuleBodyBox.CaretIndex = Math.Clamp(caret + token.Length, 0, RuleBodyBox.Text.Length);
        RuleBodyBox.Focus();
    }

    private void FormatRuleJson_Click(object sender, RoutedEventArgs e) => FormatEditorJson(RuleBodyBox);

    private void FormatFallbackJson_Click(object sender, RoutedEventArgs e) => FormatEditorJson(FallbackBodyBox);

    private void FormatEditorJson(TextBox editor)
    {
        if (TryPrettyJson(editor.Text, out var pretty))
        {
            editor.Text = pretty;
            StatusText.Text = "已格式化 JSON 模板";
        }
        else
        {
            StatusText.Text = "当前内容不是纯 JSON（含动态未加引号占位符时无法直接格式化）";
        }
    }

    private void LiveConfig_Changed(object sender, EventArgs e)
    {
        if (!_initialized || _loadingUi) return;
        CommitLiveOptions(saveImmediately: false);
    }

    private void CommitLiveOptions(bool saveImmediately)
    {
        try
        {
            _server.UpdateOptions(BuildServerOptions());
            if (saveImmediately) FlushPendingSave();
            else ScheduleDebouncedSave();
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            StatusText.Text = ex.Message;
        }
    }

    private void ScheduleDebouncedSave()
    {
        _saveDebounceTimer.Stop();
        _saveDebounceTimer.Start();
    }

    private void FlushPendingSave()
    {
        _saveDebounceTimer.Stop();
        SaveCurrentPreferences();
    }

    private void SaveCurrentPreferences()
    {
        ConfigurationChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RaiseActivityChanged()
    {
        ActivityChanged?.Invoke(this, EventArgs.Empty);
    }

    private HttpMockServerOptions BuildServerOptions(bool strict = false)
    {
        var listenAddress = ResolveListenAddress(strict);
        if (!int.TryParse(PortBox.Text.Trim(), out var port) || port is < 0 or > 65535)
        {
            if (strict) throw new FormatException("监听端口必须为 0–65535 的整数。");
            port = 8080;
        }
        if (!int.TryParse(FallbackStatusBox.Text.Trim(), out var fbStatus)) fbStatus = 200;
        if (!int.TryParse(FallbackDelayBox.Text.Trim(), out var fbDelay)) fbDelay = 0;

        return new HttpMockServerOptions
        {
            ListenAddress = listenAddress,
            Port = port,
            UseHttps = HttpsBox.IsChecked == true,
            CertificateMode = CertModeBox.SelectedIndex == 1 ? HttpMockCertificateMode.PfxFile : HttpMockCertificateMode.AutoSelfSigned,
            PfxPath = PfxPathBox.Text.Trim(),
            PfxPassword = PfxPasswordBox.Password,
            EnableCors = CorsBox.IsChecked == true,
            Fallback = new HttpMockFallbackConfig
            {
                EchoRequest = FallbackEchoBox.IsChecked == true,
                StatusCode = Math.Clamp(fbStatus, 100, 599),
                ContentType = string.IsNullOrWhiteSpace(FallbackContentTypeBox.Text) ? "application/json; charset=utf-8" : FallbackContentTypeBox.Text.Trim(),
                CustomHeaders = FallbackHeadersBox.Text,
                ResponseBody = FallbackBodyBox.Text,
                DelayMs = Math.Clamp(fbDelay, 0, 60_000)
            },
            Rules = [.. _rules.Select(r => r.ToModel())]
        };
    }

    private string ResolveListenAddress(bool strict)
    {
        if (ListenAddressBox.SelectedItem is NetworkListenAddressOption option && !option.IsCustom
            && string.Equals(ListenAddressBox.Text.Trim(), option.Address, StringComparison.Ordinal))
            return option.Address;
        var text = ListenAddressBox.Text.Trim();
        if (IPAddress.TryParse(text, out _)) return text;
        if (strict) throw new FormatException($"监听 IP 地址格式无效：{text}");
        return "0.0.0.0";
    }

    private int ResolvePortForLabel() =>
        int.TryParse(PortBox.Text.Trim(), out var port) && port is >= 0 and <= 65535 ? port : 8080;

    private void OnServerStatusChanged(object? sender, EventArgs e)
    {
        _dirtyStatus = true;
        Dispatcher.BeginInvoke(() =>
        {
            if (_shutdown is not null) return;
            var status = _server.SnapshotStatus();
            if (status.IsListening) _lastError = string.Empty;
            else if (!string.IsNullOrEmpty(status.LastError)) _lastError = status.LastError;
            RaiseActivityChanged();
            if (_dirtyStatus && IsVisible) { _dirtyStatus = false; RefreshStatus(); }
        });
    }

    private void OnServerRequestChanged(object? sender, HttpMockRequestRecord record)
    {
        _dirtyRequests = true;
    }

    private void RefreshStatus()
    {
        var status = _server.SnapshotStatus();
        if (status.IsListening) _lastError = string.Empty;
        else if (!string.IsNullOrEmpty(status.LastError)) _lastError = status.LastError;

        StatusDot.Fill = status.IsListening ? RunningBrush : (string.IsNullOrEmpty(_lastError) ? StoppedBrush : ErrorBrush);
        StartStopButton.Content = status.IsListening ? "停止服务" : "启动服务";
        ListenAddressBox.IsEnabled = !status.IsListening;
        PortBox.IsEnabled = !status.IsListening;
        HttpsBox.IsEnabled = !status.IsListening;
        CertModeBox.IsEnabled = !status.IsListening;
        PfxPanel.IsEnabled = !status.IsListening;

        if (status.IsListening)
        {
            var certNote = status.Scheme == "https" && !string.IsNullOrEmpty(status.CertificateSummary)
                ? $" · {status.CertificateSummary}"
                : string.Empty;
            StatusText.Text = $"监听中 ({status.Scheme.ToUpperInvariant()} {status.BoundEndpoint}){certNote}";
            AccessUrlPanel.Visibility = status.AccessibleUrls.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            var prev = AccessibleUrlsBox.SelectedItem as string;
            AccessibleUrlsBox.ItemsSource = status.AccessibleUrls;
            if (prev is not null && status.AccessibleUrls.Contains(prev))
                AccessibleUrlsBox.SelectedItem = prev;
            else if (status.AccessibleUrls.Count > 0)
                AccessibleUrlsBox.SelectedIndex = 0;
        }
        else
        {
            StatusText.Text = string.IsNullOrEmpty(_lastError)
                ? "未启动 · 点击「启动服务」开始接收 HTTP 请求"
                : $"错误：{_lastError}";
            AccessUrlPanel.Visibility = Visibility.Collapsed;
        }

        TrafficSummaryText.Text = $"活跃连接 {status.ActiveConnections} · 总请求 {status.TotalRequests} · 待应答 {status.PendingManualReplies} · RX {FormatSize(status.TotalBytesReceived)} / TX {FormatSize(status.TotalBytesSent)}";
    }

    private void RefreshRequests()
    {
        var selectedId = (RequestListGrid.SelectedItem as RequestRowItem)?.Record.RequestId;
        var filter = RequestFilterBox.Text.Trim();
        var records = _server.SnapshotRequests();

        var filtered = records.Where(r => string.IsNullOrEmpty(filter)
            || r.Method.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || r.RawTarget.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || r.MatchedRuleName.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || r.ResponseStatusCode.ToString(CultureInfo.InvariantCulture).Contains(filter, StringComparison.Ordinal)).ToArray();

        if (filtered.Length == 0)
        {
            _requestRows.Clear();
            ShowRequestDetails(null);
            return;
        }

        var desiredIds = filtered.Select(r => r.RequestId).ToHashSet();
        for (var i = _requestRows.Count - 1; i >= 0; i--)
        {
            if (!desiredIds.Contains(_requestRows[i].Record.RequestId))
                _requestRows.RemoveAt(i);
        }

        for (var i = 0; i < filtered.Length; i++)
        {
            var incoming = filtered[i];
            if (i < _requestRows.Count && _requestRows[i].Record.RequestId == incoming.RequestId)
            {
                _requestRows[i].Update(incoming);
            }
            else
            {
                var existingIndex = -1;
                for (var j = i + 1; j < _requestRows.Count; j++)
                {
                    if (_requestRows[j].Record.RequestId == incoming.RequestId)
                    {
                        existingIndex = j;
                        break;
                    }
                }
                if (existingIndex >= 0)
                {
                    _requestRows[existingIndex].Update(incoming);
                    _requestRows.Move(existingIndex, i);
                }
                else
                {
                    _requestRows.Insert(i, new RequestRowItem(incoming));
                }
            }
        }

        if (selectedId is { } id && _requestRows.FirstOrDefault(r => r.Record.RequestId == id) is { } currentRow)
        {
            if (!ReferenceEquals(RequestListGrid.SelectedItem, currentRow))
                RequestListGrid.SelectedItem = currentRow;
            ShowRequestDetails(currentRow.Record);
        }
        else if (RequestListGrid.SelectedItem is null && _requestRows.Count > 0)
        {
            RequestListGrid.SelectedIndex = 0;
        }
    }

    private void RequestFilter_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_initialized) return;
        var hasText = !string.IsNullOrEmpty(RequestFilterBox.Text);
        RequestFilterPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        ClearFilterButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        RefreshRequests();
    }

    private void ClearFilter_Click(object sender, RoutedEventArgs e)
    {
        RequestFilterBox.Clear();
        RequestFilterBox.Focus();
    }

    private void PauseRefreshBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_initialized && PauseRefreshBox.IsChecked != true) RefreshRequests();
    }

    private void ClearRequests_Click(object sender, RoutedEventArgs e)
    {
        _server.ClearRequests();
        RefreshRequests();
    }

    private void CopyCurl_Click(object sender, RoutedEventArgs e)
    {
        if (RequestListGrid.SelectedItem is not RequestRowItem row) return;
        var curl = HttpMockServer.BuildCurlCommand(row.Record);
        Clipboard.SetText(curl);
        StatusText.Text = "已复制等价 cURL 命令";
    }

    private void CopyBody_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(DetailBodyBox.Text)) return;
        Clipboard.SetText(DetailBodyBox.Text);
        StatusText.Text = "已复制请求体视图内容";
    }

    private void RequestListGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ShowRequestDetails((RequestListGrid.SelectedItem as RequestRowItem)?.Record);
    }

    private void ShowRequestDetails(HttpMockRequestRecord? record)
    {
        CopyCurlButton.IsEnabled = record is not null;
        if (record is null)
        {
            _displayedRequestId = null;
            _activeManualRequestId = null;
            ManualInterceptPanel.Visibility = Visibility.Collapsed;
            ManualInterceptPanel.Tag = null;
            DetailOverviewText.Text = "请在上方列表选择一条请求查看详情";
            DetailHeadersBox.Text = string.Empty;
            DetailBodyBox.Text = string.Empty;
            BodySizeLabel.Text = string.Empty;
            CopyBodyButton.IsEnabled = false;
            MultipartPartsPanel.Visibility = Visibility.Collapsed;
            MultipartPartsPanel.Children.Clear();
            DetailResponseHeadersBox.Text = string.Empty;
            DetailResponseBodyBox.Text = string.Empty;
            DetailWireBox.Text = string.Empty;
            WireErrorBadge.Text = string.Empty;
            return;
        }

        if (record.IsPendingManualReply)
        {
            if (_activeManualRequestId != record.RequestId)
            {
                var matchedRule = _rules.FirstOrDefault(r => string.Equals(r.Id, record.MatchedRuleId, StringComparison.Ordinal));
                ManualStatusBox.Text = (matchedRule?.StatusCode ?? 200).ToString(CultureInfo.InvariantCulture);
                ManualBodyBox.Text = string.IsNullOrEmpty(matchedRule?.ResponseBody)
                    ? "{\"manual\":true,\"path\":\"" + record.Path + "\"}"
                    : matchedRule.ResponseBody;
                _activeManualRequestId = record.RequestId;
            }
            ManualInterceptPanel.Visibility = Visibility.Visible;
            ManualInterceptPanel.Tag = record.RequestId;
        }
        else
        {
            if (_activeManualRequestId == record.RequestId) _activeManualRequestId = null;
            ManualInterceptPanel.Visibility = Visibility.Collapsed;
            ManualInterceptPanel.Tag = null;
        }

        if (_displayedRequestId == record.RequestId
            && _lastDisplayedPending == record.IsPendingManualReply
            && _lastDisplayedStatus == record.ResponseStatusCode)
        {
            return;
        }

        _displayedRequestId = record.RequestId;
        _lastDisplayedPending = record.IsPendingManualReply;
        _lastDisplayedStatus = record.ResponseStatusCode;

        var errorNote = record.IsMalformed ? $"\n协议诊断错误：{record.ParseError}" : string.Empty;
        DetailOverviewText.Text =
            $"{record.Method} {record.RawTarget} ({record.Protocol})\n" +
            $"时间：{record.Timestamp:yyyy-MM-dd HH:mm:ss.fff}   来源：{record.ClientEndpoint}   规则：{record.MatchedRuleName}   状态：{record.ResponseStatusCode}   耗时：{record.DurationMs} ms{errorNote}";

        var hSb = new StringBuilder();
        if (record.QueryParameters.Count > 0)
        {
            hSb.AppendLine("[Query 参数]");
            foreach (var q in record.QueryParameters) hSb.AppendLine($"  {q.Name} = {q.Value}");
            hSb.AppendLine();
        }
        hSb.AppendLine("[Request Headers]");
        foreach (var h in record.Headers) hSb.AppendLine($"  {h.Name}: {h.Value}");
        DetailHeadersBox.Text = hSb.ToString().TrimEnd();

        RenderRequestBody(record);
        RenderMultipartParts(record);

        DetailResponseHeadersBox.Text = string.Join(Environment.NewLine, record.ResponseHeaders.Select(h => $"{h.Name}: {h.Value}"));
        DetailResponseBodyBox.Text = record.ResponsePreview;

        WireErrorBadge.Text = record.IsMalformed ? $"解析异常：{record.ParseError}" : (record.RawWireTruncated ? "原始报文已按 128 KiB 截断" : string.Empty);
        RenderWireBytes(record);
    }

    private void BodyFormatBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initialized && RequestListGrid?.SelectedItem is RequestRowItem row) RenderRequestBody(row.Record);
    }

    private void WireHexBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_initialized && RequestListGrid?.SelectedItem is RequestRowItem row) RenderWireBytes(row.Record);
    }

    private void RenderRequestBody(HttpMockRequestRecord record)
    {
        if (DetailBodyBox is null || BodySizeLabel is null) return;
        BodySizeLabel.Text = $"{record.BodyBytes.Length} 字节" + (record.BodyTruncated ? "（已截断）" : string.Empty);
        CopyBodyButton.IsEnabled = record.BodyBytes.Length > 0;
        if (record.BodyBytes.Length == 0)
        {
            DetailBodyBox.Text = "(无请求体)";
            return;
        }
        var mode = BodyFormatBox.SelectedIndex;
        if (mode == 2)
        {
            DetailBodyBox.Text = FormatHexDump(record.BodyBytes);
            return;
        }
        var utf8 = Encoding.UTF8.GetString(record.BodyBytes);
        if (mode == 0 && TryPrettyJson(utf8, out var pretty))
        {
            DetailBodyBox.Text = pretty;
            return;
        }
        DetailBodyBox.Text = utf8.Contains('\0') ? FormatHexDump(record.BodyBytes) : utf8;
    }

    private void RenderMultipartParts(HttpMockRequestRecord record)
    {
        MultipartPartsPanel.Children.Clear();
        if (record.MultipartParts.Count == 0)
        {
            MultipartPartsPanel.Visibility = Visibility.Collapsed;
            return;
        }
        MultipartPartsPanel.Visibility = Visibility.Visible;
        foreach (var part in record.MultipartParts)
        {
            var label = string.IsNullOrEmpty(part.FileName)
                ? $"字段 {part.Name} ({part.Data.Length} B)"
                : $"附件 {part.FileName} ({part.Data.Length} B)";
            var btn = new Button
            {
                Content = "保存 " + label,
                Margin = new Thickness(0, 0, 6, 4),
                MinHeight = 26,
                Padding = new Thickness(8, 2, 8, 2),
                FontSize = 11.5
            };
            btn.Click += (_, _) =>
            {
                var dlg = new SaveFileDialog
                {
                    FileName = string.IsNullOrEmpty(part.FileName) ? $"{part.Name}.bin" : part.FileName,
                    Filter = "所有文件|*.*"
                };
                var owner = Window.GetWindow(this);
                var ok = owner is not null ? dlg.ShowDialog(owner) == true : dlg.ShowDialog() == true;
                if (ok) File.WriteAllBytes(dlg.FileName, part.Data);
            };
            MultipartPartsPanel.Children.Add(btn);
        }
    }

    private void RenderWireBytes(HttpMockRequestRecord record)
    {
        if (DetailWireBox is null) return;
        if (record.RawWireBytes.Length == 0)
        {
            DetailWireBox.Text = "(无报文字节)";
            return;
        }
        DetailWireBox.Text = WireHexBox.IsChecked == true
            ? FormatHexDump(record.RawWireBytes)
            : Encoding.UTF8.GetString(record.RawWireBytes);
    }

    private void SendManualReply_Click(object sender, RoutedEventArgs e)
    {
        if (ManualInterceptPanel.Tag is not Guid requestId) return;
        if (!int.TryParse(ManualStatusBox.Text.Trim(), out var status)) status = 200;
        var row = _requestRows.FirstOrDefault(r => r.Record.RequestId == requestId);
        var matchedRule = row is null ? null : _rules.FirstOrDefault(r => string.Equals(r.Id, row.Record.MatchedRuleId, StringComparison.Ordinal));
        _server.SubmitManualReply(requestId, new HttpMockManualReply(
            Math.Clamp(status, 100, 599),
            string.IsNullOrWhiteSpace(matchedRule?.ContentType) ? "application/json; charset=utf-8" : matchedRule.ContentType,
            matchedRule?.CustomHeaders ?? string.Empty,
            ManualBodyBox.Text));
        _activeManualRequestId = null;
        RefreshRequests();
    }

    private void DropManualReply_Click(object sender, RoutedEventArgs e)
    {
        if (ManualInterceptPanel.Tag is not Guid requestId) return;
        _server.SubmitManualReply(requestId, new HttpMockManualReply(
            0, string.Empty, string.Empty, string.Empty, HttpMockFaultAction.CloseConnectionImmediately));
        _activeManualRequestId = null;
        RefreshRequests();
    }

    private async Task ShutdownCoreAsync()
    {
        IsEnabled = false;
        _uiRefreshTimer.Stop();
        _saveDebounceTimer.Stop();
        IsVisibleChanged -= OnViewIsVisibleChanged;
        _server.StatusChanged -= OnServerStatusChanged;
        _server.RequestRecorded -= OnServerRequestChanged;
        _server.RequestUpdated -= OnServerRequestChanged;
        await _server.DisposeAsync();
    }

    private static bool TryPrettyJson(string input, out string formatted)
    {
        formatted = input;
        var trimmed = input.Trim();
        if (!((trimmed.StartsWith('{') && trimmed.EndsWith('}')) || (trimmed.StartsWith('[') && trimmed.EndsWith(']'))))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            formatted = JsonSerializer.Serialize(doc.RootElement, PrettyJsonOptions);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string FormatHexDump(byte[] bytes)
    {
        const int maxDumpBytes = 64 * 1024;
        var length = Math.Min(bytes.Length, maxDumpBytes);
        var sb = new StringBuilder(length * 4);
        for (var i = 0; i < length; i += 16)
        {
            sb.Append($"{i:X6}  ");
            var rowEnd = Math.Min(i + 16, length);
            for (var j = i; j < i + 16; j++)
            {
                if (j < rowEnd) sb.Append($"{bytes[j]:X2} ");
                else sb.Append("   ");
                if (j == i + 7) sb.Append(' ');
            }
            sb.Append(" |");
            for (var j = i; j < rowEnd; j++)
            {
                var c = (char)bytes[j];
                sb.Append(c >= 0x20 && c <= 0x7E ? c : '.');
            }
            sb.AppendLine("|");
        }
        if (bytes.Length > maxDumpBytes)
            sb.AppendLine($"... (总计 {bytes.Length} 字节，仅展示前 {maxDumpBytes} 字节)");
        return sb.ToString();
    }

    private static string FormatSize(long bytes)
    {
        double val = bytes;
        string[] units = ["B", "KiB", "MiB", "GiB"];
        var idx = 0;
        while (val >= 1024 && idx < units.Length - 1) { val /= 1024; idx++; }
        return val.ToString(idx == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + units[idx];
    }

    private static void SelectComboText(ComboBox box, string text)
    {
        foreach (var item in box.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Content?.ToString(), text, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = item;
                return;
            }
        }
        box.SelectedIndex = 0;
    }

    private static void SelectComboTag(ComboBox box, string tag)
    {
        foreach (var item in box.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = item;
                return;
            }
        }
        box.SelectedIndex = 0;
    }

    private sealed class EditableRuleItem(HttpMockRouteRule model) : INotifyPropertyChanged
    {
        private bool _enabled = model.Enabled;
        public string Id { get; } = model.Id;
        public bool Enabled { get => _enabled; set { if (_enabled != value) { _enabled = value; NotifyDisplay(); } } }
        public string Name { get; set; } = model.Name;
        public string Method { get; set; } = model.Method;
        public string PathPattern { get; set; } = model.PathPattern;
        public string QueryFilter { get; set; } = model.QueryFilter;
        public string HeaderFilter { get; set; } = model.HeaderFilter;
        public HttpMockResponseMode Mode { get; set; } = model.Mode;
        public int StatusCode { get; set; } = model.StatusCode;
        public string ContentType { get; set; } = model.ContentType;
        public string CustomHeaders { get; set; } = model.CustomHeaders;
        public string ResponseBody { get; set; } = model.ResponseBody;
        public string FileOrDirectoryPath { get; set; } = model.FileOrDirectoryPath;
        public int DelayMs { get; set; } = model.DelayMs;
        public HttpMockFaultAction FaultAction { get; set; } = model.FaultAction;

        public string ModeLabel => Mode switch
        {
            HttpMockResponseMode.Template => $"模板 {StatusCode}",
            HttpMockResponseMode.Echo => "回显",
            HttpMockResponseMode.FileOrDirectory => "文件/OTA",
            HttpMockResponseMode.Fault => "故障注入",
            HttpMockResponseMode.ManualIntercept => "手动拦截",
            _ => "模板"
        };

        public event PropertyChangedEventHandler? PropertyChanged;

        public void NotifyDisplay() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));

        public HttpMockRouteRule ToModel() => new()
        {
            Id = Id,
            Enabled = Enabled,
            Name = Name,
            Method = Method,
            PathPattern = PathPattern,
            QueryFilter = QueryFilter,
            HeaderFilter = HeaderFilter,
            Mode = Mode,
            StatusCode = StatusCode,
            ContentType = ContentType,
            CustomHeaders = CustomHeaders,
            ResponseBody = ResponseBody,
            FileOrDirectoryPath = FileOrDirectoryPath,
            DelayMs = DelayMs,
            FaultAction = FaultAction
        };
    }

    private sealed class RequestRowItem(HttpMockRequestRecord record) : INotifyPropertyChanged
    {
        public HttpMockRequestRecord Record { get; private set; } = record;
        public string TimeText => Record.Timestamp.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        public string Method => Record.Method;
        public string RawTarget => Record.RawTarget;
        public string RuleLabel => Record.IsPendingManualReply ? "⏳ " + Record.MatchedRuleName : Record.MatchedRuleName;
        public string StatusText => Record.IsPendingManualReply ? "拦截中" : Record.ResponseStatusCode == 0 ? "断连" : Record.ResponseStatusCode.ToString(CultureInfo.InvariantCulture);
        public string DurationText => Record.IsPendingManualReply ? "—" : $"{Record.DurationMs} ms";
        public string ClientEndpoint => Record.ClientEndpoint;

        public event PropertyChangedEventHandler? PropertyChanged;

        public void Update(HttpMockRequestRecord updated)
        {
            if (ReferenceEquals(Record, updated)) return;
            Record = updated;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
    }
}
