using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Xml;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class VcsView : UserControl
{
    private const int HistoryPageSize = 100;
    private const int HistoryLimit = 1000;
    private DesktopSession? _session;
    private WorkspaceRecord? _workspace;
    private CancellationTokenSource? _request;
    private bool _updating;
    private bool _closed;
    private bool _hasDiff;
    private VcsChange? _rememberedFile;
    private VcsChange? _previewFile;
    private string? _rememberedCommit;
    private string? _referenceName;
    private int _historyCount = HistoryPageSize;
    private GridLength _historyHeight = new(1, GridUnitType.Star);
    private VcsWorkingState? _working;
    private VcsChange[] _visibleScopeFiles = [];
    private bool _writing;
    private VcsRepository? _draftRepository;
    private readonly Dictionary<VcsRepository, CommitDraft> _drafts = new();
    private DiffLine[] _pairedDiff = [];
    private VcsPatch? _previewPatch;
    private bool _refreshingPreview;
    private bool _patchDecodingErrors;
    private string _diffComparison = "";
    private (VcsRepository Repository, string Commit)? _inlineCommit;

    public VcsView()
    {
        InitializeComponent();
        SetUpContextMenus();
    }

    internal void Attach(DesktopSession session)
    {
        var savedLayout = session.ReadDiffLayout();
        var item = DiffLayout.Items.OfType<ComboBoxItem>().FirstOrDefault(choice => Equals(choice.Tag, savedLayout));
        if (item is not null)
            DiffLayout.SelectedItem = item;
        _session = session;
    }
    internal bool IsWriting => _writing;

    internal event Action? RepositoryMenuChanged;

    internal (RepositoryKind? Kind, bool Ready, bool GitCommit, bool SvnAdd, bool SvnCommit, bool SvnCompare) RepositoryMenuState
    {
        get
        {
            var kind = (RepositoryTabs.SelectedItem as VcsRepository)?.Kind;
            var history = HistoryView.IsChecked == true;
            return (kind, !_writing && !_openingGitAction && !_comparingVersions,
                history && _revisionPair is null && CommitList.SelectedItems.Count == 1,
                StageButton.IsEnabled, CommitButton.IsEnabled, history);
        }
    }

    private void NotifyRepositoryMenuChanged() => RepositoryMenuChanged?.Invoke();

    internal void ConfigureAuthentication()
    {
        if (_closed || !RepositoryMenuState.Ready || _session is not { } session
            || RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;

        if (!RepositoryAuthenticationDialog.Edit(Window.GetWindow(this), session, repository.Kind, repository, out var usesDefault)
            || !Equals(RepositoryTabs.SelectedItem, repository))
            return;
        RefreshSelectedRepository();
        RecordOperation(repository, "项目认证设置", usesDefault ? "此项目已改用默认认证。" : "已保存此项目的认证设置。");
    }

    internal void ShowSvnView(bool history)
    {
        if (!_writing && RepositoryTabs.SelectedItem is VcsRepository { Kind: RepositoryKind.Svn })
            (history ? HistoryView : WorkingView).IsChecked = true;
    }


    internal void ShowWorkspace(WorkspaceRecord? workspace, bool refresh = false)
    {
        if (_writing && workspace?.Id == _workspace?.Id && workspace?.Availability == _workspace?.Availability)
            return;
        if (_closed || !refresh && workspace?.Id == _workspace?.Id
            && workspace?.Availability == _workspace?.Availability && RepositoryTabs.ItemsSource is not null)
            return;

        var sameWorkspace = workspace?.Id == _workspace?.Id;
        var previous = sameWorkspace ? RepositoryTabs.SelectedItem as VcsRepository : null;
        _workspace = workspace;
        var pending = _request;
        _request = null;
        pending?.Cancel();
        if (!refresh || previous is null || workspace?.Availability != WorkspaceAvailability.Available)
            SetRepositories([]);
        if (!sameWorkspace)
        {
            _rememberedCommit = null;
            _rememberedFile = null;
            FileFilter.Clear();
            ResetHistoryScope();
            WorkingView.IsChecked = true;
        }

        if (workspace is not { Availability: WorkspaceAvailability.Available })
        {
            RepositoryStatus.Text = workspace is null ? "选择 Git 或 SVN 仓库所在的文件夹。"
                : $"{MainWindow.AvailabilityLabel(workspace.Availability)}。请选择可用的工作区。";
            return;
        }
        Discover(workspace, previous);
    }

    internal void Close()
    {
        _closed = true;
        _request?.Cancel();
    }

    private async void Discover(WorkspaceRecord workspace, VcsRepository? previous)
    {
        if (previous is null)
            RepositoryStatus.Text = "正在查找 Git / SVN 仓库…";
        await RunAsync(token => Task.Run(() => VcsReader.Discover(workspace.Path, token), token),
            discovered =>
            {
                var repositories = discovered.Select(repository => repository with { Session = _session }).ToArray();
                if (repositories.Length == 0)
                {
                    SetRepositories([]);
                    RepositoryStatus.Text = "工作区及其一级子目录中没有发现 Git 或 SVN 仓库。";
                    return;
                }
                VcsRepository? selection = null;
                try
                {
                    var saved = _session?.ReadRepository(workspace.Id);
                    selection = repositories.FirstOrDefault(item => item == previous)
                        ?? repositories.FirstOrDefault(item => string.Equals(RepositoryKey(item), saved, StringComparison.OrdinalIgnoreCase));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    selection = repositories.FirstOrDefault(item => item == previous);
                }
                selection ??= repositories[0];
                if (previous is not null && previous != selection)
                {
                    _rememberedCommit = null;
                    _rememberedFile = null;
                    FileFilter.Clear();
                    ResetHistoryScope();
                }
                SetRepositories(repositories, selection);
                if (selection == previous)
                    RefreshSelectedRepository();
                else
                    LoadRepository();
            }, message => RepositoryStatus.Text = message);
    }

    private void SetRepositories(VcsRepository[] repositories, VcsRepository? selection = null)
    {
        _updating = true;
        if (RepositoryTabs.ItemsSource is not VcsRepository[] current || !current.SequenceEqual(repositories))
            RepositoryTabs.ItemsSource = repositories;
        RepositoryTabs.SelectedItem = selection;
        _updating = false;
        RepositoryBar.Visibility = repositories.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        WorkingView.IsEnabled = HistoryView.IsEnabled = selection is not null;
        Browser.Visibility = selection is null ? Visibility.Collapsed : Visibility.Visible;
        if (selection is null)
            ClearLists();
        UpdateWriteControls();
    }

    internal bool TryRefreshWhenIdle()
    {
        if (_closed || _writing || _openingGitAction || _comparingVersions || _request is not null)
            return false;
        if (RepositoryTabs.SelectedItem is VcsRepository)
            RefreshSelectedRepository();
        else if (_workspace is { Availability: WorkspaceAvailability.Available } workspace)
            Discover(workspace, null);
        else
            return false;
        return true;
    }

    private void RefreshSelectedRepository()
    {
        if (ActiveComparison is not null)
            LoadFile(keepPreview: true);
        else
            LoadRepository((ComparisonParent.SelectedItem as ParentChoice)?.Id, refresh: true);
    }

    private void SelectRepository(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || _workspace is not { } workspace || RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;
        try
        {
            _session?.RememberRepository(workspace.Id, RepositoryKey(repository));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ToolTip = $"无法保存仓库选择。{error.Message}";
        }
        _rememberedCommit = null;
        _rememberedFile = null;
        FileFilter.Clear();
        ResetHistoryScope();
        LoadRepository();
    }

    private static string RepositoryKey(VcsRepository repository) => $"{repository.Kind}\n{repository.Path}";

    private void SelectView(object sender, RoutedEventArgs e)
    {
        if (CommitList is null)
            return;
        _rememberedFile = null;
        LoadRepository();
    }

    private async void LoadRepository(string? preferredParent = null, bool refresh = false)
    {
        if (RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;

        if (!refresh)
            ClearLists();
        var history = HistoryView.IsChecked == true;
        SetHistoryLayout(history, repository.Kind == RepositoryKind.Git);
        SetWriteLayout(repository, history);
        if (history)
        {
            LoadHistory(repository, preferredParent);
            return;
        }

        if (!refresh)
            RepositoryStatus.Text = "正在读取工作区变更…";
        await RunAsync(async token =>
        {
            var status = await VcsReader.WorkingAsync(repository, token);
            var refs = repository.Kind == RepositoryKind.Git
                ? await VcsReader.BrowseReferencesAsync(repository, token) : [];
            return (Status: status, References: refs);
        }, data =>
        {
            var result = data.Status;
            SetReferenceList(data.References, null);
            _working = result;
            RepositoryStatus.Text = result.Changes.Length == 0 ? $"{result.Context} · 工作目录干净"
                : $"{result.Context} · {result.Changes.Length} 项变更";
            if (refresh && _visibleScopeFiles.SequenceEqual(result.Changes))
                LoadFile(keepPreview: true);
            else
                ShowFiles(result.Changes, preserveSelection: refresh, refreshPreview: refresh);
            UpdateWriteControls();
        }, message => RepositoryStatus.Text = message);
    }

    private void ResetHistoryScope()
    {
        _referenceName = null;
        _historyCount = HistoryPageSize;
        ResetHistorySearch();
        SetReferenceList([], null);
        _updating = true;
        ChangeDetails.IsChecked = true;
        _updating = false;
    }

    private void SetHistoryLayout(bool history, bool git)
    {
        var previouslyVisible = HistoryPanel.Visibility == Visibility.Visible;
        if (previouslyVisible && !history)
            _historyHeight = HistoryRowHeight.Height;
        if (previouslyVisible != history)
            HistoryRowHeight.Height = history ? _historyHeight : GridLength.Auto;
        HistoryRowHeight.MinHeight = history ? 105 : 0;
        HistoryRowHeight.MaxHeight = double.PositiveInfinity;
        HistoryPanel.Visibility = HistorySplitter.Visibility = HistoryActions.Visibility =
            history ? Visibility.Visible : Visibility.Collapsed;
        ReferencePanel.Visibility = git ? Visibility.Visible : Visibility.Collapsed;
        GraphColumn.Visibility = git ? Visibility.Visible : Visibility.Collapsed;
        ShowHistoryDetail();
    }

    private void SelectReference(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_updating || _writing || ReferenceList.SelectedItem is not TreeViewItem { Tag: VcsReference reference }
            || RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;

        _referenceName = reference.Name;
        HistoryView.Tag = reference;
        _historyCount = HistoryPageSize;
        _rememberedFile = null;
        if (HistoryView.IsChecked != true)
        {
            HistoryView.IsChecked = true;
            return;
        }
        ClearLists();
        LoadHistory(repository);
    }

    private void LoadMoreHistory(object sender, RoutedEventArgs e)
    {
        if (RepositoryTabs.SelectedItem is VcsRepository repository)
        {
            _historyCount = Math.Min(_historyCount + HistoryPageSize, HistoryLimit);
            LoadHistory(repository);
        }
    }

    private async void LoadHistory(VcsRepository repository, string? preferredParent = null)
    {
        var selectedIds = CommitList.SelectedItems.OfType<HistoryRow>().Select(row => row.Commit.Id).ToHashSet();
        ClearVersionComparison();
        RepositoryStatus.Text = "正在读取历史…";
        MoreHistoryButton.IsEnabled = false;
        var scope = _referenceName;
        var count = _historyCount;
        var search = _historySearch;
        var author = _searchAuthor;
        await RunAsync(async token =>
        {
            var history = await VcsReader.HistoryAsync(repository, token, scope, count, search, author).ConfigureAwait(false);
            var rows = repository.Kind == RepositoryKind.Git && search.Length == 0 ? CommitGraph.Build(history.Commits)
                : history.Commits.Select(commit => new HistoryRow(commit)).ToArray();
            return (History: history, Rows: rows);
        }, result =>
        {
            var (history, rows) = result;
            _referenceName = history.Scope?.Name;
            var context = history.Scope?.Label ?? "SVN";
            RepositoryStatus.Text = search.Length > 0 ? $"{rows.Length} 条匹配 · {context}"
                : rows.Length == 0 ? "此范围暂无历史记录。" : $"{rows.Length} 条近期记录 · {context}";
            if (search.Length > 0 && repository.Kind == RepositoryKind.Svn)
                RepositoryStatus.Text += $" · 最近 {count} 条范围";
            GraphColumn.Visibility = repository.Kind == RepositoryKind.Git && search.Length == 0
                ? Visibility.Visible : Visibility.Collapsed;
            if (history.HasMore && count == HistoryLimit)
                RepositoryStatus.Text += $" · 已达 {HistoryLimit} 条显示上限";
            MoreHistoryButton.Visibility = history.HasMore && count < HistoryLimit ? Visibility.Visible : Visibility.Collapsed;
            MoreHistoryButton.IsEnabled = true;

            SetReferenceList(history.References, history.Scope);
            _updating = true;
            GraphColumn.Width = Math.Clamp((rows.FirstOrDefault()?.LaneCount ?? 1) * 12 + 12, 52, 150);
            CommitList.ItemsSource = rows;
            var restored = rows.Where(row => selectedIds.Contains(row.Commit.Id)).ToArray();
            if (restored.Length > 1)
            {
                foreach (var row in restored)
                    CommitList.SelectedItems.Add(row);
            }
            else
            {
                CommitList.SelectedItem = restored.FirstOrDefault()
                    ?? rows.FirstOrDefault(row => row.Commit.Id == _rememberedCommit) ?? rows.FirstOrDefault();
            }
            _updating = false;
            LoadHistorySelection(preferredParent);
        }, message =>
        {
            RepositoryStatus.Text = message;
            MoreHistoryButton.IsEnabled = true;
        });
    }

    private void SelectCommit(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || !ReferenceEquals(e.Source, CommitList))
            return;
        ClearVersionComparison();
        _rememberedFile = null;
        LoadHistorySelection();
    }

    private void LoadHistorySelection(string? preferredParent = null)
    {
        UpdateComparisonLayout();
        var rows = SelectedHistoryRows();
        if (rows.Length > 1 && RepositoryTabs.SelectedItem is VcsRepository repository)
        {
            LoadHistorySelectionRange(repository, rows);
            return;
        }
        if (rows.Length == 1)
        {
            LoadCommit(preferredParent);
            return;
        }
        ResetRead();
        _previewFile = null;
        ClearCommitOverview();
        SetFiles([]);
        ChangeDetails.IsChecked = true;
        ShowHistoryDetail();
        ResetDiff("没有可显示的文件差异。");
    }

    private void LoadCommit(string? preferredParent = null)
    {
        if (RepositoryTabs.SelectedItem is not VcsRepository repository || CommitList.SelectedItem is not HistoryRow row)
            return;
        var commit = row.Commit;
        var parents = (commit.Parents ?? []).Select((id, i) =>
            new ParentChoice(id, $"父提交 {i + 1} · {id[..10]}")).ToArray();
        var previous = _rememberedCommit == commit.Id ? preferredParent ?? (ComparisonParent.SelectedItem as ParentChoice)?.Id : null;
        _rememberedCommit = commit.Id;
        CommitList.ScrollIntoView(row);
        _updating = true;
        ComparisonParent.ItemsSource = parents;
        ComparisonParent.SelectedItem = parents.FirstOrDefault(parent => parent.Id == previous)
            ?? parents.FirstOrDefault();
        _updating = false;
        ShowHistoryDetail();
        LoadCommitComparison(repository, commit);
    }

    private void SelectParent(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || CommitList.SelectedItems.Count != 1 || ActiveComparison is not null
            || RepositoryTabs.SelectedItem is not VcsRepository repository || CommitList.SelectedItem is not HistoryRow row)
            return;
        LoadCommitComparison(repository, row.Commit);
    }

    private async void LoadCommitComparison(VcsRepository repository, VcsCommit commit)
    {
        var parent = ComparisonParent.SelectedItem as ParentChoice;
        SetFiles([]);
        ClearCommitOverview("正在读取提交信息…");
        ResetDiff("正在读取变更文件…");
        await RunAsync(async token =>
        {
            var files = VcsReader.RevisionFilesAsync(repository, commit, token, parent?.Id);
            var details = VcsReader.CommitDetailsAsync(repository, commit, token);
            await Task.WhenAll(files, details);
            return (Files: await files, Details: await details);
        }, result =>
        {
            ShowCommitOverview(result.Details, result.Files);
            CommitInfo.ScrollToHome();
            ShowFiles(result.Files);
        }, message =>
        {
            ClearCommitOverview(message);
            ResetDiff(message);
        });
    }

    private void SelectHistoryDetail(object sender, RoutedEventArgs e)
    {
        if (!_updating && ChangeBrowser is not null)
            ShowHistoryDetail();
    }

    private void ShowHistoryDetail()
    {
        var history = HistoryView.IsChecked == true;
        var treeEnabled = history && _revisionPair is null && RepositoryTabs.SelectedItem is VcsRepository { Kind: RepositoryKind.Git }
            && CommitList.SelectedItems.Count == 1;
        FileTreeDetails.Visibility = RepositoryTabs.SelectedItem is VcsRepository { Kind: RepositoryKind.Git }
            ? Visibility.Visible : Visibility.Collapsed;
        FileTreeDetails.IsEnabled = treeEnabled;
        var details = history && CommitDetails.IsChecked == true;
        var tree = treeEnabled && FileTreeDetails.IsChecked == true;
        CommitOverview.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
        InlineTree.Visibility = tree ? Visibility.Visible : Visibility.Collapsed;
        ChangeBrowser.Visibility = details || tree ? Visibility.Collapsed : Visibility.Visible;
        if (tree && RepositoryTabs.SelectedItem is VcsRepository repository && CommitList.SelectedItem is HistoryRow row
            && _inlineCommit != (repository, row.Commit.Id))
        {
            _inlineCommit = (repository, row.Commit.Id);
            InlineTree.Content = new GitTreeView(repository, row.Commit);
        }
        ComparisonParent.Visibility = _revisionPair is null && CommitList.SelectedItems.Count == 1
            && !details && !tree && history && ComparisonParent.Items.Count > 1
            ? Visibility.Visible : Visibility.Collapsed;
        NotifyRepositoryMenuChanged();
    }

    private void ClearLists()
    {
        ClearVersionComparison();
        _working = null;
        _previewFile = null;
        _updating = true;
        CommitList.ItemsSource = null;
        ComparisonParent.ItemsSource = null;
        ComparisonParent.Visibility = Visibility.Collapsed;
        _updating = false;
        UpdateComparisonLayout();
        ClearCommitOverview();
        _inlineCommit = null;
        InlineTree.Content = null;
        SetFiles([]);
        ResetDiff("");
        UpdateWriteControls();
    }

    private void SetFiles(VcsChange[] files)
    {
        _visibleScopeFiles = files;
        ApplyFileFilter();
    }

    private VcsChange[] ApplyFileFilter()
    {
        var filter = FileFilter.Text.Trim();
        var files = filter.Length == 0 ? _visibleScopeFiles : _visibleScopeFiles
            .Where(file => file.Path.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || file.OldPath?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true).ToArray();
        _updating = true;
        ChangedFiles.ItemsSource = BuildFileRows(files.Where(file => file.Area != ChangeArea.Staged), staged: false);
        StagedFiles.ItemsSource = BuildFileRows(files.Where(file => file.Area == ChangeArea.Staged), staged: true);
        _updating = false;
        return files;
    }

    private void ShowFiles(VcsChange[] files, bool preserveSelection = false, bool refreshPreview = false)
    {
        var selected = preserveSelection
            ? ChangedFiles.SelectedItems.OfType<VcsChange>().Concat(StagedFiles.SelectedItems.OfType<VcsChange>()).ToArray()
            : [];
        var preview = _previewFile;
        _visibleScopeFiles = files;
        files = ApplyFileFilter();
        _updating = true;
        foreach (var file in selected)
        {
            var list = FilesList(file);
            if (list.Items.Contains(file))
                list.SelectedItems.Add(file);
        }
        if (preserveSelection && preview is not null && FilesList(preview).SelectedItems.Contains(preview))
        {
            _updating = false;
            if (refreshPreview)
                LoadFile(keepPreview: true);
            return;
        }
        var retained = ChangedFiles.SelectedItems.OfType<VcsChange>().FirstOrDefault()
            ?? StagedFiles.SelectedItems.OfType<VcsChange>().FirstOrDefault();
        _previewFile = retained ?? files.FirstOrDefault(file => _rememberedFile is { } remembered && file.Path == remembered.Path
            && file.Area == remembered.Area) ?? files.FirstOrDefault(file => file.Path == _rememberedFile?.Path)
            ?? files.FirstOrDefault();
        if (_previewFile is not null && !FilesList(_previewFile).Items.Contains(_previewFile))
            _previewFile = ChangedFiles.Items.OfType<VcsChange>().FirstOrDefault() ?? StagedFiles.Items.OfType<VcsChange>().FirstOrDefault();
        if (_previewFile is not null && retained is null)
            FilesList(_previewFile).SelectedItem = _previewFile;
        _updating = false;
        LoadFile(keepPreview: refreshPreview && preview == _previewFile);
    }

    private void SelectFile(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || sender is not ListBox list)
            return;
        if (e.AddedItems.Count > 0)
        {
            _updating = true;
            (ReferenceEquals(list, StagedFiles) ? ChangedFiles : StagedFiles).UnselectAll();
            _updating = false;
        }
        _previewFile = e.AddedItems.OfType<VcsChange>().LastOrDefault() ?? list.SelectedItem as VcsChange;
        LoadFile();
        UpdateWriteControls();
    }

    private ListBox FilesList(VcsChange file) => file.Area == ChangeArea.Staged ? StagedFiles : ChangedFiles;

    private async void LoadFile(bool keepPreview = false)
    {
        if (RepositoryTabs.SelectedItem is not VcsRepository repository || _previewFile is not { } file)
        {
            ResetRead();
            ResetDiff("没有可显示的文件差异。");
            return;
        }
        var commit = HistoryView.IsChecked == true ? (CommitList.SelectedItem as HistoryRow)?.Commit : null;
        var parent = commit is null ? null : ComparisonParent.SelectedItem as ParentChoice;
        var pair = ActiveComparison;
        _rememberedFile = file;
        keepPreview = keepPreview && _previewPatch is not null && DiffTitle.Text == file.Label;
        if (keepPreview)
        {
            _refreshingPreview = true;
            UpdateHunkButton();
        }
        else
        {
            FilesList(file).ScrollIntoView(file);
            ResetDiff("正在读取差异…");
            DiffTitle.Text = file.Label;
        }
        await RunAsync(async token =>
        {
            var patch = pair is null
                ? await VcsReader.PatchAsync(repository, file, commit, token, parent?.Id).ConfigureAwait(false)
                : await VcsReader.ComparePatchAsync(repository, pair, file, token).ConfigureAwait(false);
            return patch;
        }, patch =>
        {
            _refreshingPreview = false;
            var comparison = pair?.Label ?? (parent is not null ? $"{parent.Label} → {commit!.Abbreviation}"
                : commit?.Abbreviation ?? file.Group);
            if (keepPreview && _previewPatch == patch && comparison == _diffComparison)
            {
                UpdateHunkButton();
                return;
            }
            _previewPatch = patch;
            _diffComparison = comparison;
            EncodingChoice.IsEnabled = patch.IsRaw && patch.Content.Length > 0;
            RenderPatch(keepPosition: keepPreview);
        }, message =>
        {
            _refreshingPreview = false;
            _previewPatch = null;
            EncodingChoice.IsEnabled = false;
            UpdateHunkButton();
            DiffStatus.Text = message;
        });
    }

    private void ChangePatchEncoding(object sender, SelectionChangedEventArgs e) => RenderPatch();

    private void RenderPatch(bool keepPosition = false)
    {
        if (_previewPatch is not { } patch || RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;
        var scrollViewer = keepPosition ? SideBySide.Template?.FindName("DG_ScrollViewer", SideBySide) as ScrollViewer : null;
        var diffOffset = scrollViewer?.VerticalOffset ?? 0;
        var rawOffset = keepPosition ? RawDiff.VerticalOffset : 0;
        var decoded = VcsReader.DisplayPatch(patch, (DiffEncoding)EncodingChoice.SelectedIndex, repository.Kind, out _patchDecodingErrors);
        _pairedDiff = DiffLine.Parse(decoded);
        _hasDiff = !string.IsNullOrWhiteSpace(decoded);
        DiffStatus.Text = !_hasDiff ? "此文件没有可显示的文本差异。"
            : _patchDecodingErrors ? $"{_diffComparison} · 部分文字无法解码，可切换编码"
            : _pairedDiff.Length > 0 ? _diffComparison : $"{_diffComparison} · 统一差异";
        RawDiff.Text = decoded;
        UpdateDiffLayout(keepPosition: keepPosition);
        if (keepPosition)
        {
            scrollViewer?.ScrollToVerticalOffset(diffOffset);
            RawDiff.ScrollToVerticalOffset(rawOffset);
        }
        else
            RawDiff.ScrollToHome();
    }

    private void ResetDiff(string message)
    {
        _hasDiff = false;
        _refreshingPreview = false;
        _previewPatch = null;
        EncodingChoice.IsEnabled = false;
        DiffTitle.Text = "文件差异";
        DiffStatus.Text = message;
        _pairedDiff = [];
        RawDiff.Clear();
        UpdateDiffLayout();
    }

    private void ResetRead()
    {
        var pending = _request;
        _request = null;
        pending?.Cancel();
    }

    private async Task RunAsync<T>(Func<CancellationToken, Task<T>> read, Action<T> show, Action<string> error)
    {
        _request?.Cancel();
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        _request = request;
        try
        {
            var result = await read(request.Token);
            if (!_closed && ReferenceEquals(_request, request) && !request.IsCancellationRequested)
                show(result);
        }
        catch (OperationCanceledException)
        {
            if (!_closed && ReferenceEquals(_request, request))
                error("读取超时，请刷新重试。");
        }
        catch (Exception problem) when (problem is IOException or InvalidDataException or UnauthorizedAccessException
            or Win32Exception or XmlException)
        {
            if (!_closed && ReferenceEquals(_request, request))
                error(problem.Message);
        }
        finally
        {
            if (ReferenceEquals(_request, request))
                _request = null;
        }
    }

    private sealed record ParentChoice(string Id, string Label);
}
