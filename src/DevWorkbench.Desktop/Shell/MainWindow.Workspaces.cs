using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DevWorkbench.Client;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class MainWindow
{
    private async void Browse(object sender, RoutedEventArgs e) => await BrowseWorkspaceAsync();

    internal async Task BrowseWorkspaceAsync()
    {
        var picker = new WorkbenchPathPicker(WorkbenchPathPicker.Mode.Folder) { Title = UiText.Get("选择工作区目录") };
        if (_workspace is { Availability: WorkspaceAvailability.Available } workspace)
            picker.InitialDirectory = workspace.Path;
        if (picker.ShowDialog(this) == true)
            await SwitchWorkspaceAsync(token => Client.OpenWorkspaceAsync(picker.FolderName, token));
    }

    private async void Reopen(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: Guid id })
            await ReopenWorkspaceAsync(id);
    }

    private Task ReopenWorkspaceAsync(Guid id) => SwitchWorkspaceAsync(async token =>
        await Client.ReopenWorkspaceAsync(id, token) ?? throw new TaskHostException("workspace_not_found", UiText.Get("找不到所选工作区。")));

    private async Task SwitchWorkspaceAsync(Func<CancellationToken, Task<WorkspaceRecord>> open)
    {
        if (Vcs.IsWriting)
        {
            ShowNotice(UiText.Get("请等待仓库写入结束后再切换工作区。"));
            return;
        }
        // Invalidate outstanding reads as soon as the user chooses another workspace.
        // The gate preserves the order of mutations and only the latest choice may update the view.
        var version = ++_workspaceVersion;
        _activationRefresh.Stop();
        _switching = true;
        ShowNotice();
        Vcs.ShowWorkspace(null);
        AiReview.ShowWorkspace(null);
        CodeReport.ShowWorkspace(null, _reports);
        UpdateControls();

        try
        {
            await RunAsync(async token =>
            {
                var workspace = await open(token);
                if (!IsCurrent(version))
                    return;
                _workspace = workspace;
                _switching = false;
                ShowWorkspace();
                try
                {
                    _session.Preferences.RememberSelection(workspace.Id);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    ShowNotice(UiText.Format("无法保存当前工作区，重开应用时可能需要重新选择。{0}", error.Message));
                }
                await LoadRecentAsync(version, token);
            }, version);
        }
        finally
        {
            if (IsCurrent(version))
            {
                _switching = false;
                ShowWorkspace();
                UpdateControls();
            }
        }
    }

    private async void Refresh(object sender, RoutedEventArgs e) => await RefreshWorkspaceAsync();

    private async void HandleWindowShortcut(object sender, KeyEventArgs e)
    {
        if (HandleOpenInShortcut(e))
            return;

        if (e.Key != Key.F5 || Keyboard.Modifiers != ModifierKeys.None || !RefreshButton.IsEnabled)
            return;
        e.Handled = true;
        if (!e.IsRepeat)
            await RefreshWorkspaceAsync();
    }

    private void ApplicationDeactivated(object? sender, EventArgs e) =>
        _applicationDeactivatedAt = Stopwatch.GetTimestamp();

    private void RefreshOnActivation(object? sender, EventArgs e)
    {
        _activationRefresh.Stop();
        var leftAt = _applicationDeactivatedAt;
        _applicationDeactivatedAt = null;
        if (leftAt is not { } start || Stopwatch.GetElapsedTime(start) < MinimumTimeAway || !CanRefreshOnActivation)
            return;

        _activationRefresh.Start();
    }

    private bool CanRefreshOnActivation => !_closed && !_closing && IsActive && IsVisible && WindowState != WindowState.Minimized
        && _host is not null && !_connecting && !_switching && !_creatingRepository && !_refreshingWorkspace
        && _workspace is { Availability: WorkspaceAvailability.Available }
        && ReferenceEquals(Navigation.SelectedItem, VcsTab);

    private void RefreshWhenActive(object? sender, EventArgs e)
    {
        _activationRefresh.Stop();
        if (CanRefreshOnActivation)
            Vcs.TryRefreshWhenIdle(automatic: true);
    }

    private async Task RefreshWorkspaceAsync()
    {
        if (_refreshingWorkspace)
            return;
        _refreshingWorkspace = true;
        _activationRefresh.Stop();
        ShowNotice();
        var version = _workspaceVersion;
        try
        {
            await RunAsync(async token =>
            {
                await CheckHostAsync(version, token);
                await LoadRecentAsync(version, token);
                if (IsCurrent(version) && ReferenceEquals(Navigation.SelectedItem, VcsTab))
                    Vcs.ShowWorkspace(_workspace, refresh: true);
            }, version);
        }
        finally
        {
            _refreshingWorkspace = false;
        }
    }

    private async Task LoadRecentAsync(long version, CancellationToken token)
    {
        var history = await Client.ListRecentWorkspacesAsync(token);
        if (!IsCurrent(version))
            return;
        var recent = history.Where(item => item.Availability != WorkspaceAvailability.Missing).ToArray();
        RecentMenu.Items.Clear();
        _workspaceNames = new(recent.Select(item => item.Path));
        foreach (var item in recent)
        {
            var status = item.Availability == WorkspaceAvailability.Available ? "" : $"（{AvailabilityLabel(item.Availability)}）";
            var fullLabel = item.Path + status;
            var entry = new MenuItem
            {
                Header = new TextBlock
                {
                    Text = _workspaceNames[item.Path] + status,
                    MaxWidth = 360,
                    TextTrimming = TextTrimming.CharacterEllipsis
                },
                ToolTip = fullLabel,
                Tag = item.Id,
                FontWeight = item.Id == _workspace?.Id ? FontWeights.SemiBold : FontWeights.Normal
            };
            System.Windows.Automation.AutomationProperties.SetName(entry, fullLabel);
            entry.Click += Reopen;
            RecentMenu.Items.Add(entry);
        }
        if (!_switching && _workspace is { } active)
        {
            var refreshed = history.FirstOrDefault(item => item.Id == active.Id)
                ?? await Client.InspectWorkspaceAsync(active.Id, token);
            if (!IsCurrent(version) || _switching || _workspace?.Id != active.Id) return;
            _workspace = refreshed;
        }
        if (!_switching)
            ShowWorkspace();
    }

    private void UpdateWorkspaceLabel()
    {
        WorkspaceMenu.ToolTip = _workspace?.Path;
        WorkspaceMenuLabel.Text = _workspace is { } workspace
            ? UiText.Format("工作区 · {0}", _workspaceNames[workspace.Path])
            : UiText.Get("工作区");
    }

    private void ShowWorkspace()
    {
        UpdateWorkspaceLabel();
        SyncScanDepthMenu();
        AiReview.ShowWorkspace(_workspace is { Availability: WorkspaceAvailability.Available } ? _workspace.Path : null);
        if (ReferenceEquals(Navigation.SelectedItem, VcsTab))
            Vcs.ShowWorkspace(_workspace);
        else if (ReferenceEquals(Navigation.SelectedItem, CodeReportTab))
            CodeReport.ShowWorkspace(_workspace, _reports);
    }

    internal static string AvailabilityLabel(WorkspaceAvailability state) => state switch
    {
        WorkspaceAvailability.Available => UiText.Get("可用"),
        WorkspaceAvailability.Missing => UiText.Get("目录缺失"),
        WorkspaceAvailability.Replaced => UiText.Get("目录已被替换"),
        WorkspaceAvailability.Inaccessible => UiText.Get("目录无法访问"),
        _ => state.ToString()
    };
}
