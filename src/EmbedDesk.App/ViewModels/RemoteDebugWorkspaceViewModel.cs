using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EmbedDesk.Core.Abstractions;
using EmbedDesk.Core.Models;
using ModelContextProtocol;

namespace EmbedDesk.App.ViewModels;

public sealed partial class RemoteDebugWorkspaceViewModel : ObservableObject, IAsyncDisposable
{
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };
    private readonly IRemoteDebugService _service;
    private readonly IAppLogSink? _log;
    private readonly AppSettingsStore? _appSettings;
    private readonly string _settingsDirectory;
    private readonly string _profilePath;
    private RemoteConnectionProfile? _selectedProfile;
    private RemoteProfileEditorViewModel? _profileEditor;
    private RemoteWorkspaceViewModel? _selectedSession;
    private string _status = "选择一个连接配置开始远程会话";
    private bool _isManagerView = true;
    private bool _isLocalShellFullscreen;
    private bool _isSessionPaneExpanded = true;
    private double _sessionPaneWidth = 236;
    private RemoteFileDocumentViewModel? _selectedDocument;
    private DesktopSessionViewModel? _selectedDesktop;
    private S3BrowserViewModel? _selectedS3;
    private LocalShellViewModel? _selectedLocalShell;
    private int _localShellNumber;
    private readonly Dictionary<object, RemoteConnectionProfile> _profileSources = [];
    private readonly Dictionary<RemoteConnectionProfile, object> _profileTabs = [];

    public RemoteDebugWorkspaceViewModel(IRemoteDebugService service, string? settingsDirectory = null)
        : this(service, settingsDirectory, null)
    {
    }

    internal RemoteDebugWorkspaceViewModel(IRemoteDebugService service, string? settingsDirectory, AppSettingsStore? appSettings,
        LocalShellStartupOptions? startup = null, WorkspaceStateStore? workspaceState = null, IAppLogSink? log = null)
    {
        _service = service;
        _log = log;
        _appSettings = appSettings;
        _settingsDirectory = settingsDirectory ?? AppDataPaths.SettingsDirectory;
        _profilePath = Path.Combine(_settingsDirectory, "remote-profiles.json");
        var persisted = appSettings?.Snapshot();
        _isSessionPaneExpanded = persisted?.RemoteSessionPaneExpanded ?? true;
        _sessionPaneWidth = Math.Clamp(persisted?.RemoteSessionPaneWidth ?? 236, 160, 236);
        Profiles = new ObservableCollection<RemoteConnectionProfile>(LoadProfiles());
        if (Profiles.Count == 0 && !File.Exists(_profilePath)) Profiles.Add(CreateDefaultProfile());
        Sessions = new ObservableCollection<RemoteWorkspaceViewModel>();
        SshKeys = new ObservableCollection<string>(LoadSshKeys());
        LocalShells = new ObservableCollection<LocalShellViewModel>();
        Sessions.CollectionChanged += (_, _) => SyncTabs();
        Documents.CollectionChanged += (_, _) => SyncTabs();
        DesktopSessions.CollectionChanged += (_, _) => SyncTabs();
        S3Sessions.CollectionChanged += (_, _) => SyncTabs();
        ProtocolOptions = Enum.GetValues<RemoteProtocol>();

        OpenProfileCommand = new AsyncRelayCommand(OpenProfileAsync, () => SelectedProfile is not null && !IsBusy);
        NewProfileCommand = new RelayCommand(NewProfile);
        DeleteProfileCommand = new RelayCommand(DeleteProfile, () => SelectedProfile is not null);
        SaveProfilesCommand = new RelayCommand(SaveProfiles);
        CloseSessionCommand = new AsyncRelayCommand<RemoteWorkspaceViewModel>(CloseSessionAsync);
        ShowManagerCommand = new RelayCommand(() => IsManagerView = true);
        SelectSessionCommand = new RelayCommand<RemoteWorkspaceViewModel>(SelectSession);
        SelectLocalShellCommand = new RelayCommand(() => { if ((SelectedLocalShell ?? LocalShell) is { } shell) SelectLocalShell(shell); else AddLocalShell(); });
        SelectDocumentCommand = new RelayCommand<RemoteFileDocumentViewModel>(document => { if (document is not null) { IsLocalShellFullscreen = false; SelectedDocument = document; } });
        ToggleSessionPaneCommand = new RelayCommand(() => IsSessionPaneExpanded = !IsSessionPaneExpanded);
        SelectedProfile = Profiles.FirstOrDefault();
        Profiles.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasProfiles));
        InitializeWorkspaceState(workspaceState, startup);
    }

    public ObservableCollection<RemoteConnectionProfile> Profiles { get; }
    public ObservableCollection<RemoteWorkspaceViewModel> Sessions { get; }
    public ObservableCollection<RemoteFileDocumentViewModel> Documents { get; } = [];
    public ObservableCollection<object> Tabs { get; } = [];
    public ObservableCollection<DesktopSessionViewModel> DesktopSessions { get; } = [];
    public ObservableCollection<S3BrowserViewModel> S3Sessions { get; } = [];
    public ObservableCollection<LocalShellViewModel> LocalShells { get; }
    public ObservableCollection<string> SshKeys { get; }
    /// <summary>Compatibility alias for the first local shell.</summary>
    public LocalShellViewModel? LocalShell => LocalShells.FirstOrDefault();
    public LocalShellViewModel? SelectedLocalShell
    {
        get => _selectedLocalShell;
        private set
        {
            if (!SetProperty(ref _selectedLocalShell, value)) return;
            OnPropertyChanged(nameof(ActiveTab));
            OnPropertyChanged(nameof(IsLocalShellSelected));
            NotifyFullscreenLayout();
        }
    }
    public IReadOnlyList<RemoteProtocol> ProtocolOptions { get; }
    public IReadOnlyList<RemoteAuthenticationMode> AuthenticationOptions { get; } = Enum.GetValues<RemoteAuthenticationMode>();
    public IAsyncRelayCommand OpenProfileCommand { get; }
    public IRelayCommand NewProfileCommand { get; }
    public IRelayCommand DeleteProfileCommand { get; }
    public IRelayCommand SaveProfilesCommand { get; }
    public IAsyncRelayCommand<RemoteWorkspaceViewModel> CloseSessionCommand { get; }
    public IRelayCommand ShowManagerCommand { get; }
    public IRelayCommand<RemoteWorkspaceViewModel> SelectSessionCommand { get; }
    public IRelayCommand SelectLocalShellCommand { get; }
    public IRelayCommand ToggleSessionPaneCommand { get; }
    public IRelayCommand<RemoteFileDocumentViewModel> SelectDocumentCommand { get; }

    public LocalShellViewModel AddLocalShell(string? workingDirectory = null, bool autoStart = true)
    {
        var shell = new LocalShellViewModel(++_localShellNumber, workingDirectory, autoStart);
        LocalShells.Add(shell);
        Tabs.Add(shell);
        OnPropertyChanged(nameof(LocalShell));
        OnPropertyChanged(nameof(HasTabs));
        SelectLocalShell(shell);
        return shell;
    }

    public async Task CloseLocalShellAsync(LocalShellViewModel shell)
    {
        if (!LocalShells.Contains(shell)) return;
        await shell.DisposeAsync();
        LocalShells.Remove(shell);
        SyncTabs();
        if (ReferenceEquals(SelectedLocalShell, shell)) SelectedLocalShell = LocalShell;
        OnPropertyChanged(nameof(LocalShell));
    }

    public RemoteConnectionProfile? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (!SetProperty(ref _selectedProfile, value)) return;
            if (_profileEditor is not null) _profileEditor.Profile.PropertyChanged -= OnProfileChanged;
            ProfileEditor = value is null ? null : new RemoteProfileEditorViewModel(value, SshKeys);
            if (ProfileEditor is not null) ProfileEditor.Profile.PropertyChanged += OnProfileChanged;
            OpenProfileCommand.NotifyCanExecuteChanged();
            DeleteProfileCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(CanDeleteSelectedProfile));
        }
    }

    private void OnProfileChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        ProfileEditor?.NotifyEndpointChanged();
        OnPropertyChanged(nameof(IsPasswordAuthentication));
        OnPropertyChanged(nameof(IsKeyAuthentication));
        SaveProfilesCommand.NotifyCanExecuteChanged();
    }

    public RemoteProfileEditorViewModel? ProfileEditor
    {
        get => _profileEditor;
        private set => SetProperty(ref _profileEditor, value);
    }

    public RemoteWorkspaceViewModel? SelectedSession
    {
        get => _selectedSession;
        set
        {
            if (value is not null) { SelectedDesktop = null; SelectedS3 = null; }
            if (ReferenceEquals(_selectedSession, value)) return;
            if (_selectedSession is not null)
            {
                _selectedSession.PropertyChanged -= SelectedSession_PropertyChanged;
                _selectedSession.IsTerminalFullscreen = false;
            }
            if (!SetProperty(ref _selectedSession, value)) return;
            if (value is not null) value.PropertyChanged += SelectedSession_PropertyChanged;
            IsLocalShellFullscreen = false;
            OnPropertyChanged(nameof(IsLocalShellSelected));
            OnPropertyChanged(nameof(IsRemoteSessionSelected));
            OnPropertyChanged(nameof(ActiveTab));
            NotifyFullscreenLayout();
        }
    }

    public RemoteFileDocumentViewModel? SelectedDocument
    {
        get => _selectedDocument;
        set
        {
            if (value is not null) { SelectedDesktop = null; SelectedS3 = null; }
            if (!SetProperty(ref _selectedDocument, value)) return;
            OnPropertyChanged(nameof(IsDocumentSelected));
            OnPropertyChanged(nameof(IsLocalShellSelected));
            OnPropertyChanged(nameof(IsRemoteSessionSelected));
            OnPropertyChanged(nameof(ActiveTab));
            if (value is not null)
            {
                IsLocalShellFullscreen = false;
                if (SelectedSession is not null) SelectedSession.IsTerminalFullscreen = false;
            }
            NotifyFullscreenLayout();
        }
    }
    public DesktopSessionViewModel? SelectedDesktop
    {
        get => _selectedDesktop;
        set
        {
            if (ReferenceEquals(value, _selectedDesktop)) return;
            if (_selectedDesktop is not null) _selectedDesktop.IsFullscreen = false;
            if (value is not null) { IsLocalShellFullscreen = false; SelectedS3 = null; }
            SetProperty(ref _selectedDesktop, value);
            OnPropertyChanged(nameof(IsLocalShellSelected));
            OnPropertyChanged(nameof(IsRemoteSessionSelected));
            OnPropertyChanged(nameof(ActiveTab));
            NotifyFullscreenLayout();
        }
    }
    public S3BrowserViewModel? SelectedS3
    {
        get => _selectedS3;
        set
        {
            if (ReferenceEquals(value, _selectedS3)) return;
            if (value is not null) IsLocalShellFullscreen = false;
            SetProperty(ref _selectedS3, value);
            OnPropertyChanged(nameof(IsLocalShellSelected));
            OnPropertyChanged(nameof(IsRemoteSessionSelected));
            OnPropertyChanged(nameof(ActiveTab));
            NotifyFullscreenLayout();
        }
    }
    public void OpenDesktop(RemoteConnectionProfile profile, bool bindProfile = true)
    {
        IsLocalShellFullscreen = false;
        SelectedDocument = null;
        SelectedSession = null;
        SelectedS3 = null;
        var desktop = new DesktopSessionViewModel(Clone(profile));
        _profileSources[desktop] = profile;
        desktop.PropertyChanged += DesktopChanged;
        DesktopSessions.Add(desktop);
        if (bindProfile) BindProfileTab(desktop);
        SelectedDesktop = desktop;
        IsManagerView = false;
        Status = $"正在打开 {desktop.ProtocolLabel} · {desktop.DisplayTitle}";
    }
    private void DesktopChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DesktopSessionViewModel.IsFullscreen)) NotifyFullscreenLayout();
        if (sender is DesktopSessionViewModel desktop && ReferenceEquals(SelectedDesktop, desktop)
            && e.PropertyName == nameof(DesktopSessionViewModel.ConnectionStatus))
            Status = $"{desktop.ProtocolLabel} · {desktop.DisplayTitle} · {desktop.ConnectionStatus}";
    }
    public void CloseDesktop(DesktopSessionViewModel desktop)
    {
        desktop.Dispose();
        desktop.PropertyChanged -= DesktopChanged;
        DesktopSessions.Remove(desktop);
        if (SelectedDesktop == desktop) SelectedDesktop = DesktopSessions.LastOrDefault();
    }
    public async Task OpenS3BrowserAsync(RemoteConnectionProfile profile)
    {
        IsLocalShellFullscreen = false;
        SelectedDocument = null;
        SelectedSession = null;
        SelectedDesktop = null;
        var browser = new S3BrowserViewModel(Clone(profile));
        browser.PropertyChanged += S3BrowserChanged;
        S3Sessions.Add(browser);
        SelectedS3 = browser;
        IsManagerView = false;
        Status = $"正在打开 S3 · {browser.DisplayTitle}";
        await browser.ConnectAsync();
        Status = $"S3 · {browser.DisplayTitle} · {browser.Status}";
    }
    private void S3BrowserChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is S3BrowserViewModel browser && ReferenceEquals(SelectedS3, browser) && e.PropertyName == nameof(S3BrowserViewModel.Status))
            Status = $"S3 · {browser.DisplayTitle} · {browser.Status}";
    }
    public async Task CloseS3BrowserAsync(S3BrowserViewModel browser)
    {
        browser.PropertyChanged -= S3BrowserChanged;
        await browser.DisposeAsync();
        S3Sessions.Remove(browser);
        if (ReferenceEquals(SelectedS3, browser)) SelectedS3 = S3Sessions.LastOrDefault();
        if (S3Sessions.Count == 0 && Sessions.Count == 0 && DesktopSessions.Count == 0) IsManagerView = true;
    }

    public async Task CloseTabAsync(object tab)
    {
        switch (tab)
        {
            case LocalShellViewModel shell:
                await CloseLocalShellAsync(shell);
                break;
            case RemoteWorkspaceViewModel session:
                await CloseSessionAsync(session);
                break;
            case DesktopSessionViewModel desktop:
                CloseDesktop(desktop);
                break;
            case S3BrowserViewModel browser:
                await CloseS3BrowserAsync(browser);
                break;
            case RemoteFileDocumentViewModel document:
                CloseDocument(document);
                break;
        }
    }

    public async Task DuplicateTabAsync(object tab)
    {
        if (!Tabs.Contains(tab)) return;
        switch (tab)
        {
            case LocalShellViewModel local:
                AddLocalShell(local.InitialDirectory);
                break;
            case RemoteWorkspaceViewModel session:
                await OpenProfileInNewTabAsync(session.Profile, saveProfiles: false, bindProfile: false);
                break;
            case DesktopSessionViewModel desktop:
                OpenDesktop(desktop.Profile, bindProfile: false);
                break;
            case S3BrowserViewModel browser:
                await OpenS3BrowserAsync(browser.Profile);
                break;
            default:
                Status = "文件预览标签不能复制";
                break;
        }
    }

    public void SetTabTitle(object tab, string title)
    {
        if (Tabs.Contains(tab) && tab is IRemoteTabViewModel remoteTab) remoteTab.CustomTitle = title.Trim();
    }
    public bool IsDocumentSelected => SelectedDocument is not null;
    public object? ActiveTab => (object?)SelectedS3 ?? (object?)SelectedDesktop ?? (object?)SelectedDocument ?? (object?)SelectedSession ?? SelectedLocalShell;
    public bool HasTabs => Tabs.Count > 0;
    public bool IsLocalShellSelected => SelectedS3 is null && SelectedDesktop is null && SelectedSession is null && SelectedDocument is null && SelectedLocalShell is not null;
    public bool IsRemoteSessionSelected => SelectedS3 is null && SelectedDesktop is null && SelectedSession is not null && SelectedDocument is null;
    public void SelectTab(object tab)
    {
        if (!Tabs.Contains(tab)) return;
        if (tab is DesktopSessionViewModel desktop) { IsLocalShellFullscreen = false; SelectedDocument = null; SelectedSession = null; SelectedDesktop = desktop; IsManagerView = false; }
        else if (tab is S3BrowserViewModel s3) { IsLocalShellFullscreen = false; SelectedDocument = null; SelectedSession = null; SelectedDesktop = null; SelectedS3 = s3; IsManagerView = false; }
        else if (tab is RemoteWorkspaceViewModel session) SelectSession(session);
        else if (tab is RemoteFileDocumentViewModel document) SelectDocumentCommand.Execute(document);
        else if (tab is LocalShellViewModel shell) SelectLocalShell(shell);
    }
    public void MoveTab(object tab, object target, bool after)
    {
        if (ReferenceEquals(tab, target) || !Tabs.Contains(tab) || !Tabs.Contains(target)) return;
        var oldIndex = Tabs.IndexOf(tab);
        var newIndex = Tabs.IndexOf(target) + (after ? 1 : 0);
        if (oldIndex < newIndex) newIndex--;
        Tabs.Move(oldIndex, newIndex);
    }
    private void SyncTabs()
    {
        var active = ActiveTab;
        var index = active is null ? 0 : Math.Max(0, Tabs.IndexOf(active));
        var current = new HashSet<object>(Sessions.Cast<object>().Concat(Documents).Concat(DesktopSessions).Concat(S3Sessions).Concat(LocalShells));
        foreach (var removed in Tabs.Where(tab => !current.Contains(tab)).ToArray()) Tabs.Remove(removed);
        foreach (var removed in _profileSources.Keys.Where(tab => !current.Contains(tab)).ToArray()) _profileSources.Remove(removed);
        foreach (var removed in _profileTabs.Where(pair => !current.Contains(pair.Value)).Select(pair => pair.Key).ToArray()) _profileTabs.Remove(removed);
        foreach (var added in Sessions.Cast<object>().Concat(Documents).Concat(DesktopSessions).Concat(S3Sessions).Where(tab => !Tabs.Contains(tab))) Tabs.Add(added);
        OnPropertyChanged(nameof(HasTabs));
        if (active is null || current.Contains(active)) return;
        IsLocalShellFullscreen = false;
        SelectedS3 = null;
        SelectedDesktop = null;
        SelectedDocument = null;
        SelectedSession = null;
        SelectedLocalShell = null;
        if (Tabs.Count > 0) SelectTab(Tabs[Math.Min(index, Tabs.Count - 1)]);
    }
    public GridLength SessionPaneWidth
    {
        get => new(IsSessionPaneVisible ? _sessionPaneWidth : 0);
        set
        {
            if (!IsSessionPaneVisible) return;
            _sessionPaneWidth = Math.Clamp(value.Value, 160, 236);
            OnPropertyChanged();
            SavePanePreferences();
        }
    }
    public double SessionPaneMinWidth => IsSessionPaneVisible ? 160 : 0;
    public bool IsLocalShellFullscreen
    {
        get => _isLocalShellFullscreen;
        set
        {
            if (!SetProperty(ref _isLocalShellFullscreen, value)) return;
            if (SelectedLocalShell is not null) SelectedLocalShell.IsFullscreen = value;
            NotifyFullscreenLayout();
        }
    }
    public bool IsSessionPaneExpanded
    {
        get => _isSessionPaneExpanded;
        set
        {
            if (!SetProperty(ref _isSessionPaneExpanded, value)) return;
            OnPropertyChanged(nameof(IsSessionPaneVisible));
            OnPropertyChanged(nameof(SessionPaneToggleTooltip));
            OnPropertyChanged(nameof(SessionPaneToggleGlyph));
            OnPropertyChanged(nameof(SessionPaneMinWidth));
            OnPropertyChanged(nameof(SessionPaneWidth));
            SavePanePreferences();
        }
    }
    public bool IsTerminalFullscreen => IsLocalShellSelected ? IsLocalShellFullscreen
        : SelectedDesktop is not null ? SelectedDesktop.IsFullscreen : IsRemoteSessionSelected && SelectedSession!.IsTerminalFullscreen;
    public bool IsSessionPaneVisible => !IsTerminalFullscreen && IsSessionPaneExpanded;
    public string SessionPaneToggleTooltip => IsSessionPaneExpanded ? "收起会话列表" : "显示会话列表";
    public string SessionPaneToggleGlyph => IsSessionPaneExpanded ? "\uE76B" : "\uE76C";

    private void SavePanePreferences()
    {
        _appSettings?.Update(settings =>
        {
            settings.RemoteSessionPaneWidth = _sessionPaneWidth;
            settings.RemoteSessionPaneExpanded = _isSessionPaneExpanded;
        });
    }

    private void SelectedSession_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RemoteWorkspaceViewModel.IsTerminalFullscreen)) NotifyFullscreenLayout();
        if (sender is RemoteWorkspaceViewModel session && ReferenceEquals(ActiveTab, session)
            && e.PropertyName == nameof(RemoteWorkspaceViewModel.ConnectionStatus))
            Status = $"{session.DisplayTitle} · {session.ConnectionStatus}";
    }

    private void NotifyFullscreenLayout()
    {
        OnPropertyChanged(nameof(IsTerminalFullscreen));
        OnPropertyChanged(nameof(IsSessionPaneVisible));
        OnPropertyChanged(nameof(SessionPaneMinWidth));
        OnPropertyChanged(nameof(SessionPaneWidth));
    }

    public bool IsManagerView
    {
        get => _isManagerView;
        set => SetProperty(ref _isManagerView, value);
    }

    public bool HasSessions => Sessions.Count > 0;
    public bool HasProfiles => Profiles.Count > 0;
    public bool CanDeleteSelectedProfile => SelectedProfile is not null;
    public bool IsBusy { get; private set; }
    public bool IsPasswordAuthentication => ProfileEditor?.AuthenticationMode != RemoteAuthenticationMode.PrivateKey;
    public bool IsKeyAuthentication => ProfileEditor?.AuthenticationMode == RemoteAuthenticationMode.PrivateKey;
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    internal void ReportDirectoryDropStatus(string message) => Status = message;

    private async Task OpenProfileAsync()
    {
        if (SelectedProfile is null || IsBusy) return;
        await OpenOrReconnectProfileAsync(SelectedProfile);
    }

    private void NewProfile()
    {
        CreateProfileDraft();
        SaveProfiles();
    }

    public RemoteConnectionProfile CreateProfileDraft()
    {
        var profile = new RemoteConnectionProfile { Name = $"新建连接 {Profiles.Count + 1}", Host = "127.0.0.1", Port = 22, Protocol = RemoteProtocol.Ssh };
        Profiles.Add(profile);
        SelectedProfile = profile;
        return profile;
    }

    /// <summary>Merges imported connection metadata and deliberately drops all credentials.</summary>
    internal ConfigurationMergeResult MergeProfiles(IEnumerable<RemoteConnectionProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        var added = 0;
        var skipped = 0;
        foreach (var imported in profiles)
        {
            if (imported is null || string.IsNullOrWhiteSpace(imported.Name)
                || Profiles.Any(existing => string.Equals(existing.Name, imported.Name, StringComparison.OrdinalIgnoreCase))
                || Profiles.Count >= 100)
            {
                skipped++;
                continue;
            }

            var copy = Clone(imported);
            copy.Password = string.Empty;
            copy.PrivateKeyPassphrase = string.Empty;
            copy.S3CredentialTarget = string.Empty;
            copy.S3AccessKeyId = string.Empty;
            copy.S3SecretAccessKey = string.Empty;
            copy.RememberS3Credentials = false;
            Profiles.Add(copy);
            added++;
        }

        if (added > 0)
        {
            SelectedProfile ??= Profiles.FirstOrDefault();
            SaveProfiles();
            DeleteProfileCommand.NotifyCanExecuteChanged();
        }

        return new ConfigurationMergeResult(added, skipped);
    }

    internal RemoteConnectionProfile SaveProfileForAutomation(RemoteConnectionProfile profile, string? existingName)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var name = (profile.Name ?? string.Empty).Trim();
        if (name.Length is < 1 or > 64 || name.Any(char.IsControl))
            throw new ArgumentException("Profile name must contain 1-64 visible characters.", nameof(profile));

        var target = !string.IsNullOrWhiteSpace(existingName)
            ? Profiles.FirstOrDefault(item => string.Equals(item.Name, existingName.Trim(), StringComparison.OrdinalIgnoreCase))
            : Profiles.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(existingName) && target is null)
            throw new McpException("REMOTE_PROFILE_NOT_FOUND: The profile to update no longer exists.");
        if (Profiles.Any(item => !ReferenceEquals(item, target) && string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new McpException("REMOTE_PROFILE_NAME_EXISTS: Another saved profile already uses this name.");

        if (target is null)
        {
            if (Profiles.Count >= 100) throw new McpException("REMOTE_PROFILE_LIMIT: At most 100 remote profiles can be saved.");
            target = Clone(profile);
            target.Name = name;
            Profiles.Add(target);
        }
        else
        {
            target.Name = name;
            target.Protocol = profile.Protocol;
            target.Host = profile.Host;
            target.Port = profile.Port;
            target.Username = profile.Username;
            target.AcceptUnknownHostKey = profile.AcceptUnknownHostKey;
            target.AuthenticationMode = profile.AuthenticationMode;
            target.PrivateKeyPath = profile.PrivateKeyPath;
            target.S3Region = profile.S3Region;
            target.S3Bucket = profile.S3Bucket;
            if (profile.Protocol != RemoteProtocol.S3)
            {
                target.S3CredentialTarget = string.Empty;
                target.RememberS3Credentials = false;
            }
        }

        SelectedProfile = target;
        SaveProfiles();
        DeleteProfileCommand.NotifyCanExecuteChanged();
        return target;
    }

    internal RemoteConnectionProfile DeleteProfileForAutomation(string name)
    {
        var profile = Profiles.FirstOrDefault(item => string.Equals(item.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new McpException("REMOTE_PROFILE_NOT_FOUND: The saved remote profile no longer exists.");
        RemoveProfile(profile);
        return profile;
    }

    internal bool IsProfileOpenForAutomation(string name) =>
        _profileSources.Values.Any(profile => string.Equals(profile.Name, name, StringComparison.OrdinalIgnoreCase));

    public void RemoveProfile(RemoteConnectionProfile profile)
    {
        if (!Profiles.Remove(profile)) return;
        _profileTabs.Remove(profile);
        DeleteS3Credential(profile);
        SelectedProfile = Profiles.FirstOrDefault();
        SaveProfiles();
    }

    public void AddSshKey(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || SshKeys.Contains(path, StringComparer.OrdinalIgnoreCase)) return;
        SshKeys.Add(path);
        SaveSshKeys();
    }

    public void RemoveSshKey(string? path)
    {
        if (path is null) return;
        SshKeys.Remove(path);
        SaveSshKeys();
    }

    private void SelectSession(RemoteWorkspaceViewModel? session)
    {
        if (session is null) return;
        IsLocalShellFullscreen = false;
        SelectedDocument = null;
        SelectedSession = session;
        IsManagerView = false;
        Status = $"{session.DisplayTitle} · {session.ConnectionStatus}";
    }

    private void SelectLocalShell(LocalShellViewModel? shell)
    {
        if (shell is null || !LocalShells.Contains(shell)) return;
        IsLocalShellFullscreen = false;
        SelectedDesktop = null;
        SelectedS3 = null;
        SelectedDocument = null;
        SelectedSession = null;
        SelectedLocalShell = shell;
        IsManagerView = false;
        OnPropertyChanged(nameof(IsLocalShellSelected));
        OnPropertyChanged(nameof(IsRemoteSessionSelected));
        NotifyFullscreenLayout();
    }

    public async Task OpenProfileAsync(RemoteConnectionProfile profile)
    {
        SelectedProfile = profile;
        await OpenProfileAsync();
    }

    public async Task OpenProfileInNewTabAsync(RemoteConnectionProfile profile, bool saveProfiles = true, bool bindProfile = true)
    {
        if (saveProfiles) SaveProfiles();
        if (profile.Protocol == RemoteProtocol.S3) { await OpenS3BrowserAsync(profile); return; }
        if (profile.Protocol is RemoteProtocol.Rdp or RemoteProtocol.Vnc) { OpenDesktop(profile, bindProfile); return; }
        IsLocalShellFullscreen = false;
        var session = CreateSession(profile);
        Sessions.Add(session);
        if (bindProfile) BindProfileTab(session);
        SelectedDocument = null;
        SelectedSession = session;
        OnPropertyChanged(nameof(HasSessions));
        DeleteProfileCommand.NotifyCanExecuteChanged();
        IsManagerView = false;
        Status = $"正在连接 {session.DisplayTitle}";

        // Keep the tab visible while the handshake runs. It displays connection
        // details and errors until the remote terminal is ready.
        await session.ConnectCommand.ExecuteAsync(null);
        if (ReferenceEquals(ActiveTab, session) && Sessions.Contains(session))
            Status = session.IsWorkspaceReady ? $"已连接 {session.DisplayTitle}" : $"连接失败：{session.LastError}";
    }

    internal async Task<DesktopSessionViewModel> OpenDesktopProfileForAutomationAsync(string profileName, CancellationToken cancellationToken)
    {
        var matches = Profiles.Where(item => string.Equals(item.Name, profileName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0) throw new ArgumentException($"远程连接配置“{profileName}”不存在。");
        if (matches.Length > 1) throw new ArgumentException($"远程连接配置名称“{profileName}”不唯一，请先在 EmbedDesk 中重命名。");
        var profile = matches[0];
        if (profile.Protocol != RemoteProtocol.Vnc)
            throw new NotSupportedException("当前桌面自动化仅支持 VNC。RDP 截图和输入尚未启用。");
        var existing = DesktopSessions.FirstOrDefault(session => !session.IsDisposed && session.IsConnected
            && session.AutomationSession is not null
            && string.Equals(session.Profile.Name, profileName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) return existing;
        cancellationToken.ThrowIfCancellationRequested();
        OpenDesktop(profile);
        var opened = SelectedDesktop ?? throw new InvalidOperationException("VNC 标签未能创建。");
        var deadline = Environment.TickCount64 + 30_000;
        while (Environment.TickCount64 < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (opened.IsDisposed) throw new InvalidOperationException("DESKTOP_SESSION_CLOSED: VNC 标签已关闭。");
            if (opened.IsConnected && opened.AutomationSession is not null) return opened;
            if (opened.ConnectionStatus == "连接失败") throw new InvalidOperationException(opened.Message);
            await Task.Delay(50, cancellationToken);
        }
        throw new TimeoutException("VNC 桌面连接或首帧准备超时。");
    }
    internal async Task<RemoteWorkspaceViewModel> OpenProfileForAutomationAsync(string profileName, CancellationToken cancellationToken)
    {
        var matches = Profiles.Where(item => string.Equals(item.Name, profileName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0) throw new ArgumentException($"远程连接配置“{profileName}”不存在。");
        if (matches.Length > 1) throw new ArgumentException($"远程连接配置名称“{profileName}”不唯一，请先在 EmbedDesk 中重命名。");
        var profile = matches[0];
        if (profile.Protocol is not (RemoteProtocol.Ssh or RemoteProtocol.Telnet))
            throw new NotSupportedException("终端自动化仅支持 SSH 和 Telnet 配置。");
        if (profile.AuthenticationMode == RemoteAuthenticationMode.Password && string.IsNullOrEmpty(profile.Password))
            throw new InvalidOperationException("该 SSH 配置没有保存密码。请先在 EmbedDesk 中手动连接并输入凭据，或改用可用的私钥配置。");
        var existing = Sessions.FirstOrDefault(session => session.IsConnected
            && string.Equals(session.Profile.Name, profileName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) return existing;
        cancellationToken.ThrowIfCancellationRequested();
        await OpenProfileInNewTabAsync(profile, saveProfiles: false, bindProfile: true);
        var opened = SelectedSession;
        if (opened is null || !Sessions.Contains(opened) || !opened.IsConnected)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(opened?.LastError) ? "远程终端连接未完成。" : opened.LastError);
        return opened;
    }

    internal async Task CloseSessionForAutomationAsync(RemoteWorkspaceViewModel session)
    {
        if (!Sessions.Contains(session)) return;
        await CloseSessionAsync(session);
    }
    public async Task OpenOrReconnectProfileAsync(RemoteConnectionProfile profile)
    {
        var tab = _profileTabs.GetValueOrDefault(profile)
            ?? _profileTabs.FirstOrDefault(pair => SameConnection(pair.Key, profile)).Value;
        if (tab is null || TabProfile(tab)?.Protocol != profile.Protocol || profile.Protocol == RemoteProtocol.S3
            || tab is RemoteWorkspaceViewModel { IsConnected: true } or DesktopSessionViewModel { IsConnected: true })
        {
            await OpenProfileInNewTabAsync(profile);
            return;
        }

        SelectTab(tab);
        if (tab is RemoteWorkspaceViewModel session)
        {
            if (!session.ConnectCommand.CanExecute(null)) return;
            UpdateConnectionProfile(session.Profile, profile);
            Status = $"正在重新连接 {session.DisplayTitle}";
            await session.ConnectCommand.ExecuteAsync(null);
            if (ReferenceEquals(ActiveTab, session) && Sessions.Contains(session))
                Status = session.IsConnected ? $"已连接 {session.DisplayTitle}"
                    : string.IsNullOrWhiteSpace(session.LastError) ? $"已断开 {session.DisplayTitle}" : $"连接失败：{session.LastError}";
        }
        else if (tab is DesktopSessionViewModel desktop && !desktop.IsConnected && desktop.ReconnectCommand.CanExecute(null))
        {
            UpdateConnectionProfile(desktop.Profile, profile);
            desktop.ReconnectCommand.Execute(null);
        }
    }

    private void BindProfileTab(object tab)
    {
        var profile = _profileSources[tab];
        // Only this tab is reopened from the connection list. Do not search old
        // matching tabs after the binding is replaced or its tab is closed.
        foreach (var previous in _profileTabs.Keys.Where(key => ReferenceEquals(key, profile) || SameConnection(key, profile)).ToArray())
            _profileTabs.Remove(previous);
        _profileTabs[profile] = tab;
        SaveWorkspaceState();
    }

    private static bool SameConnection(RemoteConnectionProfile first, RemoteConnectionProfile second) =>
        first.Protocol == second.Protocol && first.Name == second.Name
        && string.Equals(first.Host, second.Host, StringComparison.OrdinalIgnoreCase)
        && first.Port == second.Port && first.Username == second.Username
        && first.AuthenticationMode == second.AuthenticationMode
        && string.Equals(first.PrivateKeyPath, second.PrivateKeyPath, StringComparison.OrdinalIgnoreCase);

    private static void UpdateConnectionProfile(RemoteConnectionProfile target, RemoteConnectionProfile source)
    {
        target.Name = source.Name;
        target.Protocol = source.Protocol;
        target.Host = source.Host;
        target.Port = source.Port;
        target.Username = source.Username;
        target.Password = source.Password;
        target.AcceptUnknownHostKey = source.AcceptUnknownHostKey;
        target.AuthenticationMode = source.AuthenticationMode;
        target.PrivateKeyPath = source.PrivateKeyPath;
        target.PrivateKeyPassphrase = source.PrivateKeyPassphrase;
    }

    private void DeleteProfile()
    {
        if (SelectedProfile is null) return;
        var index = Profiles.IndexOf(SelectedProfile);
        _profileTabs.Remove(SelectedProfile);
        DeleteS3Credential(SelectedProfile);
        Profiles.Remove(SelectedProfile);
        SelectedProfile = Profiles.Count == 0 ? null : Profiles[Math.Min(index, Profiles.Count - 1)];
        SaveProfiles();
    }

    private static void DeleteS3Credential(RemoteConnectionProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.S3CredentialTarget)) return;
        try { S3CredentialStore.Delete(profile.S3CredentialTarget); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private void SaveProfiles()
    {
        try
        {
            var directory = Path.GetDirectoryName(_profilePath)!;
            Directory.CreateDirectory(directory);
            var records = Profiles.Select(profile => new PersistedProfile
            {
                Name = profile.Name,
                Protocol = profile.Protocol,
                Host = profile.Host,
                Port = profile.Port,
                Username = profile.Username,
                AcceptUnknownHostKey = profile.AcceptUnknownHostKey,
                AuthenticationMode = profile.AuthenticationMode,
                PrivateKeyPath = profile.PrivateKeyPath,
                S3CredentialTarget = profile.RememberS3Credentials ? profile.S3CredentialTarget : string.Empty,
                S3Region = profile.S3Region,
                S3Bucket = profile.S3Bucket,
                RememberS3Credentials = profile.RememberS3Credentials
            }).ToArray();
            var temporaryPath = _profilePath + ".tmp";
            try
            {
                File.WriteAllText(temporaryPath, JsonSerializer.Serialize(records, IndentedJsonOptions));
                if (File.Exists(_profilePath)) File.Replace(temporaryPath, _profilePath, null);
                else File.Move(temporaryPath, _profilePath);
            }
            finally
            {
                try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            Status = $"已保存 {records.Length} 个连接配置";
        }
        catch (IOException ex) { Status = $"保存连接配置失败：{ex.Message}"; }
    }

    private async Task CloseSessionAsync(RemoteWorkspaceViewModel? session)
    {
        if (session is null || !Sessions.Contains(session)) return;
        // Cancel and join file operations before removing their tabs. Waiting for
        // a save before cancellation could hang forever after a connection loss.
        Exception? closeError = null;
        try { await session.DisposeAsync(); }
        catch (Exception ex) { closeError = ex; }
        foreach (var document in Documents.Where(document => document.Owner == session).ToArray()) CloseDocument(document);
        Sessions.Remove(session);
        if (ReferenceEquals(SelectedSession, session)) SelectedSession = Sessions.LastOrDefault();
        OnPropertyChanged(nameof(HasSessions));
        if (Sessions.Count == 0) IsManagerView = true;
        DeleteProfileCommand.NotifyCanExecuteChanged();
        Status = closeError is not null ? $"会话已关闭，资源清理失败：{closeError.Message}"
            : Sessions.Count == 0 ? "选择一个连接配置开始远程会话" : "会话已关闭";
    }

    private RemoteWorkspaceViewModel CreateSession(RemoteConnectionProfile profile)
    {
        var session = new RemoteWorkspaceViewModel(_service, Clone(profile), _log);
        _profileSources[session] = profile;
        session.DocumentOpened += (_, document) =>
        {
            if (!Documents.Contains(document)) Documents.Add(document);
            SelectedDocument = document;
        };
        return session;
    }

    public void CloseDocument(RemoteFileDocumentViewModel document)
    {
        if (document.IsSaving) return;
        var wasActive = ReferenceEquals(ActiveTab, document);
        Documents.Remove(document);
        document.Owner.CloseDocument(document);
        if (SelectedDocument == document) SelectedDocument = null;
        if (wasActive && Sessions.Contains(document.Owner)) SelectSession(document.Owner);
    }

    private IReadOnlyList<RemoteConnectionProfile> LoadProfiles()
    {
        try
        {
            if (!File.Exists(_profilePath)) return [];
            var records = JsonSerializer.Deserialize<PersistedProfile[]>(File.ReadAllText(_profilePath)) ?? [];
            return records.Where(record => record.Protocol == RemoteProtocol.S3 || !string.IsNullOrWhiteSpace(record.Host)).Select(record => new RemoteConnectionProfile
            {
                Name = string.IsNullOrWhiteSpace(record.Name) ? record.Host : record.Name,
                Protocol = record.Protocol,
                Host = record.Host,
                Port = record.Port is > 0 and <= 65535 ? record.Port : RemoteProfileEditorViewModel.DefaultPort(record.Protocol),
                Username = record.Username,
                AcceptUnknownHostKey = record.AcceptUnknownHostKey,
                AuthenticationMode = record.AuthenticationMode,
                PrivateKeyPath = record.PrivateKeyPath,
                S3CredentialTarget = record.RememberS3Credentials ? record.S3CredentialTarget : string.Empty,
                S3Region = string.IsNullOrWhiteSpace(record.S3Region) ? "us-east-1" : record.S3Region,
                S3Bucket = record.S3Bucket,
                RememberS3Credentials = record.RememberS3Credentials
            }).ToArray();
        }
        catch (JsonException) { return []; }
        catch (IOException) { return []; }
    }

    private static RemoteConnectionProfile CreateDefaultProfile() => new() { Name = "本机 Linux", Host = "127.0.0.1", Port = 22, Username = "root" };
    private static RemoteConnectionProfile Clone(RemoteConnectionProfile profile) => new()
    {
        Name = profile.Name,
        Protocol = profile.Protocol,
        Host = profile.Host,
        Port = profile.Port,
        Username = profile.Username,
        Password = profile.Password,
        AcceptUnknownHostKey = profile.AcceptUnknownHostKey,
        AuthenticationMode = profile.AuthenticationMode,
        PrivateKeyPath = profile.PrivateKeyPath,
        PrivateKeyPassphrase = profile.PrivateKeyPassphrase,
        S3CredentialTarget = profile.S3CredentialTarget,
        S3Region = profile.S3Region,
        S3Bucket = profile.S3Bucket,
        RememberS3Credentials = profile.RememberS3Credentials,
        S3AccessKeyId = profile.S3AccessKeyId,
        S3SecretAccessKey = profile.S3SecretAccessKey
    };

    public async ValueTask DisposeAsync()
    {
        SaveWorkspaceState();
        _workspaceState?.Flush();
        _savingStopped = true;
        foreach (var desktop in DesktopSessions.ToArray())
        {
            desktop.PropertyChanged -= DesktopChanged;
            DesktopSessions.Remove(desktop);
            if (SelectedDesktop == desktop) SelectedDesktop = DesktopSessions.LastOrDefault();
            await IgnoreShutdownErrorAsync(desktop.CloseWithViewAsync);
        }
        foreach (var browser in S3Sessions.ToArray()) await IgnoreShutdownErrorAsync(() => CloseS3BrowserAsync(browser));
        foreach (var session in Sessions.ToArray()) await IgnoreShutdownErrorAsync(() => session.DisposeAsync().AsTask());
        foreach (var profile in Profiles) { profile.S3AccessKeyId = string.Empty; profile.S3SecretAccessKey = string.Empty; }
        Documents.Clear();
        SelectedDocument = null;
        Sessions.Clear();
        foreach (var shell in LocalShells.ToArray()) await IgnoreShutdownErrorAsync(() => shell.DisposeAsync().AsTask());
        LocalShells.Clear();
        StopWorkspaceState();
    }

    private async Task IgnoreShutdownErrorAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { _log?.Add("远程", $"退出清理异常：{ex.GetBaseException().Message}", TransportEventKind.Error); }
    }

    private sealed class PersistedProfile
    {
        public string Name { get; set; } = string.Empty;
        public RemoteProtocol Protocol { get; set; }
        public string Host { get; set; } = string.Empty;
        public int Port { get; set; }
        public string Username { get; set; } = string.Empty;
        [JsonIgnore] public string Password { get; set; } = string.Empty;
        public bool AcceptUnknownHostKey { get; set; }
        public RemoteAuthenticationMode AuthenticationMode { get; set; }
        public string PrivateKeyPath { get; set; } = string.Empty;
        public string S3CredentialTarget { get; set; } = string.Empty;
        public string S3Region { get; set; } = "us-east-1";
        public string S3Bucket { get; set; } = string.Empty;
        public bool RememberS3Credentials { get; set; }
    }

    private string KeyPath => Path.Combine(_settingsDirectory, "ssh-keys.json");
    private IReadOnlyList<string> LoadSshKeys()
    {
        try { return File.Exists(KeyPath) ? JsonSerializer.Deserialize<string[]>(File.ReadAllText(KeyPath))?.Where(File.Exists).ToArray() ?? [] : []; }
        catch { return []; }
    }
    private void SaveSshKeys()
    {
        try { Directory.CreateDirectory(Path.GetDirectoryName(KeyPath)!); File.WriteAllText(KeyPath, JsonSerializer.Serialize(SshKeys.ToArray(), IndentedJsonOptions)); } catch { }
    }
}
