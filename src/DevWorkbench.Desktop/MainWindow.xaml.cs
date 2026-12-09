using System.ComponentModel;
using System.Diagnostics;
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
    private const int PageSize = 50;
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
    private long? _beforeTask;
    private WorkTaskRecord[] _tasks = [];
    private Guid? _detailId;
    private WorkTaskRecord? _detail;
    private Guid? _afterEvidence;
    private EvidenceRecord[] _evidence = [];
    private string? _exportedFile;

    internal MainWindow(DesktopSession session)
    {
        _session = session;
        InitializeComponent();
        Navigate(null, null);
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

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _poll.Stop();
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private void Navigate(object? sender, SelectionChangedEventArgs? e)
    {
        if (FeatureTitle is not null && Navigation.SelectedItem is ListBoxItem item)
            FeatureTitle.Text = (string)item.Content;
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
                await LoadTasksAsync(_workspaceVersion, includeTerminalDetail: true, token);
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

    private async void Reopen(object sender, RoutedEventArgs e)
    {
        if (RecentList.SelectedValue is Guid id)
        {
            await SwitchWorkspaceAsync(async token => await Client.ReopenWorkspaceAsync(id, token)
                ?? throw new TaskHostException("workspace_not_found", $"找不到工作区（{id:D}）。"));
        }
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
        ResetTasks();
        TaskSummary.Text = "等待工作区切换。";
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
                await LoadTasksAsync(version, includeTerminalDetail: true, token);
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
                StatusText.Text = "已刷新工作区和任务。";
            await LoadTasksAsync(version, includeTerminalDetail: true, token);
        }, version);
    }

    private async void Poll(object? sender, EventArgs e)
    {
        if (_host is null || _switching || _operations.CurrentCount == 0 || !IsVisible
            || WindowState == WindowState.Minimized)
            return;

        var version = _workspaceVersion;
        await RunAsync(async token =>
        {
            var restarted = await CheckHostAsync(version, token);
            await LoadTasksAsync(version, includeTerminalDetail: restarted, token);
        }, version);
    }

    private async Task<bool> CheckHostAsync(long version, CancellationToken token)
    {
        var host = await Client.PingAsync(token);
        if (!IsCurrent(version))
            return false;
        var restarted = host.InstanceId != _host?.InstanceId;
        if (restarted)
            StatusText.Text = "任务宿主已重启。正在按原 ID 查询保留的任务记录。";
        _host = host;
        return restarted;
    }

    private async Task LoadRecentAsync(long version, CancellationToken token)
    {
        var recent = await Client.ListRecentWorkspacesAsync(token);
        if (!IsCurrent(version))
            return;
        var selection = RecentList.SelectedValue ?? _workspace?.Id;
        RecentList.ItemsSource = recent.Select(item => new RecentRow(item.Id, item.Path, AvailabilityLabel(item.Availability))).ToArray();
        RecentList.SelectedValue = selection;
        RecentEmpty.Visibility = recent.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!_switching && recent.FirstOrDefault(item => item.Id == _workspace?.Id) is { } refreshed)
        {
            _workspace = refreshed;
            ShowWorkspace();
        }
    }

    private async void LatestTasks(object sender, RoutedEventArgs e) => await ChangeTaskPageAsync(null);

    private async void OlderTasks(object sender, RoutedEventArgs e)
    {
        if (_tasks.Length == PageSize)
            await ChangeTaskPageAsync(_tasks[^1].Sequence);
    }

    private async Task ChangeTaskPageAsync(long? before)
    {
        var version = _workspaceVersion;
        await RunAsync(async token =>
        {
            _beforeTask = before;
            await LoadTasksAsync(version, includeTerminalDetail: false, token);
        }, version);
    }

    private async Task LoadTasksAsync(long version, bool includeTerminalDetail, CancellationToken token)
    {
        if (!IsCurrent(version) || _workspace is not { } workspace)
            return;

        var tasks = await Client.ListTasksAsync(workspace.Id, _beforeTask, PageSize, token);
        if (!IsCurrent(version))
            return;

        if (!_tasks.SequenceEqual(tasks))
        {
            var selected = TaskList.SelectedValue;
            _tasks = tasks;
            TaskList.ItemsSource = tasks.Select(item => new TaskRow(item.Id, item.Kind, StatusLabel(item.Status), item.Progress)).ToArray();
            TaskList.SelectedValue = selected;
        }
        TaskSummary.Text = tasks.Length switch
        {
            0 when _beforeTask.HasValue => "没有更早的任务。",
            0 when _host?.TaskKinds.Count == 0 => "当前工作区没有任务。此宿主尚未注册任务类型。",
            0 => "当前工作区没有任务。",
            _ => $"本页 {tasks.Length} 条任务。"
        };
        if (_detailId is Guid id && (includeTerminalDetail || _detail is { IsTerminal: false }))
            await LoadDetailAsync(id, version, token);
    }

    private void TaskSelected(object sender, SelectionChangedEventArgs e)
    {
        if (TaskList.SelectedValue is Guid id)
            TaskIdInput.Text = id.ToString("D");
    }

    private async void FindTask(object sender, RoutedEventArgs e)
    {
        if (!Guid.TryParse(TaskIdInput.Text, out var id))
        {
            StatusText.Text = "请输入有效的任务 ID。";
            return;
        }

        var version = _workspaceVersion;
        await RunAsync(async token =>
        {
            ResetDetail();
            _detailId = id;
            TaskDetail.Text = "正在读取任务详情…";
            await LoadDetailAsync(id, version, token);
        }, version);
    }

    private async Task LoadDetailAsync(Guid id, long version, CancellationToken token)
    {
        var detail = await Client.GetTaskAsync(id, token);
        if (!IsCurrent(version))
            return;

        _detail = detail?.WorkspaceId == _workspace?.Id ? detail : null;
        if (_detail is null)
        {
            TaskDetail.Text = $"当前工作区找不到任务 {id:D}。";
            EvidencePanel.Visibility = Visibility.Collapsed;
            return;
        }

        var lines = new List<string>
        {
            $"{_detail.Kind} · {StatusLabel(_detail.Status)} · {_detail.Progress}%",
            $"任务 ID　{_detail.Id:D}"
        };
        if (_detail.SnapshotId is Guid snapshot)
            lines.Add($"快照 ID　{snapshot:D}");
        if (!string.IsNullOrEmpty(_detail.Message))
            lines.Add(_detail.Message);
        if (!string.IsNullOrEmpty(_detail.Error))
            lines.Add(_detail.Error);
        if (_detail.ResultUnknown)
            lines.Add("结果未知。宿主在任务结束前退出，请根据已有证据确认结果。");
        TaskDetail.Text = string.Join(Environment.NewLine, lines);
        await LoadEvidenceAsync(id, version, token);
    }

    private async void CancelTask(object sender, RoutedEventArgs e)
    {
        if (_detail is not { Status: WorkTaskStatus.Queued or WorkTaskStatus.Running } task)
            return;

        var version = _workspaceVersion;
        Guid? pendingCancellation = null;
        await RunAsync(async token =>
        {
            if (_detail?.Id != task.Id || _detail.IsTerminal)
                return;
            pendingCancellation = task.Id;
            var response = await Client.CancelTaskAsync(task.Id, token);
            pendingCancellation = null;
            if (!IsCurrent(version))
                return;
            StatusText.Text = response is null ? "找不到该任务。" : $"宿主返回任务状态：{StatusLabel(response.Status)}。";
            await LoadTasksAsync(version, includeTerminalDetail: true, token);
        }, version, pendingCancellation: () => pendingCancellation);
    }

    private async void FirstEvidence(object sender, RoutedEventArgs e) => await ChangeEvidencePageAsync(null);

    private async void NextEvidence(object sender, RoutedEventArgs e)
    {
        if (_evidence.Length == PageSize)
            await ChangeEvidencePageAsync(_evidence[^1].Id);
    }

    private async Task ChangeEvidencePageAsync(Guid? after)
    {
        if (_detail is not { } task)
            return;

        var version = _workspaceVersion;
        await RunAsync(async token =>
        {
            if (_detail?.Id != task.Id)
                return;
            _afterEvidence = after;
            await LoadEvidenceAsync(task.Id, version, token);
        }, version);
    }

    private async Task LoadEvidenceAsync(Guid id, long version, CancellationToken token)
    {
        var evidence = await Client.ListEvidenceAsync(id, _afterEvidence, PageSize, token);
        if (!IsCurrent(version))
            return;

        if (!_evidence.SequenceEqual(evidence))
        {
            var selected = EvidenceList.SelectedValue;
            _evidence = evidence;
            EvidenceList.ItemsSource = evidence;
            EvidenceList.SelectedValue = selected;
        }
        EvidencePanel.Visibility = Visibility.Visible;
        EvidenceSummary.Text = evidence.Length > 0 ? $"本页 {evidence.Length} 项证据。" : "本页没有证据。";
    }

    private async void ExportEvidence(object sender, RoutedEventArgs e)
    {
        if (EvidenceList.SelectedItem is not EvidenceRecord evidence)
            return;

        var version = _workspaceVersion;
        var name = Path.GetFileName(evidence.Name);
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            name = $"evidence-{evidence.Id:N}";
        var picker = new SaveFileDialog { Title = "保存经校验的证据", FileName = name, AddExtension = false };
        if (_workspace is { Availability: WorkspaceAvailability.Available } workspace)
            picker.InitialDirectory = workspace.Path;
        if (picker.ShowDialog(this) != true)
            return;

        await RunAsync(async token =>
        {
            var integrity = await _session.ExportEvidenceAsync(evidence.Id, picker.FileName, token);
            if (!IsCurrent(version))
                return;
            _exportedFile = integrity == FileIntegrity.Verified ? picker.FileName : null;
            StatusText.Text = integrity switch
            {
                FileIntegrity.Verified => $"已保存证据到 {picker.FileName}",
                FileIntegrity.Missing => "证据文件缺失。",
                FileIntegrity.HashMismatch => "证据文件完整性校验失败。",
                FileIntegrity.Unavailable => "证据文件无法读取。",
                _ => "找不到证据记录。"
            };
        }, version, timeout: TimeSpan.FromMinutes(5), localFileOperation: true);
    }

    private void RevealEvidence(object sender, RoutedEventArgs e)
    {
        if (_exportedFile is not { } file)
            return;

        try
        {
            var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            start.ArgumentList.Add($"/select,{file}");
            using var explorer = Process.Start(start);
        }
        catch (Win32Exception error)
        {
            StatusText.Text = $"无法打开保存位置。{error.Message}";
        }
    }

    private async Task RunAsync(Func<CancellationToken, Task> operation, long? version = null,
        TimeSpan? timeout = null, Func<Guid?>? pendingCancellation = null, bool localFileOperation = false)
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
            var disconnected = error is TimeoutException or OperationCanceledException or EndOfStreamException
                || error is IOException && !localFileOperation;
            if (disconnected || error is TaskHostException { Code: "protocol_mismatch" })
            {
                _host = null;
                ConnectionText.Text = "宿主未连接";
                TaskSummary.Text = "连接已断开，显示的记录可能过期。";
            }
            StatusText.Text = (disconnected ? pendingCancellation?.Invoke() : null, error) switch
            {
                (Guid id, _) => $"无法确认取消请求的结果。重连后请按原任务 ID {id:D} 查询。",
                (_, TaskHostException { Code: "workspace_missing" }) => "所选目录已缺失。",
                (_, TaskHostException { Code: "workspace_inaccessible" }) => $"无法访问所选目录。{error.Message}",
                (_, OperationCanceledException) => "等待操作响应超时。",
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
        if (_workspace is null)
            TaskSummary.Text = "选择目录或重开已有工作区以查看任务。";
    }

    private void ResetTasks()
    {
        _beforeTask = null;
        _tasks = [];
        TaskList.ItemsSource = null;
        TaskIdInput.Clear();
        ResetDetail();
    }

    private void ResetDetail()
    {
        _detailId = null;
        _detail = null;
        _afterEvidence = null;
        _evidence = [];
        _exportedFile = null;
        EvidenceList.ItemsSource = null;
        TaskDetail.Text = "选择任务或输入 ID 查询详情。";
        EvidencePanel.Visibility = Visibility.Collapsed;
    }

    private void RecentSelected(object sender, SelectionChangedEventArgs e) => UpdateControls();
    private void EvidenceSelected(object sender, SelectionChangedEventArgs e) => UpdateControls();

    private void UpdateControls()
    {
        var connected = _host is not null && !_connecting;
        ReconnectButton.IsEnabled = !_connecting && _host is null;
        BrowseButton.IsEnabled = connected;
        RefreshButton.IsEnabled = connected && !_switching;
        ReopenButton.IsEnabled = connected && RecentList.SelectedValue is Guid;
        TaskCenter.IsEnabled = connected && !_switching && _workspace is not null;
        LatestTasksButton.IsEnabled = _beforeTask.HasValue;
        OlderTasksButton.IsEnabled = _tasks.Length == PageSize;
        CancelTaskButton.IsEnabled = _detail?.Status is WorkTaskStatus.Queued or WorkTaskStatus.Running;
        FirstEvidenceButton.IsEnabled = _afterEvidence.HasValue;
        NextEvidenceButton.IsEnabled = _evidence.Length == PageSize;
        ExportButton.IsEnabled = EvidenceList.SelectedItem is EvidenceRecord;
        RevealButton.IsEnabled = _exportedFile is not null;
    }

    private static string AvailabilityLabel(WorkspaceAvailability state) => state switch
    {
        WorkspaceAvailability.Available => "可用",
        WorkspaceAvailability.Missing => "目录缺失",
        WorkspaceAvailability.Replaced => "目录已被替换",
        WorkspaceAvailability.Inaccessible => "目录无法访问",
        _ => state.ToString()
    };

    private static string StatusLabel(WorkTaskStatus state) => state switch
    {
        WorkTaskStatus.Queued => "排队中",
        WorkTaskStatus.Running => "运行中",
        WorkTaskStatus.CancellationRequested => "已请求取消",
        WorkTaskStatus.Cancelled => "已取消",
        WorkTaskStatus.Succeeded => "成功",
        WorkTaskStatus.Failed => "失败",
        WorkTaskStatus.Interrupted => "已中断",
        _ => state.ToString()
    };

    private sealed record RecentRow(Guid Id, string Path, string AvailabilityLabel);
    private sealed record TaskRow(Guid Id, string Kind, string StatusLabel, int Progress);
}
