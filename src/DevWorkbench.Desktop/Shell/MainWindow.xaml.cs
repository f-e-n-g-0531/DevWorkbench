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

namespace DevWorkbench.Desktop;

public partial class MainWindow : Window
{
    private static readonly TimeSpan MinimumTimeAway = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ActivationRefreshDelay = TimeSpan.FromSeconds(1.5);
    private VcsOperationLogWindow? _vcsOperationLog;
    private readonly DispatcherTimer _feedbackTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    private readonly DesktopSession _session;
    private readonly ReportWorkspace _reports;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _operations = new(1);
    private readonly DispatcherTimer _poll = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(15) };
    private readonly DispatcherTimer _activationRefresh = new(DispatcherPriority.Background) { Interval = ActivationRefreshDelay };
    private long? _applicationDeactivatedAt;
    private bool _refreshingWorkspace;
    private HostInfo? _host;
    private WorkspaceRecord? _workspace;
    private FolderDisplayNames _workspaceNames = new([]);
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
        _reports = new(session.Repositories, session.Credentials, session.AiSettings, session.Client.Profile.DataRoot);
        Language = System.Windows.Markup.XmlLanguage.GetLanguage(UiText.Language);
        InitializeComponent();
        var layout = session.Preferences.ReadWindowLayout();
        var bounds = layout is { IsValid: true }
            ? layout.FitToDisplay(MinWidth, MinHeight)
            : WindowLayout.CenterOnPrimaryDisplay(Width, Height, MinWidth, MinHeight);
        Left = bounds.X;
        Top = bounds.Y;
        Width = bounds.Width;
        Height = bounds.Height;
        if (layout is { IsValid: true, Maximized: true })
            WindowState = WindowState.Maximized;
        Vcs.Attach(session.Repositories, session.Credentials, session.Operations);
        Vcs.WriteStarted += ShowWriteProgress;
        session.Operations.Recorded += ShowVcsResult;
        _feedbackTimer.Tick += (_, _) => HideVcsFeedback();
        Navigation.SelectedIndex = 0;
        SyncSettings();
        Vcs.RepositoryMenuChanged += UpdateRepositoryMenus;
        UpdateRepositoryMenus();
        UpdateControls();
        _poll.Tick += Poll;
        _activationRefresh.Tick += RefreshWhenActive;
        Application.Current.Deactivated += ApplicationDeactivated;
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
            ShowNotice(UiText.Get("版本控制操作仍在进行。"));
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
            ShowNotice(UiText.Get("正在退出任务宿主…"));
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
                    TaskHostException { Code: "host_busy" } => UiText.Get("任务宿主仍有任务，请在任务完成后退出。"),
                    OperationCanceledException or TimeoutException => UiText.Get("等待任务宿主退出超时，请重试。"),
                    _ => UiText.Format("无法退出任务宿主。{0}", error.Message)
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
            _session.Preferences.RememberWindowLayout(layout);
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
        _feedbackTimer.Stop();
        _session.Operations.Recorded -= ShowVcsResult;
        Application.Current.Deactivated -= ApplicationDeactivated;
        _poll.Stop();
        _activationRefresh.Stop();
        Vcs.Close();
        CodeReport.Close();
        AiReview.Close();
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
        else if (ReferenceEquals(Navigation.SelectedItem, CodeReportTab))
            CodeReport.ShowWorkspace(_switching ? null : _workspace, _reports);
        UpdateRepositoryMenus();
    }

    private void UpdateRepositoryMenus()
    {
        var (kind, ready, svnAdd, svnCommit, history) = Vcs.RepositoryMenuState;
        var active = ReferenceEquals(Navigation.SelectedItem, VcsTab);
        RepositoryScanDepthMenu.IsEnabled = CanChangeScanDepth;
        ProjectAuthenticationMenu.IsEnabled = active && kind is not null && ready && !_creatingRepository;
        var showGit = active && kind == RepositoryKind.Git;
        var showSvn = active && kind == RepositoryKind.Svn;
        var commandsReady = ready && !_switching && !_creatingRepository;
        SetRepositoryMenu(GitOperationsMenu, showGit, ready);
        SetRepositoryMenu(SvnMenu, showSvn, ready);
        SetRepositoryMenu(QuickRepositoryMenu, showGit || showSvn, commandsReady);
        SetRepositoryMenu(GitFetch, showGit, commandsReady);
        SetRepositoryMenu(GitPull, showGit, commandsReady);
        SetRepositoryMenu(GitPush, showGit, commandsReady);
        SetRepositoryMenu(SvnUpdate, showSvn, commandsReady);
        SetRepositoryMenu(SvnCommit, showSvn, commandsReady && svnCommit);
        SetRepositoryMenu(SvnAdd, showSvn, ready && svnAdd);
        RepositoryActionsDivider.Visibility = showGit || showSvn ? Visibility.Visible : Visibility.Collapsed;
        AdvancedVcsDivider.Visibility = showGit ? Visibility.Visible : Visibility.Collapsed;
        SvnAdvancedDivider.Visibility = showSvn ? Visibility.Visible : Visibility.Collapsed;
        GitCompare.IsEnabled = SvnCompare.IsEnabled = history;
    }

    private void PrepareRepositoryMenu(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.OriginalSource)) return;
        if (ReferenceEquals(sender, GitOperationsMenu))
            Vcs.PrepareRepositoryMenu(GitWorkingMenu, GitPathsMenu, GitCommitMenu);
        else
            Vcs.PrepareRepositoryMenu(SvnWorkingMenu, SvnPathsMenu, SvnRevisionMenu);
    }

    private static void SetRepositoryMenu(MenuItem menu, bool visible, bool enabled)
    {
        if (!visible)
            menu.IsSubmenuOpen = false;
        menu.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        menu.IsEnabled = enabled;
    }

    private void RunGitAction(object sender, RoutedEventArgs e) => Vcs.RunGitAction(sender, e);
    private void QuickChooseRepository(object sender, RoutedEventArgs e) => Vcs.ChooseRepository();

    private void ShowGitSubmodules(object sender, RoutedEventArgs e) => Vcs.ShowGitSubmodules();
    private void ShowGitHubNotifications(object sender, RoutedEventArgs e) => Vcs.ShowGitHubNotifications(sender, e);
    private async void RunSvnAction(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string action })
            await Vcs.RunSvnActionAsync(action);
    }

    private async void UpdateSvn(object sender, RoutedEventArgs e) => await Vcs.UpdateSvnAsync();
    private void ShowChanges(object sender, RoutedEventArgs e) => Vcs.ShowRepositoryView(history: false);
    private void ShowHistory(object sender, RoutedEventArgs e) => Vcs.ShowRepositoryView(history: true);
    private void AddSvnFiles(object sender, RoutedEventArgs e) => Vcs.StageSelected(sender, e);
    private void CommitSvnFiles(object sender, RoutedEventArgs e) => Vcs.CommitSelected(sender, e);
    private void CompareRevisions(object sender, RoutedEventArgs e) => Vcs.CompareHistory(sender, e);

    private void ConfigureRepositoryAuthentication(object sender, RoutedEventArgs e) => Vcs.ConfigureAuthentication();

    private async void Reconnect(object sender, RoutedEventArgs e) => await ConnectAsync();

    private async Task ConnectAsync()
    {
        if (_connecting)
            return;

        _connecting = true;
        ShowNotice();
        ShowConnectionState(null);
        UpdateControls();
        try
        {
            await RunAsync(async token =>
            {
                _host = await _session.ConnectAsync(token);
                ShowConnectionState(true);
                var id = _workspace?.Id;
                try
                {
                    id ??= _session.Preferences.ReadSelection();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    ShowNotice(UiText.Format("无法读取上次的工作区。{0}", error.Message));
                }
                if (id is Guid saved)
                {
                    _workspace = await Client.ReopenWorkspaceAsync(saved, token);
                    if (_workspace is null)
                        ShowNotice(UiText.Get("找不到上次打开的工作区。"));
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
                    ShowConnectionState(false);
                UpdateControls();
            }
        }
    }

    private async void Browse(object sender, RoutedEventArgs e) => await BrowseWorkspaceAsync();

    internal async Task BrowseWorkspaceAsync()
    {
        var picker = new WorkbenchPathPicker(WorkbenchPathPicker.Mode.Folder) { Title = UiText.Get("选择工作区目录") };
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
        var checkout = ReferenceEquals(sender, CheckoutSvnRepository);
        var kind = checkout ? RepositoryKind.Svn : RepositoryKind.Git;
        var initialDirectory = _workspace is { Availability: WorkspaceAvailability.Available } current ? current.Path : null;
        CloneRepositoryDialog? dialog = null;
        string destination;
        if (clone || checkout)
        {
            dialog = new CloneRepositoryDialog(_session.Credentials, initialDirectory, kind) { Owner = this };
            if (dialog.ShowDialog() != true)
                return;
            destination = dialog.Destination;
        }
        else
        {
            var picker = new WorkbenchPathPicker(WorkbenchPathPicker.Mode.Folder) { Title = UiText.Get("选择 Git 仓库目录") };
            if (initialDirectory is not null)
                picker.InitialDirectory = initialDirectory;
            if (picker.ShowDialog(this) != true)
                return;
            destination = picker.FolderName;
        }

        var repository = new VcsRepository(destination, kind);
        var operation = checkout ? UiText.Get("拉取 SVN 仓库")
            : clone ? UiText.Get("克隆 Git 仓库") : UiText.Get("初始化 Git 仓库");
        _creatingRepository = true;
        UpdateControls();
        ShowNotice(UiText.Format("正在{0}…", operation));
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            if (checkout && dialog is not null)
                await VcsReader.CheckoutSvnRepositoryAsync(destination, dialog.Source, dialog.EffectiveSvnAuthentication, timeout.Token);
            else if (dialog is not null)
                await VcsReader.CloneGitRepositoryAsync(destination, dialog.Source, dialog.PrivateKey, timeout.Token);
            else
                await VcsReader.InitializeGitRepositoryAsync(destination, timeout.Token);
            _session.Operations.Record(repository, operation, VcsOperationResult.Succeeded, UiText.Format("{0}已完成。", operation));
            string? authenticationError = null;
            if (dialog is not null)
            {
                try
                {
                    _session.Credentials.RememberAuthentication(repository, dialog.Authentication);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    authenticationError = UiText.Format("{0}已完成。无法保存认证设置。{1}", operation, error.Message);
                    _session.Operations.Record(repository, UiText.Get("保存认证设置"), VcsOperationResult.Failed, authenticationError);
                }
            }
            await SwitchWorkspaceAsync(token => Client.OpenWorkspaceAsync(destination, token));
            Navigation.SelectedItem = VcsTab;
            if (authenticationError is not null)
                ShowNotice(authenticationError);
        }
        catch (OperationCanceledException)
        {
            var message = UiText.Format("{0}超时。请核对目标目录。", operation);
            _session.Operations.Record(repository, operation, VcsOperationResult.TimedOut, message);
            ShowNotice(message);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
        {
            _session.Operations.Record(repository, operation, VcsOperationResult.Failed, error.Message);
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
        await Client.ReopenWorkspaceAsync(id, token) ?? throw new TaskHostException("workspace_not_found", UiText.Get("找不到所选工作区。")));

    private async Task SwitchWorkspaceAsync(Func<CancellationToken, Task<WorkspaceRecord>> open)
    {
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
        if (!_switching && history.FirstOrDefault(item => item.Id == _workspace?.Id) is { } refreshed)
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
                ShowConnectionState(false);
            }
            ShowNotice(error switch
            {
                TaskHostException { Code: "workspace_missing" } => UiText.Get("所选目录已缺失。"),
                TaskHostException { Code: "workspace_inaccessible" } => UiText.Format("无法访问所选目录。{0}", error.Message),
                OperationCanceledException => UiText.Get("等待操作响应超时。"),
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

    private void ShowConnectionState(bool? connected)
    {
        HostStatusIndicator.Tag = connected switch { true => "Connected", false => "Disconnected", _ => null };
        System.Windows.Automation.AutomationProperties.SetName(HostStatusIndicator, connected switch
        {
            true => UiText.Get("宿主已连接"),
            false => UiText.Get("宿主未连接"),
            _ => UiText.Get("正在连接…")
        });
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

    private void ShowWriteProgress(VcsRepository repository, string operation)
    {
        _feedbackTimer.Stop();
        VcsFeedbackText.Text = $"{repository.Label} · {UiText.Format("正在{0}…", operation)}";
        VcsFeedbackText.ToolTip = repository.Path;
        VcsFeedbackText.SetResourceReference(ForegroundProperty, "WorkbenchAccent");
        VcsFeedback.Visibility = Visibility.Visible;
    }

    private void ShowVcsResult(VcsOperationEntry entry)
    {
        _feedbackTimer.Stop();
        var problem = entry.Result is VcsOperationResult.Failed or VcsOperationResult.TimedOut or VcsOperationResult.NeedsAttention;
        var summary = $"{entry.Repository} · {entry.Operation} · {entry.ResultLabel}";
        var detail = entry.Message.ReplaceLineEndings(" ").Replace('\t', ' ').Trim();
        VcsFeedbackText.Text = detail.Length == 0 || detail == UiText.Format("{0}已完成。", entry.Operation)
            ? summary : $"{summary}  {detail}";
        VcsFeedbackText.ToolTip = entry.RepositoryPath;
        VcsFeedbackText.SetResourceReference(ForegroundProperty, problem ? "WorkbenchWarning"
            : entry.Result == VcsOperationResult.Canceled ? "WorkbenchMuted" : "WorkbenchSuccess");
        VcsFeedback.Visibility = Visibility.Visible;
        if (!problem)
            _feedbackTimer.Start();
    }

    private void DismissVcsFeedback(object sender, RoutedEventArgs e) => HideVcsFeedback();

    private void HideVcsFeedback()
    {
        _feedbackTimer.Stop();
        VcsFeedback.Visibility = Visibility.Collapsed;
    }

    private void ShowNotice(string message = "")
    {
        ActionNotice.Text = message;
        ActionNotice.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateControls()
    {
        var connected = _host is not null && !_connecting;
        RepositoryScanDepthMenu.IsEnabled = CanChangeScanDepth;
        OpenInMenu.IsEnabled = OpenInDirectory is not null;
        ProjectAuthenticationMenu.IsEnabled = ReferenceEquals(Navigation.SelectedItem, VcsTab)
            && Vcs.RepositoryMenuState is { Kind: not null, Ready: true } && !_creatingRepository;
        ReconnectButton.IsEnabled = !_connecting && _host is null;
        BrowseButton.IsEnabled = connected && !_creatingRepository;
        RepositoryMenu.IsEnabled = connected && !_switching && !_creatingRepository;
        RefreshButton.IsEnabled = connected && !_switching && !_creatingRepository;
        RecentMenu.IsEnabled = connected && !_creatingRepository && RecentMenu.HasItems;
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
