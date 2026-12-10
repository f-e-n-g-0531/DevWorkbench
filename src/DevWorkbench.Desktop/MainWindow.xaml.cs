using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using DevWorkbench.Client;
using DevWorkbench.Core;
using Microsoft.Win32;

namespace DevWorkbench.Desktop;

public partial class MainWindow : Window
{
    private static readonly TimeSpan ActivationRefreshDelay = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan MinimumActivationRefreshInterval = TimeSpan.FromSeconds(5);
    private VcsOperationLogWindow? _vcsOperationLog;
    private readonly DesktopSession _session;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _operations = new(1);
    private readonly DispatcherTimer _poll = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(15) };
    private readonly DispatcherTimer _activationRefresh = new(DispatcherPriority.Background);
    private long? _lastRepositoryRefresh;
    private HostInfo? _host;
    private WorkspaceRecord? _workspace;
    private long _workspaceVersion;
    private bool _switching;
    private bool _connecting;
    private bool _closing;
    private bool _allowClose;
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
        Vcs.RepositoryMenuChanged += UpdateRepositoryMenus;
        UpdateRepositoryMenus();
        UpdateControls();
        _poll.Tick += Poll;
        _activationRefresh.Tick += RefreshWhenActive;
    }

    private TaskHostClient Client => _session.Client;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await ConnectAsync();
        if (!_closed)
            _poll.Start();
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!CanRestartForUpdate)
        {
            e.Cancel = true;
            ShowNotice("版本控制操作仍在进行。");
            return;
        }

        if (!_allowClose)
        {
            e.Cancel = true;
            if (_closing)
                return;

            _closing = true;
            IsEnabled = false;
            _activationRefresh.Stop();
            ShowNotice("正在退出任务宿主…");
            // Finish the canceled closing event before requesting Close again.
            await Dispatcher.Yield();
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await _operations.WaitAsync(timeout.Token);
                try
                {
                    await _session.ShutdownHostAsync(timeout.Token);
                }
                finally
                {
                    _operations.Release();
                }
            }
            catch (Exception error) when (error is IOException or TimeoutException or Win32Exception
                or TaskHostException or OperationCanceledException or UnauthorizedAccessException or InvalidOperationException)
            {
                _closing = false;
                IsEnabled = true;
                UpdateControls();
                ShowNotice(error switch
                {
                    TaskHostException { Code: "host_busy" } => "任务宿主仍有任务，请在任务完成后退出。",
                    OperationCanceledException or TimeoutException => "等待任务宿主退出超时，请重试。",
                    _ => $"无法退出任务宿主。{error.Message}"
                });
                return;
            }

            _allowClose = true;
            Close();
            return;
        }

        var bounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, ActualWidth, ActualHeight)
            : RestoreBounds;
        var layout = WindowLayout.Capture(bounds, _restoreMaximized, new WindowInteropHelper(this).Handle);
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
        else
            _activationRefresh.Stop();
        base.OnStateChanged(e);
    }

    protected override void OnDeactivated(EventArgs e)
    {
        _activationRefresh.Stop();
        base.OnDeactivated(e);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _poll.Stop();
        _activationRefresh.Stop();
        Vcs.Close();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private void Navigate(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, Navigation) || Vcs is null)
            return;
        _activationRefresh.Stop();
        if (ReferenceEquals(Navigation.SelectedItem, VcsTab))
            Vcs.ShowWorkspace(_switching ? null : _workspace);
        UpdateRepositoryMenus();
    }

    private void UpdateRepositoryMenus()
    {
        var (kind, ready, gitCommit, svnAdd, svnCommit, svnCompare) = Vcs.RepositoryMenuState;
        DefaultAuthenticationMenu.IsEnabled = ready && !_creatingRepository;
        var active = ReferenceEquals(Navigation.SelectedItem, VcsTab);
        var showGit = active && kind == RepositoryKind.Git;
        var showSvn = active && kind == RepositoryKind.Svn;
        SetRepositoryMenu(GitBranchMenu, showGit, ready);
        SetRepositoryMenu(GitRemoteMenu, showGit, ready);
        SetRepositoryMenu(GitStashMenu, showGit, ready);
        SetRepositoryMenu(GitOperationsMenu, showGit, ready);
        SetRepositoryMenu(SvnMenu, showSvn, ready);
        GitCommitMenu.IsEnabled = gitCommit;
        SvnAdd.IsEnabled = svnAdd;
        SvnCommit.IsEnabled = svnCommit;
        SvnCompare.IsEnabled = svnCompare;
    }

    private static void SetRepositoryMenu(MenuItem menu, bool visible, bool enabled)
    {
        if (!visible)
            menu.IsSubmenuOpen = false;
        menu.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        menu.IsEnabled = enabled;
    }

    private void RunGitAction(object sender, RoutedEventArgs e) => Vcs.RunGitAction(sender, e);
    private void ShowGitTree(object sender, RoutedEventArgs e) => Vcs.ShowGitTree(sender, e);
    private void RebaseInteractively(object sender, RoutedEventArgs e) => Vcs.RebaseInteractively(sender, e);
    private void ShowGitHubNotifications(object sender, RoutedEventArgs e) => Vcs.ShowGitHubNotifications(sender, e);
    private async void UpdateSvn(object sender, RoutedEventArgs e) => await Vcs.UpdateSvnAsync();
    private void ShowSvnChanges(object sender, RoutedEventArgs e) => Vcs.ShowSvnView(history: false);
    private void ShowSvnHistory(object sender, RoutedEventArgs e) => Vcs.ShowSvnView(history: true);
    private void AddSvnFiles(object sender, RoutedEventArgs e) => Vcs.StageSelected(sender, e);
    private void CommitSvnFiles(object sender, RoutedEventArgs e) => Vcs.CommitSelected(sender, e);
    private void CompareSvnRevisions(object sender, RoutedEventArgs e) => Vcs.CompareHistory(sender, e);

    private void ConfigureRepositoryAuthentication(object sender, RoutedEventArgs e) => Vcs.ConfigureAuthentication();

    internal bool CanRestartForUpdate => !Vcs.IsWriting && !_creatingRepository;

    private void ShowUpdateWindow(object sender, RoutedEventArgs e)
    {
        if (new UpdateWindow(_session) { Owner = this }.ShowDialog() == true)
        {
            // The update worker shuts down the installed host after the desktop exits.
            _allowClose = true;
            Close();
        }
    }

    private void ShowVcsOperationLog(object sender, RoutedEventArgs e)
    {
        if (_vcsOperationLog is { } window)
        {
            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;
            window.Activate();
            return;
        }
        _vcsOperationLog = new VcsOperationLogWindow(_session) { Owner = this };
        _vcsOperationLog.Closed += (_, _) => _vcsOperationLog = null;
        _vcsOperationLog.Show();
    }

    private void ConfigureDefaultAuthentication(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: RepositoryKind kind } && !_creatingRepository && Vcs.RepositoryMenuState.Ready
            && RepositoryAuthenticationDialog.Edit(this, _session, kind, repository: null, out _)
            && ReferenceEquals(Navigation.SelectedItem, VcsTab) && Vcs.RepositoryMenuState.Kind == kind)
            Vcs.TryRefreshWhenIdle();
    }

    private async void Reconnect(object sender, RoutedEventArgs e) => await ConnectAsync();

    private async Task ConnectAsync()
    {
        if (_connecting)
            return;

        _connecting = true;
        ShowNotice();
        ConnectionText.Text = "正在连接…";
        UpdateControls();
        try
        {
            await RunAsync(async token =>
            {
                _host = await _session.ConnectAsync(token);
                ConnectionText.Text = "宿主已连接";
                var id = _workspace?.Id;
                try
                {
                    id ??= _session.ReadSelection();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    ShowNotice($"无法读取上次的工作区。{error.Message}");
                }
                if (id is Guid saved)
                {
                    _workspace = await Client.ReopenWorkspaceAsync(saved, token);
                    if (_workspace is null)
                        ShowNotice("找不到上次打开的工作区。");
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

    private async void Browse(object sender, RoutedEventArgs e) => await BrowseWorkspaceAsync();

    internal async Task BrowseWorkspaceAsync()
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
        var initialDirectory = _workspace is { Availability: WorkspaceAvailability.Available } current ? current.Path : null;
        CloneRepositoryDialog? dialog = null;
        string destination;
        if (clone)
        {
            dialog = new CloneRepositoryDialog(_session, initialDirectory) { Owner = this };
            if (dialog.ShowDialog() != true)
                return;
            destination = dialog.Destination;
        }
        else
        {
            var picker = new OpenFolderDialog { Title = "选择 Git 仓库目录" };
            if (initialDirectory is not null)
                picker.InitialDirectory = initialDirectory;
            if (picker.ShowDialog(this) != true)
                return;
            destination = picker.FolderName;
        }

        var repository = new VcsRepository(destination, RepositoryKind.Git);
        var operation = clone ? "克隆 Git 仓库" : "初始化 Git 仓库";
        _creatingRepository = true;
        UpdateControls();
        ShowNotice($"正在{operation}…");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            if (dialog is not null)
                await VcsReader.CloneGitRepositoryAsync(destination, dialog.Source, dialog.PrivateKey, timeout.Token);
            else
                await VcsReader.InitializeGitRepositoryAsync(destination, timeout.Token);
            _session.RecordVcsOperation(repository, operation, VcsOperationResult.Succeeded, $"{operation}已完成。");
            string? authenticationError = null;
            if (dialog is not null)
            {
                try
                {
                    _session.RememberAuthentication(repository, dialog.Authentication);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    authenticationError = $"仓库已克隆。无法保存 SSH 设置。{error.Message}";
                    _session.RecordVcsOperation(repository, "保存 SSH 设置", VcsOperationResult.Failed, authenticationError);
                }
            }
            await SwitchWorkspaceAsync(token => Client.OpenWorkspaceAsync(destination, token));
            Navigation.SelectedItem = VcsTab;
            if (authenticationError is not null)
                ShowNotice(authenticationError);
        }
        catch (OperationCanceledException)
        {
            const string message = "Git 操作超时。请核对目标目录。";
            _session.RecordVcsOperation(repository, operation, VcsOperationResult.TimedOut, message);
            ShowNotice(message);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
        {
            _session.RecordVcsOperation(repository, operation, VcsOperationResult.Failed, error.Message);
            ShowNotice(error.Message);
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
            await ReopenWorkspaceAsync(id);
    }

    private Task ReopenWorkspaceAsync(Guid id) => SwitchWorkspaceAsync(async token =>
        await Client.ReopenWorkspaceAsync(id, token) ?? throw new TaskHostException("workspace_not_found", "找不到所选工作区。"));

    private async Task SwitchWorkspaceAsync(Func<CancellationToken, Task<WorkspaceRecord>> open)
    {
        // Invalidate outstanding reads as soon as the user chooses another workspace.
        // The gate preserves the order of mutations and only the latest choice may update the view.
        var version = ++_workspaceVersion;
        _activationRefresh.Stop();
        _switching = true;
        ShowNotice();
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
                try
                {
                    _session.RememberSelection(workspace.Id);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    ShowNotice($"无法保存当前工作区，重开应用时可能需要重新选择。{error.Message}");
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

    private async void HandleRefreshKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F5 || Keyboard.Modifiers != ModifierKeys.None || !RefreshButton.IsEnabled)
            return;
        e.Handled = true;
        if (!e.IsRepeat)
            await RefreshWorkspaceAsync();
    }

    private void RefreshOnActivation(object? sender, EventArgs e)
    {
        _activationRefresh.Stop();
        if (!CanRefreshOnActivation)
            return;

        var remaining = _lastRepositoryRefresh is { } last
            ? MinimumActivationRefreshInterval - Stopwatch.GetElapsedTime(last) : TimeSpan.Zero;
        _activationRefresh.Interval = remaining > ActivationRefreshDelay ? remaining : ActivationRefreshDelay;
        _activationRefresh.Start();
    }

    private bool CanRefreshOnActivation => !_closed && !_closing && IsActive && IsVisible && WindowState != WindowState.Minimized
        && _host is not null && !_connecting && !_switching && !_creatingRepository
        && _workspace is { Availability: WorkspaceAvailability.Available }
        && ReferenceEquals(Navigation.SelectedItem, VcsTab);

    private void RefreshWhenActive(object? sender, EventArgs e)
    {
        _activationRefresh.Stop();
        if (CanRefreshOnActivation && Vcs.TryRefreshWhenIdle())
            _lastRepositoryRefresh = Stopwatch.GetTimestamp();
    }

    private async Task RefreshWorkspaceAsync()
    {
        _activationRefresh.Stop();
        ShowNotice();
        var version = _workspaceVersion;
        await RunAsync(async token =>
        {
            await CheckHostAsync(version, token);
            await LoadRecentAsync(version, token);
            if (IsCurrent(version) && ReferenceEquals(Navigation.SelectedItem, VcsTab))
            {
                _activationRefresh.Stop();
                _lastRepositoryRefresh = Stopwatch.GetTimestamp();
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
            _workspace = refreshed;
        if (!_switching)
            ShowWorkspace();
    }

    private async Task RunAsync(Func<CancellationToken, Task> operation, long? version = null,
        TimeSpan? timeout = null)
    {
        if (_closed || _closing)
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
            ShowNotice(error switch
            {
                TaskHostException { Code: "workspace_missing" } => "所选目录已缺失。",
                TaskHostException { Code: "workspace_inaccessible" } => $"无法访问所选目录。{error.Message}",
                OperationCanceledException => "等待操作响应超时。",
                _ => error.Message
            });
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
        WorkbenchMenu.ToolTip = _workspace?.Path;
        if (ReferenceEquals(Navigation.SelectedItem, VcsTab))
            Vcs.ShowWorkspace(_workspace);
    }

    private void ShowNotice(string message = "")
    {
        ActionNotice.Text = message;
        ActionNotice.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateControls()
    {
        var connected = _host is not null && !_connecting;
        DefaultAuthenticationMenu.IsEnabled = Vcs.RepositoryMenuState.Ready && !_creatingRepository;
        ReconnectButton.IsEnabled = !_connecting && _host is null;
        BrowseButton.IsEnabled = connected && !_creatingRepository;
        RepositoryMenu.IsEnabled = connected && !_switching && !_creatingRepository;
        RefreshButton.IsEnabled = connected && !_switching && !_creatingRepository;
        RecentMenu.IsEnabled = connected && !_creatingRepository && RecentMenu.HasItems;
    }

    internal static string AvailabilityLabel(WorkspaceAvailability state) => state switch
    {
        WorkspaceAvailability.Available => "可用",
        WorkspaceAvailability.Missing => "目录缺失",
        WorkspaceAvailability.Replaced => "目录已被替换",
        WorkspaceAvailability.Inaccessible => "目录无法访问",
        _ => state.ToString()
    };
}
