using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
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
        if (!_closed && _host is not null) DesktopUpdateInstaller.SignalReady();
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
        if (IsCurrent(version) && !_switching && _workspace is { } active)
        {
            var inspected = await Client.InspectWorkspaceAsync(active.Id, token);
            if (IsCurrent(version) && !_switching && _workspace?.Id == active.Id && inspected != active)
            {
                _workspace = inspected;
                ShowWorkspace();
            }
        }
        if (!IsCurrent(version))
            return;
        _host = host;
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
}
