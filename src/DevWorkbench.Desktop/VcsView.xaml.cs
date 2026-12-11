using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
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
    private CancellationTokenSource? _workingChangesRequest;
    private DispatcherOperation? _pendingHistorySelection;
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
    private Dictionary<VcsRepository, CommitDraft> _drafts = new();
    private DiffLine[] _pairedDiff = [];
    private VcsPatch? _previewPatch;
    private DiffEncoding _displayedDiffEncoding;
    private string _decodedDiffText = "";
    private bool _refreshingPreview;
    private bool _patchDecodingErrors;
    private string _diffComparison = "";
    private (VcsRepository Repository, string Commit)? _inlineCommit;

    public VcsView()
    {
        InitializeComponent();
        SetUpRepositoryTabStatus();
        SetUpSplitDiffDivider();
        SetUpContextMenus();
        SetUpDiffTextSelection();
        _fileFilterTimer.Tick += ApplyPendingFileFilter;
    }

    internal void Attach(DesktopSession session)
    {
        SetDiffLayout(session.ReadDiffLayout());
        SetDiffEncoding(session.ReadDiffEncoding());
        _drafts = session.CommitDrafts;
        _session = session;
    }

    internal string? CurrentDiffLayout => (DiffLayout.SelectedItem as ComboBoxItem)?.Tag as string;
    internal DiffEncoding CurrentDiffEncoding => (DiffEncoding)EncodingChoice.SelectedIndex;

    internal void SetDiffEncoding(DiffEncoding encoding) => EncodingChoice.SelectedIndex = (int)encoding;

    internal void SetDiffLayout(string? layout)
    {
        var item = DiffLayout.Items.OfType<ComboBoxItem>().FirstOrDefault(choice => Equals(choice.Tag, layout));
        if (item is not null)
            DiffLayout.SelectedItem = item;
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
        RecordOperation(repository, UiText.Get("项目认证设置"), usesDefault ? UiText.Get("此项目已改用默认认证。") : UiText.Get("已保存此项目的认证设置。"));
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
        ResetRead();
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
            RepositoryStatus.Text = workspace is null ? UiText.Get("选择 Git 或 SVN 仓库所在的文件夹。")
                : UiText.Format("{0}。请选择可用的工作区。", MainWindow.AvailabilityLabel(workspace.Availability));
            return;
        }
        Discover(workspace, previous);
    }

    internal void Close()
    {
        _closed = true;
        ResetRead();
        _ = _workingChangesRequest?.CancelAsync();
        _ = _repositoryTabStatusRequest?.CancelAsync();
        _ = _diffWidthRequest?.CancelAsync();
        _fileFilterTimer.Stop();
    }

    private async void Discover(WorkspaceRecord workspace, VcsRepository? previous)
    {
        if (previous is null)
            RepositoryStatus.Text = UiText.Get("正在查找 Git / SVN 仓库…");
        var openTabs = RepositoryTabs.ItemsSource as VcsRepository[] ?? [];
        var depth = _session?.ReadRepositoryScanDepth() ?? DesktopSession.DefaultRepositoryScanDepth;
        string? saved = null;
        try
        {
            saved = _session?.ReadRepository(workspace.Id);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        string[] openedSubmodules = [];
        try
        {
            openedSubmodules = _session?.ReadOpenedSubmodules(workspace.Id) ?? [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        await RunAsync(token => DiscoverWithSubmodulesAsync(workspace.Path, depth, openedSubmodules, openTabs, saved, token),
            discovered =>
            {
                var repositories = discovered.Select(repository => repository with { Session = _session }).ToArray();
                if (repositories.Length == 0)
                {
                    SetRepositories([]);
                    RepositoryStatus.Text = UiText.Format("在工作区扫描深度 {0} 内未找到 Git 或 SVN 仓库。", depth);
                    return;
                }
                var selection = repositories.FirstOrDefault(item => item == previous)
                    ?? repositories.FirstOrDefault(item => string.Equals(RepositoryKey(item), saved, StringComparison.OrdinalIgnoreCase))
                    ?? repositories[0];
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
        if (!Equals(RepositoryTabs.SelectedItem, selection))
        {
            SetDiffFocus(false);
            ResetWorkingChangesIndicator();
        }
        _updating = true;
        _repositoriesWithChanges.IntersectWith(repositories);
        if (RepositoryTabs.ItemsSource is not VcsRepository[] current || !current.SequenceEqual(repositories))
            RepositoryTabs.ItemsSource = repositories;
        RepositoryTabs.SelectedItem = selection;
        _updating = false;
        RepositoryBar.Visibility = repositories.Length > 0 && !_diffFocused ? Visibility.Visible : Visibility.Collapsed;
        WorkingView.IsEnabled = HistoryView.IsEnabled = selection is not null;
        Browser.Visibility = selection is null ? Visibility.Collapsed : Visibility.Visible;
        if (selection is null)
            ClearLists();
        UpdateWriteControls();
        RefreshOtherRepositoryTabs();
    }

    internal bool TryRefreshWhenIdle()
    {
        if (_closed || _writing || _openingGitAction || _comparingVersions || _request is not null)
            return false;
        if (RepositoryTabs.SelectedItem is VcsRepository repository)
        {
            RefreshOtherRepositoryTabs();
            if (ActiveComparison is not null && _previewPatch is not null && !_refreshingPreview)
                RefreshWorkingChangesIndicator(repository);
            else
                RefreshSelectedRepository();
        }
        else if (_workspace is { Availability: WorkspaceAvailability.Available } workspace)
            Discover(workspace, null);
        else
            return false;
        return true;
    }

    private void RefreshSelectedRepository()
    {
        if (ActiveComparison is not null && RepositoryTabs.SelectedItem is VcsRepository repository)
        {
            RefreshWorkingChangesIndicator(repository);
            LoadFile(keepPreview: true);
        }
        else
            LoadRepository((ComparisonParent.SelectedItem as ParentChoice)?.Id, refresh: true);
    }

    private void SelectRepository(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || _workspace is not { } workspace || RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;
        _repositorySelectionVersion++;
        ResetWorkingChangesIndicator();
        try
        {
            _session?.RememberRepository(workspace.Id, RepositoryKey(repository));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ToolTip = UiText.Format("无法保存仓库选择。{0}", error.Message);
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
        if (_updating || CommitList is null)
            return;
        _rememberedFile = null;
        LoadRepository();
    }

    private async void LoadRepository(string? preferredParent = null, bool refresh = false, bool revealReference = false)
    {
        if (RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;

        var history = HistoryView.IsChecked == true;
        if (!refresh)
        {
            ClearLists();
            SetHistoryLayout(history, repository.Kind == RepositoryKind.Git);
            SetWriteLayout(repository, history);
        }
        if (history)
        {
            RefreshWorkingChangesIndicator(repository);
            LoadHistory(repository, preferredParent, refresh, revealReference);
            return;
        }

        _ = _workingChangesRequest?.CancelAsync();
        if (!refresh)
            RepositoryStatus.Text = UiText.Get("正在读取工作区变更…");
        await RunAsync(async token =>
        {
            var status = VcsReader.WorkingAsync(repository, token);
            if (repository.Kind != RepositoryKind.Git)
                return (Status: await status, References: Array.Empty<VcsReference>(), Submodules: Array.Empty<SidebarSubmodule>());
            var refs = VcsReader.BrowseReferencesAsync(repository, token);
            var submodules = ReadSidebarSubmodulesAsync(repository, token);
            await Task.WhenAll(status, refs, submodules);
            return (Status: await status, References: await refs, Submodules: await submodules);
        }, data =>
        {
            var result = data.Status;
            SetReferenceList(data.References, null, data.Submodules);
            _working = result;
            SetRepositoryTabStatus(repository, result.Changes.Length > 0);
            SetWorkingChangesIndicator(result.Changes.Length);
            RepositoryStatus.Text = result.Changes.Length == 0 ? UiText.Format("{0} · 工作目录干净", result.Context)
                : UiText.Format("{0} · {1} 项变更", result.Context, result.Changes.Length);
            if (refresh && _visibleScopeFiles.SequenceEqual(result.Changes))
                LoadFile(keepPreview: true);
            else
                ShowFiles(result.Changes, preserveSelection: refresh, refreshPreview: refresh);
            UpdateWriteControls();
        }, message => RepositoryStatus.Text = message);
    }

    private void ResetWorkingChangesIndicator()
    {
        _ = _workingChangesRequest?.CancelAsync();
        SetWorkingChangesIndicator(null);
    }

    private void SetWorkingChangesIndicator(int? count)
    {
        WorkingView.Content = count is { } changes ? UiText.Format("工作区变更 ({0})", changes) : UiText.Get("工作区变更");
        if (count > 0)
            WorkingView.SetResourceReference(ForegroundProperty, "WorkbenchWarning");
        else
            WorkingView.ClearValue(ForegroundProperty);
    }

    private async void RefreshWorkingChangesIndicator(VcsRepository repository)
    {
        _ = _workingChangesRequest?.CancelAsync();
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        _workingChangesRequest = request;
        try
        {
            var status = await Task.Run(() => VcsReader.WorkingAsync(repository, request.Token), request.Token);
            if (!_closed && !request.IsCancellationRequested && Equals(RepositoryTabs.SelectedItem, repository))
            {
                SetRepositoryTabStatus(repository, status.Changes.Length > 0);
                SetWorkingChangesIndicator(status.Changes.Length);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or InvalidDataException
            or UnauthorizedAccessException or Win32Exception or XmlException)
        {
            // Keep the last known count if a background status read fails.
        }
        finally
        {
            if (ReferenceEquals(_workingChangesRequest, request))
                _workingChangesRequest = null;
        }
    }

    private void ResetHistoryScope()
    {
        _referenceName = null;
        _historyCount = HistoryPageSize;
        ResetHistorySearch();
        SetReferenceList([], null, []);
        _updating = true;
        ChangeDetails.IsChecked = true;
        _updating = false;
    }

    private void SetHistoryLayout(bool history, bool git)
    {
        UpdateHistoryPaneVisibility(history);
        ReferencePanel.Visibility = git ? Visibility.Visible : Visibility.Collapsed;
        GraphColumn.Visibility = git ? Visibility.Visible : Visibility.Collapsed;
        SetChangedFilePanelParent(git);
        ShowHistoryDetail();
    }

    private void UpdateHistoryPaneVisibility(bool history)
    {
        history = history && !_diffFocused;
        var previouslyVisible = HistoryPanel.Visibility == Visibility.Visible;
        if (previouslyVisible && !history)
            _historyHeight = HistoryRowHeight.Height;
        if (previouslyVisible != history)
            HistoryRowHeight.Height = history ? _historyHeight : GridLength.Auto;
        HistoryRowHeight.MinHeight = history ? 105 : 0;
        HistoryRowHeight.MaxHeight = double.PositiveInfinity;
        HistoryPanel.Visibility = HistorySplitter.Visibility = HistoryActions.Visibility =
            history ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SelectReference(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_updating || _writing || e.NewValue is not TreeViewItem { Tag: VcsReference reference }
            || RepositoryTabs.SelectedItem is not VcsRepository)
            return;

        ShowReferenceHistory(reference.Name);
    }

    private void ShowReferenceHistory(string referenceName, bool revealReference = false)
    {
        _referenceName = referenceName;
        _historyCount = HistoryPageSize;
        _rememberedCommit = null;
        _rememberedFile = null;
        _updating = true;
        HistoryView.IsChecked = true;
        _updating = false;
        LoadRepository(revealReference: revealReference);
    }

    private void LoadMoreHistory(object sender, RoutedEventArgs e)
    {
        if (RepositoryTabs.SelectedItem is VcsRepository repository)
        {
            _historyCount = Math.Min(_historyCount + HistoryPageSize, HistoryLimit);
            LoadHistory(repository);
        }
    }

    private async void LoadHistory(VcsRepository repository, string? preferredParent = null, bool refresh = false,
        bool revealReference = false)
    {
        var previousSelection = SelectedHistoryRows();
        var selectedIds = previousSelection.Select(row => row.Commit.Id).ToHashSet();
        var previousRows = refresh ? CommitList.ItemsSource as HistoryRow[] : null;
        var scope = _referenceName;
        if (!refresh)
        {
            ClearVersionComparison();
            RepositoryStatus.Text = UiText.Get("正在读取历史…");
            MoreHistoryButton.IsEnabled = false;
        }
        var count = _historyCount;
        var search = _historySearch;
        var author = _searchAuthor;
        await RunAsync(async token =>
        {
            var history = await VcsReader.HistoryAsync(repository, token, scope, count, search, author).ConfigureAwait(false);
            var submodules = repository.Kind == RepositoryKind.Git
                ? await ReadSidebarSubmodulesAsync(repository, token).ConfigureAwait(false) : [];
            var rows = previousRows is not null && previousRows.Length == history.Commits.Length
                && previousRows.Zip(history.Commits).All(pair => SameCommitData(pair.First.Commit, pair.Second)
                    && pair.First.Commit.References == pair.Second.References)
                ? previousRows
                : repository.Kind == RepositoryKind.Git && search.Length == 0 ? CommitGraph.Build(history.Commits)
                    : history.Commits.Select(commit => new HistoryRow(commit)).ToArray();
            return (History: history, Rows: rows, Submodules: submodules);
        }, result =>
        {
            var (history, rows, submodules) = result;
            _referenceName = history.Scope?.Name;
            var context = history.Scope?.Label ?? "SVN";
            RepositoryStatus.Text = search.Length > 0 ? UiText.Format("{0} 条匹配 · {1}", rows.Length, context)
                : rows.Length == 0 ? UiText.Get("此范围暂无历史记录。") : UiText.Format("{0} 条近期记录 · {1}", rows.Length, context);
            if (search.Length > 0 && repository.Kind == RepositoryKind.Svn)
                RepositoryStatus.Text += UiText.Format(" · 最近 {0} 条范围", count);
            GraphColumn.Visibility = repository.Kind == RepositoryKind.Git && search.Length == 0
                ? Visibility.Visible : Visibility.Collapsed;
            if (history.HasMore && count == HistoryLimit)
                RepositoryStatus.Text += UiText.Format(" · 已达 {0} 条显示上限", HistoryLimit);
            MoreHistoryButton.Visibility = history.HasMore && count < HistoryLimit ? Visibility.Visible : Visibility.Collapsed;
            MoreHistoryButton.IsEnabled = true;

            SetReferenceList(history.References, history.Scope, submodules, revealReference);
            if (!ReferenceEquals(rows, previousRows))
            {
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
            }

            // A commit and its parents identify the open comparison even when refs and graph lanes change.
            if (refresh && _previewPatch is not null && string.Equals(scope, _referenceName, StringComparison.Ordinal))
            {
                var current = SelectedHistoryRows();
                if (current.Length == previousSelection.Length
                    && current.Zip(previousSelection).All(pair => SameCommitData(pair.First.Commit, pair.Second.Commit)))
                    return;
            }

            LoadHistorySelection(preferredParent);
        }, message =>
        {
            RepositoryStatus.Text = message;
            MoreHistoryButton.IsEnabled = true;
        });
    }

    private static bool SameCommitData(VcsCommit left, VcsCommit right) =>
        left.Id == right.Id && left.Abbreviation == right.Abbreviation && left.Subject == right.Subject
        && left.Author == right.Author && left.Date == right.Date && left.Message == right.Message
        && (left.Parents ?? []).SequenceEqual(right.Parents ?? []);

    private void SelectCommit(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || !ReferenceEquals(e.Source, CommitList))
            return;

        ResetRead();
        _pendingHistorySelection ??= Dispatcher.InvokeAsync(() =>
        {
            _pendingHistorySelection = null;
            if (_closed || HistoryView.IsChecked != true)
                return;
            ClearVersionComparison();
            _rememberedFile = null;
            LoadHistorySelection();
        }, DispatcherPriority.DataBind);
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
        SetDiffFocus(false);
        _previewFile = null;
        ClearCommitOverview();
        SetFiles([]);
        ChangeDetails.IsChecked = true;
        ShowHistoryDetail();
        ResetDiff(UiText.Get("没有可显示的文件差异。"));
    }

    private void LoadCommit(string? preferredParent = null)
    {
        if (RepositoryTabs.SelectedItem is not VcsRepository repository || CommitList.SelectedItem is not HistoryRow row)
            return;
        var commit = row.Commit;
        var parents = (commit.Parents ?? []).Select((id, i) =>
            new ParentChoice(id, UiText.Format("父提交 {0} · {1}", i + 1, id[..10]))).ToArray();
        var previous = _rememberedCommit == commit.Id ? preferredParent ?? (ComparisonParent.SelectedItem as ParentChoice)?.Id : null;
        _rememberedCommit = commit.Id;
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
        ClearCommitOverview(UiText.Get("正在读取提交信息…"));
        ResetDiff(UiText.Get("正在读取变更文件…"));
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
        if (details || tree)
            SetDiffFocus(false);
        CommitOverview.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
        InlineTree.Visibility = tree ? Visibility.Visible : Visibility.Collapsed;
        ChangeBrowser.Visibility = details || tree ? Visibility.Collapsed : Visibility.Visible;
        UpdateComparisonPanes();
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
        _pendingHistorySelection?.Abort();
        _pendingHistorySelection = null;
        SetDiffFocus(false);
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
        _fileFilterTimer.Stop();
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
        var matchingPreview = preserveSelection && preview is not null
            ? files.FirstOrDefault(file => file.Path == preview.Path && file.Area == preview.Area
                && FilesList(file).Items.Contains(file))
            : null;
        var retained = ChangedFiles.SelectedItems.OfType<VcsChange>().FirstOrDefault()
            ?? StagedFiles.SelectedItems.OfType<VcsChange>().FirstOrDefault();
        _previewFile = matchingPreview ?? retained ?? files.FirstOrDefault(file => _rememberedFile is { } remembered && file.Path == remembered.Path
            && file.Area == remembered.Area) ?? files.FirstOrDefault(file => file.Path == _rememberedFile?.Path)
            ?? files.FirstOrDefault();
        if (_previewFile is not null && !FilesList(_previewFile).Items.Contains(_previewFile))
            _previewFile = ChangedFiles.Items.OfType<VcsChange>().FirstOrDefault() ?? StagedFiles.Items.OfType<VcsChange>().FirstOrDefault();
        if (_diffFocused && (preview?.Path != _previewFile?.Path || preview?.Area != _previewFile?.Area))
            SetDiffFocus(false);
        if (matchingPreview is not null && !FilesList(matchingPreview).SelectedItems.Contains(matchingPreview))
            FilesList(matchingPreview).SelectedItems.Add(matchingPreview);
        else if (_previewFile is not null && retained is null)
            FilesList(_previewFile).SelectedItem = _previewFile;
        _updating = false;
        LoadFile(keepPreview: refreshPreview && matchingPreview is not null);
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
            SetDiffFocus(false);
            ResetDiff(UiText.Get("没有可显示的文件差异。"));
            return;
        }
        var commit = HistoryView.IsChecked == true ? (CommitList.SelectedItem as HistoryRow)?.Commit : null;
        var parent = commit is null ? null : ComparisonParent.SelectedItem as ParentChoice;
        var pair = ActiveComparison;
        var options = CurrentDiffOptions;
        var encoding = CurrentDiffEncoding;
        var comparison = pair?.Label ?? (parent is not null ? $"{parent.Label} → {commit!.Abbreviation}"
            : commit?.Abbreviation ?? file.Group);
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
            ResetDiff(UiText.Get("正在读取差异…"));
            DiffTitle.Text = file.Label;
        }
        var existingPatch = keepPreview && encoding == _displayedDiffEncoding && comparison == _diffComparison ? _previewPatch : null;
        await RunAsync(async token =>
        {
            var patch = pair is null
                ? await VcsReader.PatchAsync(repository, file, commit, token, parent?.Id, options).ConfigureAwait(false)
                : await VcsReader.ComparePatchAsync(repository, pair, file, token, options).ConfigureAwait(false);
            return (Patch: patch, Preview: patch == existingPatch ? null : DecodeDiff(patch, encoding, repository.Kind, token));
        }, result =>
        {
            _refreshingPreview = false;
            _loadedDiffOptions = options;
            DiffStatus.ToolTip = null;
            if (result.Preview is null)
            {
                UpdateDiffTools();
                UpdateHunkButton();
                return;
            }
            _previewPatch = result.Patch;
            _diffComparison = comparison;
            EncodingChoice.IsEnabled = result.Patch.IsRaw && result.Patch.Content.Length > 0;
            RenderPatch(result.Preview, encoding, keepPosition: keepPreview);
        }, message =>
        {
            if (keepPreview)
            {
                // Keep the readable comparison, but prevent applying it until a fresh read succeeds.
                DiffStatus.ToolTip = message;
            }
            else
            {
                _refreshingPreview = false;
                _previewPatch = null;
                EncodingChoice.IsEnabled = false;
                DiffStatus.Text = message;
            }
            UpdateHunkButton();
        });
    }

    private async void ChangePatchEncoding(object sender, SelectionChangedEventArgs e)
    {
        var encoding = CurrentDiffEncoding;
        try
        {
            _session?.RememberDiffEncoding(encoding);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ToolTip = UiText.Format("无法保存设置。{0}", error.Message);
        }
        if (_previewPatch is not { } patch || RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;
        if (_refreshingPreview)
        {
            LoadFile(keepPreview: true);
            return;
        }
        _refreshingPreview = true;
        UpdateHunkButton();
        await RunAsync(token => Task.FromResult(DecodeDiff(patch, encoding, repository.Kind, token)), preview =>
        {
            _refreshingPreview = false;
            RenderPatch(preview, encoding);
        }, message =>
        {
            DiffStatus.ToolTip = message;
            UpdateHunkButton();
        });
    }

    private sealed record DecodedDiff(string Text, DiffLine[] Lines, bool HasDecodingErrors);

    private static DecodedDiff DecodeDiff(VcsPatch patch, DiffEncoding encoding, RepositoryKind kind, CancellationToken token)
    {
        var text = VcsReader.DisplayPatch(patch, encoding, kind, out var errors);
        return new(text, DiffLine.Parse(text, token), errors);
    }

    private void RenderPatch(DecodedDiff preview, DiffEncoding encoding, bool keepPosition = false)
    {
        var decoded = preview.Text;
        _patchDecodingErrors = preview.HasDecodingErrors;
        _displayedDiffEncoding = encoding;
        if (keepPosition && string.Equals(decoded, _decodedDiffText, StringComparison.Ordinal))
        {
            UpdateDiffStatus();
            UpdateHunkButton();
            return;
        }

        var scrollViewer = keepPosition ? SideBySide.Template?.FindName("DG_ScrollViewer", SideBySide) as ScrollViewer : null;
        var diffOffset = scrollViewer?.VerticalOffset ?? 0;
        var diffHorizontalOffset = scrollViewer?.HorizontalOffset ?? 0;
        var rawOffset = keepPosition ? RawDiff.VerticalOffset : 0;
        var rawHorizontalOffset = keepPosition ? RawDiff.HorizontalOffset : 0;
        _pairedDiff = preview.Lines;
        _hasDiff = !string.IsNullOrWhiteSpace(decoded);
        UpdateDiffStatus();
        _decodedDiffText = decoded;
        UpdateDiffLayout(keepPosition: keepPosition);
        if (keepPosition)
        {
            scrollViewer?.ScrollToVerticalOffset(diffOffset);
            scrollViewer?.ScrollToHorizontalOffset(diffHorizontalOffset);
            RawDiff.ScrollToVerticalOffset(rawOffset);
            RawDiff.ScrollToHorizontalOffset(rawHorizontalOffset);
        }
        else
            RawDiff.ScrollToHome();
    }

    private void UpdateDiffStatus() =>
        DiffStatus.Text = !_hasDiff ? UiText.Get("此文件没有可显示的文本差异。")
            : _patchDecodingErrors ? UiText.Format("{0} · 部分文字无法解码，可切换编码", _diffComparison)
            : _pairedDiff.Length > 0 ? _diffComparison : UiText.Format("{0} · 统一差异", _diffComparison);

    private void ResetDiff(string message)
    {
        _hasDiff = false;
        _refreshingPreview = false;
        _previewPatch = null;
        EncodingChoice.IsEnabled = false;
        DiffTitle.Text = UiText.Get("文件差异");
        DiffStatus.Text = message;
        DiffStatus.ToolTip = null;
        _pairedDiff = [];
        _decodedDiffText = "";
        RawDiff.Clear();
        UpdateDiffLayout();
    }

    private void ResetRead()
    {
        var pending = _request;
        _request = null;
        _ = pending?.CancelAsync();
    }

    private async Task RunAsync<T>(Func<CancellationToken, Task<T>> read, Action<T> show, Action<string> error)
    {
        ResetRead();
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        _request = request;
        try
        {
            var result = await Task.Run(() => read(request.Token), request.Token);
            if (!_closed && ReferenceEquals(_request, request) && !request.IsCancellationRequested)
                show(result);
        }
        catch (OperationCanceledException)
        {
            if (!_closed && ReferenceEquals(_request, request))
                error(UiText.Get("读取超时，请刷新重试。"));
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
