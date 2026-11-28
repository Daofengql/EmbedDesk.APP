using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using EmbedDesk.Core.Models;

namespace EmbedDesk.App.ViewModels;

public sealed partial class RemoteDebugWorkspaceViewModel
{
    private WorkspaceStateStore? _workspaceState;
    private readonly HashSet<object> _trackedTabs = [];
    private bool _ownsWorkspaceState, _restoringTabs, _savingStopped;

    private void InitializeWorkspaceState(WorkspaceStateStore? store, LocalShellStartupOptions? startup)
    {
        _workspaceState = store ?? new WorkspaceStateStore(_settingsDirectory);
        _ownsWorkspaceState = store is null;
        _restoringTabs = true;
        var state = _workspaceState.Snapshot();
        var restored = new List<object>();
        foreach (var saved in state.RemoteTabs ?? [])
        {
            if (saved is null) continue;
            try
            {
                object tab;
                if (saved.IsLocalShell)
                {
                    var directory = Directory.Exists(saved.Directory) ? saved.Directory : null;
                    tab = AddLocalShell(directory, autoStart: false);
                }
                else if (saved.Profile is { } profile && Enum.IsDefined(profile.Protocol)
                    && (profile.Protocol == RemoteProtocol.S3 || !string.IsNullOrWhiteSpace(profile.Host) && profile.Port is > 0 and <= 65535))
                {
                    var connection = profile.Restore();
                    if (profile.Protocol is RemoteProtocol.Ssh or RemoteProtocol.Telnet)
                    {
                        var session = CreateSession(connection);
                        session.IsDirectoryPaneExpanded = saved.IsDirectoryPaneExpanded;
                        Sessions.Add(session);
                        tab = session;
                    }
                    else if (profile.Protocol is RemoteProtocol.Rdp or RemoteProtocol.Vnc)
                    {
                        var desktop = new DesktopSessionViewModel(connection, autoConnect: false);
                        desktop.PropertyChanged += DesktopChanged;
                        DesktopSessions.Add(desktop);
                        tab = desktop;
                    }
                    else
                    {
                        var browser = new S3BrowserViewModel(connection);
                        browser.PropertyChanged += S3BrowserChanged;
                        S3Sessions.Add(browser);
                        tab = browser;
                    }
                }
                else continue;
                if (tab is RemoteWorkspaceViewModel or DesktopSessionViewModel && TabProfile(tab) is { } tabProfile)
                {
                    _profileSources[tab] = Profiles.FirstOrDefault(savedProfile => SameConnection(savedProfile, tabProfile)) ?? tabProfile;
                    if (saved.IsProfileLinked != false) BindProfileTab(tab);
                }
                ((IRemoteTabViewModel)tab).CustomTitle = saved.CustomTitle;
                restored.Add(tab);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { Status = "部分标签参数不可用，请检查连接设置。"; }
        }
        for (var index = 0; index < restored.Count; index++) Tabs.Move(Tabs.IndexOf(restored[index]), index);
        if (restored.Count > 0) SelectTab(restored[Math.Clamp(state.RemoteSelectedIndex, 0, restored.Count - 1)]);
        if (startup?.Directories is { Count: > 0 } directories)
            foreach (var directory in directories) AddLocalShell(directory);
        else if (state.RemoteTabs is null) AddLocalShell();
        _restoringTabs = false;
        Tabs.CollectionChanged += WorkspaceTabsChanged;
        PropertyChanged += WorkspaceSelectionChanged;
        TrackWorkspaceTabs();
    }

    private static RemoteConnectionProfile? TabProfile(object tab) => tab switch
    {
        RemoteWorkspaceViewModel remote => remote.Profile,
        DesktopSessionViewModel desktop => desktop.Profile,
        S3BrowserViewModel s3 => s3.Profile,
        _ => null
    };
    private void TrackWorkspaceTabs()
    {
        foreach (var removed in _trackedTabs.Where(tab => !Tabs.Contains(tab)).ToArray()) UntrackTab(removed);
        foreach (var tab in Tabs.Where(tab => tab is IRemoteTabViewModel && tab is not RemoteFileDocumentViewModel))
        {
            if (!_trackedTabs.Add(tab)) continue;
            if (tab is INotifyPropertyChanged notify) notify.PropertyChanged += TabMetadataChanged;
            if (TabProfile(tab) is { } profile) profile.PropertyChanged += ProfileMetadataChanged;
        }
    }
    private void UntrackTab(object tab)
    {
        _trackedTabs.Remove(tab);
        if (tab is INotifyPropertyChanged notify) notify.PropertyChanged -= TabMetadataChanged;
        if (TabProfile(tab) is { } profile) profile.PropertyChanged -= ProfileMetadataChanged;
    }
    private void WorkspaceTabsChanged(object? sender, NotifyCollectionChangedEventArgs e) { TrackWorkspaceTabs(); SaveWorkspaceState(); }
    private void WorkspaceSelectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ActiveTab)) SaveWorkspaceState();
    }
    private void TabMetadataChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IRemoteTabViewModel.CustomTitle) or nameof(RemoteWorkspaceViewModel.IsDirectoryPaneExpanded)) SaveWorkspaceState();
    }
    private void ProfileMetadataChanged(object? sender, PropertyChangedEventArgs e) => SaveWorkspaceState();

    internal void SaveWorkspaceState()
    {
        if (_restoringTabs || _savingStopped || _workspaceState is null) return;
        var tabs = Tabs.Where(tab => tab is LocalShellViewModel or RemoteWorkspaceViewModel or DesktopSessionViewModel or S3BrowserViewModel).ToArray();
        var active = ActiveTab is RemoteFileDocumentViewModel document ? document.Owner : ActiveTab;
        var records = tabs.Select(tab => new RemoteTabState
        {
            IsLocalShell = tab is LocalShellViewModel,
            Directory = (tab as LocalShellViewModel)?.InitialDirectory,
            CustomTitle = ((IRemoteTabViewModel)tab).CustomTitle,
            Profile = TabProfile(tab) is { } profile ? RemoteTabProfile.Capture(profile) : null,
            IsDirectoryPaneExpanded = tab is RemoteWorkspaceViewModel { IsDirectoryPaneExpanded: true },
            IsProfileLinked = tab is RemoteWorkspaceViewModel or DesktopSessionViewModel
                ? _profileSources.TryGetValue(tab, out var source) && _profileTabs.TryGetValue(source, out var linked) && ReferenceEquals(linked, tab)
                : null
        }).ToArray();
        _workspaceState.SaveRemote(records, Array.IndexOf(tabs, active));
    }
    private void StopWorkspaceState()
    {
        Tabs.CollectionChanged -= WorkspaceTabsChanged;
        PropertyChanged -= WorkspaceSelectionChanged;
        foreach (var tab in _trackedTabs.ToArray()) UntrackTab(tab);
        if (_ownsWorkspaceState) _workspaceState?.Dispose();
    }
}
