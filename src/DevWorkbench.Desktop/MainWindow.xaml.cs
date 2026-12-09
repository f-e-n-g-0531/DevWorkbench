using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DevWorkbench.Client;
using DevWorkbench.Core;
using Microsoft.Win32;

namespace DevWorkbench.Desktop;

public partial class MainWindow : Window
{
    private readonly DesktopSession _session;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _operations = new(1);
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(2) };
    private HostInfo? _host;
    private WorkspaceRecord? _workspace;
    private long _workspaceVersion;
    private bool _switching;
    private bool _connecting;
    private bool _closed;
    private bool _creatingRepository;
    private bool _restoreMaximized;

    internal MainWindow(DesktopSession session)
    {
        _session = session;
        InitializeComponent();
        var layout = session.ReadWindowLayout();
        var bounds = layout is { IsValid: true }
            ? layout.FitToDisplay(MinWidth, MinHeight)
            : WindowLayout.CenterOnPrimaryDisplay(Width, Height, MinWidth, MinHeight);
        Left = bounds.X;
        Top = bounds.Y;
        Width = bounds.Width;
        Height = bounds.Height;
        if (layout is { IsValid: true, Maximized: true })
            WindowState = WindowState.Maximized;
        Vcs.Attach(session);
        UpdateControls();
        _poll.Tick += Poll;
    }

    private TaskHostClient Client => _session.Client;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await ConnectAsync();
        if (!_closed)
            _poll.Start();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (Vcs.IsWriting || _creatingRepository)
        {
            e.Cancel = true;
            StatusText.Text = "版本控制操作仍在进行。";
            return;
        }

        var bounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, ActualWidth, ActualHeight)
            : RestoreBounds;
        var layout = new WindowLayout(bounds.Left, bounds.Top, bounds.Width, bounds.Height, _restoreMaximized);
        if (!layout.IsValid)
            return;
        try
        {
            _session.RememberWindowLayout(layout);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not save window layout: {0}", error.Message);
        }
    }

    protected override void OnStateChanged(EventArgs e)
    {
        if (WindowState != WindowState.Minimized)
            _restoreMaximized = WindowState == WindowState.Maximized;
        base.OnStateChanged(e);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _poll.Stop();
        Vcs.Close();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private void Navigate(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, Navigation) && ReferenceEquals(Navigation.SelectedItem, VcsTab))
            Vcs?.ShowWorkspace(_switching ? null : _workspace);
    }

    private async void Reconnect(object sender, RoutedEventArgs e) => await ConnectAsync();

    private async Task ConnectAsync()
    {
        if (_connecting)
            return;

        _connecting = true;
        ConnectionText.Text = "正在连接…";
        UpdateControls();
        try
        {
            await RunAsync(async token =>
            {
                _host = await _session.ConnectAsync(token);
                ConnectionText.Text = "宿主已连接";
                StatusText.Text = "已连接本地任务宿主。";
                var id = _workspace?.Id;
                try
                {
                    id ??= _session.ReadSelection();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    StatusText.Text = $"无法读取上次的工作区。{error.Message}";
                }
                if (id is Guid saved)
                {
                    _workspace = await Client.ReopenWorkspaceAsync(saved, token);
                    if (_workspace is null)
                        StatusText.Text = $"找不到上次的工作区（{saved:D}）。";
                }
                ShowWorkspace();
                await LoadRecentAsync(_workspaceVersion, token);
            }, timeout: TimeSpan.FromSeconds(25));
        }
        finally
        {
            _connecting = false;
            if (!_closed)
            {
                if (_host is null)
                    ConnectionText.Text = "宿主未连接";
                UpdateControls();
            }
        }
    }

    private async void Browse(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "选择工作区目录" };
        if (_workspace is { Availability: WorkspaceAvailability.Available } workspace)
            picker.InitialDirectory = workspace.Path;
        if (picker.ShowDialog(this) == true)
            await SwitchWorkspaceAsync(token => Client.OpenWorkspaceAsync(picker.FolderName, token));
    }

    private async void CreateRepository(object sender, RoutedEventArgs e)
    {
        if (_creatingRepository || Vcs.IsWriting)
            return;
        var clone = ReferenceEquals(sender, CloneRepository);
        string? source = null;
        if (clone)
        {
            var dialog = new GitActionDialog("克隆 Git 仓库", "", null, null, "仓库地址", null, null, inputRequired: true)
                { Owner = this };
            if (dialog.ShowDialog() != true)
                return;
            source = dialog.Input;
        }
        var picker = new OpenFolderDialog { Title = clone ? "选择克隆目标的空目录" : "选择 Git 仓库目录" };
        if (_workspace is { Availability: WorkspaceAvailability.Available } current)
            picker.InitialDirectory = current.Path;
        if (picker.ShowDialog(this) != true)
            return;

        _creatingRepository = true;
        UpdateControls();
        StatusText.Text = clone ? "正在克隆 Git 仓库…" : "正在初始化 Git 仓库…";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            await VcsReader.CreateGitRepositoryAsync(picker.FolderName, source, timeout.Token);
            await SwitchWorkspaceAsync(token => Client.OpenWorkspaceAsync(picker.FolderName, token));
            Navigation.SelectedItem = VcsTab;
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Git 操作超时。请核对目标目录。";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
        {
            StatusText.Text = error.Message;
        }
        finally
        {
            _creatingRepository = false;
            UpdateControls();
        }
    }

    private async void Reopen(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: Guid id })
        {
            await SwitchWorkspaceAsync(async token => await Client.ReopenWorkspaceAsync(id, token)
                ?? throw new TaskHostException("workspace_not_found", $"找不到工作区（{id:D}）。"));
        }
    }

    private async void QuickOpen(object sender, RoutedEventArgs e) => await ShowWorkspacePickerAsync();

    internal async Task ShowWorkspacePickerAsync()
    {
        WorkspaceRecord[]? workspaces = null;
        var version = _workspaceVersion;
        await RunAsync(async token => workspaces = await Client.ListRecentWorkspacesAsync(token), version);
        if (!IsCurrent(version) || workspaces is null)
            return;
        var dialog = new WorkspacePickerWindow(workspaces, _session) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Selected is { } selected)
            await SwitchWorkspaceAsync(async token => await Client.ReopenWorkspaceAsync(selected.Id, token)
                ?? throw new TaskHostException("workspace_not_found", $"找不到工作区（{selected.Id:D}）。"));
    }

    private async Task SwitchWorkspaceAsync(Func<CancellationToken, Task<WorkspaceRecord>> open)
    {
        // Invalidate outstanding reads as soon as the user chooses another workspace.
        // The gate preserves the order of mutations and only the latest choice may update the view.
        var version = ++_workspaceVersion;
        _switching = true;
        WorkspacePath.Text = "正在切换工作区…";
        WorkspaceAvailabilityText.Text = "";
        WorkspaceId.Text = "";
        Vcs.ShowWorkspace(null);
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
                StatusText.Text = "已切换工作区。";
                try
                {
                    _session.RememberSelection(workspace.Id);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    StatusText.Text = $"无法保存当前工作区的 ID。{error.Message}";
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

    private async void Refresh(object sender, RoutedEventArgs e)
    {
        var version = _workspaceVersion;
        await RunAsync(async token =>
        {
            await CheckHostAsync(version, token);
            await LoadRecentAsync(version, token);
            if (IsCurrent(version))
            {
                StatusText.Text = "已刷新工作区。";
                if (ReferenceEquals(Navigation.SelectedItem, VcsTab))
                    Vcs.ShowWorkspace(_workspace, refresh: true);
            }
        }, version);
    }

    private async void Poll(object? sender, EventArgs e)
    {
        if (_host is null || _switching || _operations.CurrentCount == 0 || !IsVisible
            || WindowState == WindowState.Minimized)
            return;

        var version = _workspaceVersion;
        await RunAsync(token => CheckHostAsync(version, token), version);
    }

    private async Task CheckHostAsync(long version, CancellationToken token)
    {
        var host = await Client.PingAsync(token);
        if (!IsCurrent(version))
            return;
        if (host.InstanceId != _host?.InstanceId)
            StatusText.Text = "本地宿主已重启。";
        _host = host;
    }

    private async Task LoadRecentAsync(long version, CancellationToken token)
    {
        var recent = await Client.ListRecentWorkspacesAsync(token);
        if (!IsCurrent(version))
            return;
        RecentMenu.Items.Clear();
        foreach (var item in recent)
        {
            var label = item.Availability == WorkspaceAvailability.Available
                ? item.Path
                : $"{item.Path}（{AvailabilityLabel(item.Availability)}）";
            var entry = new MenuItem { Header = label, Tag = item.Id };
            entry.Click += Reopen;
            RecentMenu.Items.Add(entry);
        }
        if (!_switching && recent.FirstOrDefault(item => item.Id == _workspace?.Id) is { } refreshed)
        {
            _workspace = refreshed;
            ShowWorkspace();
        }
    }

    private async Task RunAsync(Func<CancellationToken, Task> operation, long? version = null,
        TimeSpan? timeout = null)
    {
        if (_closed)
            return;
        var lifetime = _lifetime.Token;
        try
        {
            await _operations.WaitAsync(lifetime);
            try
            {
                if (!IsCurrent(version) || (version.HasValue && _host is null))
                    return;
                using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                request.CancelAfter(timeout ?? TimeSpan.FromSeconds(10));
                await operation(request.Token);
            }
            finally
            {
                _operations.Release();
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException
            or TaskHostException or Win32Exception or UnauthorizedAccessException or InvalidOperationException)
        {
            if (!IsCurrent(version))
                return;
            var disconnected = error is TimeoutException or OperationCanceledException or IOException;
            if (disconnected || error is TaskHostException { Code: "protocol_mismatch" })
            {
                _host = null;
                ConnectionText.Text = "宿主未连接";
            }
            StatusText.Text = error switch
            {
                TaskHostException { Code: "workspace_missing" } => "所选目录已缺失。",
                TaskHostException { Code: "workspace_inaccessible" } => $"无法访问所选目录。{error.Message}",
                OperationCanceledException => "等待操作响应超时。",
                _ => error.Message
            };
        }
        finally
        {
            if (!_closed)
                UpdateControls();
        }
    }

    private bool IsCurrent(long? version) => !_closed && (!version.HasValue || version == _workspaceVersion);

    private void ShowWorkspace()
    {
        WorkspacePath.Text = _workspace?.Path ?? "未打开工作区";
        WorkspaceAvailabilityText.Text = _workspace is { } workspace ? AvailabilityLabel(workspace.Availability) : "";
        WorkspaceId.Text = _workspace?.Id.ToString("D") ?? "";
        if (ReferenceEquals(Navigation.SelectedItem, VcsTab))
            Vcs.ShowWorkspace(_workspace);
    }

    private void UpdateControls()
    {
        var connected = _host is not null && !_connecting;
        ReconnectButton.IsEnabled = !_connecting && _host is null;
        BrowseButton.IsEnabled = connected && !_creatingRepository;
        RepositoryMenu.IsEnabled = connected && !_switching && !_creatingRepository;
        QuickOpenWorkspace.IsEnabled = connected && !_switching && !_creatingRepository;
        RefreshButton.IsEnabled = connected && !_switching && !_creatingRepository;
        RecentMenu.IsEnabled = connected && !_creatingRepository && RecentMenu.HasItems;
    }

    private static string AvailabilityLabel(WorkspaceAvailability state) => state switch
    {
        WorkspaceAvailability.Available => "可用",
        WorkspaceAvailability.Missing => "目录缺失",
        WorkspaceAvailability.Replaced => "目录已被替换",
        WorkspaceAvailability.Inaccessible => "目录无法访问",
        _ => state.ToString()
    };
}
