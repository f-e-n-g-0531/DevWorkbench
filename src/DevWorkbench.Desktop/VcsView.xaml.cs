using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using System.Xml;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class VcsView : UserControl
{
    private const int HistoryPageSize = 100;
    private const int HistoryLimit = 1000;
    private static readonly TimeSpan AutomaticRefreshInterval = TimeSpan.FromSeconds(30);
    private long? _lastRepositoryRead;
    private long? _lastCommitRead;
    private long? _lastFileRead;
    private DesktopSession? _session;
    private WorkspaceRecord? _workspace;
    private CancellationTokenSource? _request;
    private CancellationTokenSource? _workingChangesRequest;
    private DispatcherOperation? _pendingHistorySelection;
    private bool _individualHistorySelection;
    private bool _updating;
    private bool _closed;
    private bool _hasDiff;
    private VcsChange? _rememberedFile;
    private VcsChange? _previewFile;
    private string? _rememberedCommit;
    private string? _referenceName;
    private string? _historyStashId;
    private string? _selectedBranchName;
    private int _historyCount = HistoryPageSize;
    private GridLength _historyHeight = new(1, GridUnitType.Star);
    private VcsWorkingState? _working;
    private bool _writing;
    private VcsRepository? _draftRepository;
    private Dictionary<VcsRepository, CommitDraft> _drafts = new();
    private DiffLine[] _pairedDiff = [];
    private DiffLine[] _inlineDiff = [];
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
        SetUpDiffActions();
        _fileFilterTimer.Tick += ApplyPendingFileFilter;
        _referenceFilterTimer.Tick += ApplyPendingReferenceFilter;
    }

    internal void Attach(DesktopSession session)
    {
        SetDiffLayout(session.ReadDiffLayout());
        SetDiffEncoding(session.ReadDiffEncoding());
        _drafts = session.CommitDrafts;
        _session = session;
    }

    internal void RefreshLanguage()
    {
        FocusDiffButton.Content = UiText.Get(_diffFocused ? "退出专注" : "专注对比");
        ExpandHistoryDetail.ToolTip = UiText.Get(_historyDetailMaximized ? "恢复提交历史" : "最大化提交详情");
        UpdateDiffTools();
        UpdateHunkButton();
        if (_diffFileLabel is null)
            DiffTitle.Text = UiText.Get("文件差异");
        if (_previewPatch is not null)
            UpdateDiffStatus();
        if (RepositoryTabs.SelectedItem is VcsRepository repository)
        {
            var git = repository.Kind == RepositoryKind.Git;
            StageButton.Content = UiText.Get(git ? "暂存所选" : "加入版本控制");
            CommitIdentityLabel.Text = git ? "SHA" : UiText.Get("提交 / 修订");
            UpdateWriteControls();
        }
    }

    internal string? CurrentDiffLayout => (DiffLayout.SelectedItem as ComboBoxItem)?.Tag as string;
    internal string? SelectedRepositoryPath => (RepositoryTabs.SelectedItem as VcsRepository)?.Path;

    internal void ChooseRepository()
    {
        if (!RepositoryMenuState.Ready || !RepositoryTabs.HasItems)
            return;
        var dialog = new QuickRepositoryDialog(RepositoryTabs.Items.OfType<VcsRepository>(), RepositoryTabs.SelectedItem as VcsRepository)
        {
            Owner = Window.GetWindow(this)
        };
        if (dialog.ShowDialog() == true && dialog.SelectedRepository is { } repository && RepositoryTabs.Items.Contains(repository))
        {
            RepositoryTabs.SelectedItem = repository;
            RepositoryTabs.ScrollIntoView(repository);
        }
    }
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
            RepositoryStatus.SetText(() => workspace is null ? UiText.Get("选择 Git 或 SVN 仓库所在的文件夹。")
                : UiText.Format("{0}。请选择可用的工作区。", MainWindow.AvailabilityLabel(workspace.Availability)));
            return;
        }
        Discover(workspace, previous);
    }

    internal void Close()
    {
        _closed = true;
        ResetRead();
        if (ImagePreviewHost.Content is ImageComparisonView imageComparison)
            imageComparison.CancelAnalysis();
        _ = _workingChangesRequest?.CancelAsync();
        _ = _repositoryTabStatusRequest?.CancelAsync();
        _ = _diffWidthRequest?.CancelAsync();
        _ = CancelCommitPreviewsAsync();
        _fileFilterTimer.Stop();
        _referenceFilterTimer.Stop();
    }

    private async void Discover(WorkspaceRecord workspace, VcsRepository? previous)
    {
        _lastRepositoryRead = Stopwatch.GetTimestamp();
        if (previous is null)
            RepositoryStatus.SetText(() => UiText.Get("正在查找 Git / SVN 仓库…"));
        var openTabs = RepositoryTabs.ItemsSource as VcsRepository[] ?? [];
        var depth = _session?.ReadRepositoryScanDepth(workspace.Id) ?? DesktopSession.DefaultRepositoryScanDepth;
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
                    RepositoryStatus.SetText(() => UiText.Format("在工作区扫描深度 {0} 内未找到 Git 或 SVN 仓库。", depth));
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
        var tabsChanged = RepositoryTabs.ItemsSource is not VcsRepository[] current || !current.SequenceEqual(repositories);
        if (tabsChanged)
        {
            _repositoriesWithChanges.IntersectWith(repositories);
            RepositoryTabs.ItemsSource = repositories;
        }
        RepositoryTabs.SelectedItem = selection;
        _updating = false;
        RepositoryBar.Visibility = repositories.Length > 0 && !_diffFocused ? Visibility.Visible : Visibility.Collapsed;
        WorkingView.IsEnabled = HistoryView.IsEnabled = selection is not null;
        Browser.Visibility = selection is null ? Visibility.Collapsed : Visibility.Visible;
        if (selection is null)
            ClearLists();
        UpdateWriteControls();
        RefreshOtherRepositoryTabs(restart: tabsChanged, force: true);
    }

    private bool HasReusablePreview => !_refreshingPreview && DiffStatus.ToolTip is null &&
        (_previewPatch is not null || _imagePreview is { Before.Error: null, After.Error: null }
            || _fileComparison is { Before.Error: null, After.Error: null });

    internal bool TryRefreshWhenIdle(bool automatic = false)
    {
        if (_closed || _writing || _openingGitAction || _comparingVersions || _request is not null)
            return false;
        if (automatic && (_workingChangesRequest is not null || _pendingHistorySelection is not null
            || _lastRepositoryRead is { } last && Stopwatch.GetElapsedTime(last) < AutomaticRefreshInterval))
            return false;
        if (RepositoryTabs.SelectedItem is VcsRepository repository)
        {
            _lastRepositoryRead = Stopwatch.GetTimestamp();
            RefreshOtherRepositoryTabs();
            if (ActiveComparison is { ToWorkingTree: false } && HasReusablePreview)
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
            if (ActiveComparison is { ToWorkingTree: true } pair)
                LoadWorkingTreeComparison(repository, pair, refresh: true);
            else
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

    private async void LoadRepository(string? preferredParent = null, bool refresh = false, string? branchToLocate = null,
        bool revealReference = false)
    {
        if (RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;

        var history = HistoryView.IsChecked == true;
        _lastRepositoryRead = Stopwatch.GetTimestamp();
        if (!refresh)
        {
            ClearLists();
            SetHistoryLayout(history, repository.Kind == RepositoryKind.Git);
            SetWriteLayout(repository, history);
        }
        if (history)
        {
            RefreshWorkingChangesIndicator(repository);
            LoadHistory(repository, preferredParent, refresh, branchToLocate, revealReference);
            return;
        }

        _ = _workingChangesRequest?.CancelAsync();
        if (!refresh)
            RepositoryStatus.SetText(() => UiText.Get("正在读取工作区变更…"));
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
            var changeCount = result.Changes.Length;
            var context = result.Context;
            RepositoryStatus.SetText(() => changeCount == 0 ? UiText.Format("{0} · 工作目录干净", context)
                : UiText.Format("{0} · {1} 项变更", context, changeCount));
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
        WorkingCount.Text = count?.ToString() ?? "";
        WorkingCountBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(WorkingView, count is { } changes
            ? UiText.Format("工作区变更 ({0})", changes) : UiText.Get("工作区变更"));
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
        _selectedBranchName = null;
        _historyCount = HistoryPageSize;
        ResetHistorySearch();
        SetReferenceList([], null, []);
        _updating = true;
        ChangeDetails.IsChecked = true;
        _updating = false;
    }

    private void SetHistoryLayout(bool history, bool git)
    {
        if (!history)
            _historyDetailMaximized = false;
        UpdateHistoryPaneVisibility(history);
        ReferencePanel.Visibility = git ? Visibility.Visible : Visibility.Collapsed;
        SetChangedFilePanelParent(git);
        ShowHistoryDetail();
    }

    private void UpdateHistoryPaneVisibility(bool history)
    {
        var showDetails = history && !_diffFocused;
        history = showDetails && !_historyDetailMaximized;
        var previouslyVisible = HistoryPanel.Visibility == Visibility.Visible;
        if (previouslyVisible && !history)
            _historyHeight = HistoryRowHeight.Height;
        if (previouslyVisible != history)
            HistoryRowHeight.Height = history ? _historyHeight : GridLength.Auto;
        HistoryRowHeight.MinHeight = history ? 105 : 0;
        HistoryRowHeight.MaxHeight = double.PositiveInfinity;
        HistoryPanel.Visibility = HistorySplitter.Visibility = history ? Visibility.Visible : Visibility.Collapsed;
        HistoryActions.Visibility = showDetails ? Visibility.Visible : Visibility.Collapsed;
        ExpandHistoryDetail.ToolTip = UiText.Get(_historyDetailMaximized ? "恢复提交历史" : "最大化提交详情");
    }

    private void SelectReference(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_updating || _writing || e.NewValue is not TreeViewItem { Tag: VcsReference reference }
            || RepositoryTabs.SelectedItem is not VcsRepository repository || repository != _referenceRepository)
            return;

        if (reference.IsBranch)
            LocateBranch(reference.Name, reference.Target);
        else
            ShowReferenceHistory(reference.Name, reference.Group == "贮藏" ? reference.Target : null);
    }

    private void LocateBranch(string name, string? target = null, bool revealReference = false)
    {
        _selectedBranchName = name;
        if (_historyDetailMaximized)
        {
            _historyDetailMaximized = false;
            UpdateHistoryPaneVisibility(true);
        }
        var searching = _historySearch.Length != 0;
        if (searching)
            ResetHistorySearch();
        if (!revealReference && !searching && HistoryView.IsChecked == true && string.IsNullOrEmpty(_referenceName)
            && _request is null && ActiveComparison is null
            && CommitList.ItemsSource is HistoryRow[] rows && rows.FirstOrDefault(row => row.Commit.Id == target) is { } tip)
        {
            SelectBranchTip(tip);
            return;
        }

        if (searching || !string.IsNullOrEmpty(_referenceName))
            _historyCount = HistoryPageSize;
        _referenceName = null;
        _rememberedCommit = null;
        _rememberedFile = null;
        _updating = true;
        HistoryView.IsChecked = true;
        _updating = false;
        LoadRepository(branchToLocate: name, revealReference: revealReference);
    }

    private void SelectBranchTip(HistoryRow tip)
    {
        if (CommitList.SelectedItems.Count != 1 || !ReferenceEquals(CommitList.SelectedItem, tip))
        {
            CommitList.SelectedItems.Clear();
            CommitList.SelectedItem = tip;
        }
        CommitList.CurrentItem = tip;
        CommitList.ScrollIntoView(tip);
    }

    private void ShowReferenceHistory(string referenceName, string? stashId = null)
    {
        _referenceName = referenceName;
        _historyStashId = stashId;
        _selectedBranchName = null;
        _historyCount = HistoryPageSize;
        _rememberedCommit = null;
        _rememberedFile = null;
        _updating = true;
        HistoryView.IsChecked = true;
        _updating = false;
        LoadRepository();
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
        string? branchToLocate = null, bool revealReference = false)
    {
        var previousSelection = SelectedHistoryRows();
        var selectedIds = previousSelection.Select(row => row.Commit.Id).ToHashSet();
        var previousRows = refresh ? CommitList.ItemsSource as HistoryRow[] : null;
        var scope = _referenceName;
        var stashId = scope is null ? null : _historyStashId;
        if (!refresh)
        {
            ClearVersionComparison();
            RepositoryStatus.SetText(() => UiText.Get("正在读取历史…"));
            MoreHistoryButton.IsEnabled = false;
        }
        var count = _historyCount;
        var search = _historySearch;
        var author = _searchAuthor;
        var branchHistory = repository.Kind == RepositoryKind.Git ? GetBranchHistory(repository) : null;
        var hidden = branchHistory?.Preferences.Hidden.ToHashSet(StringComparer.Ordinal);
        var filtered = branchHistory?.Filtered.ToHashSet(StringComparer.Ordinal);
        await RunAsync(async token =>
        {
            var historyRead = VcsReader.HistoryAsync(repository, token, scope, count, search, author, hidden, filtered, stashId);
            var submodulesRead = repository.Kind == RepositoryKind.Git
                ? ReadSidebarSubmodulesAsync(repository, token) : Task.FromResult(Array.Empty<SidebarSubmodule>());
            await Task.WhenAll(historyRead, submodulesRead).ConfigureAwait(false);
            var history = await historyRead.ConfigureAwait(false);
            var submodules = await submodulesRead.ConfigureAwait(false);
            var branch = branchToLocate is null ? null : history.References.FirstOrDefault(item => item.Name == branchToLocate);
            var loadedCount = count;
            if (branch?.Target is { } target && history.HasMore && loadedCount < HistoryLimit && search.Length == 0
                && hidden?.Contains(branch.Name) != true && (filtered is not { Count: > 0 } || filtered.Contains(branch.Name))
                && !history.Commits.Any(commit => commit.Id == target))
            {
                loadedCount = HistoryLimit;
                history = await VcsReader.HistoryAsync(repository, token, scope, loadedCount, search, author, hidden, filtered, stashId)
                    .ConfigureAwait(false);
                branch = history.References.FirstOrDefault(item => item.Name == branchToLocate);
            }
            // A filtered or older tip may be outside the all-commits window. Keep saved filters intact.
            if (branch?.Target is { } requested && !history.Commits.Any(commit => commit.Id == requested))
            {
                loadedCount = HistoryPageSize;
                history = await VcsReader.HistoryAsync(repository, token, branch.Name, loadedCount,
                    hiddenBranches: hidden).ConfigureAwait(false);
                branch = history.Scope?.Name == branch.Name ? history.Scope : null;
            }
            var rows = previousRows is not null && previousRows.Length == history.Commits.Length
                && previousRows.Zip(history.Commits).All(pair => SameCommitData(pair.First.Commit, pair.Second)
                    && pair.First.Commit.References == pair.Second.References)
                ? previousRows
                : repository.Kind == RepositoryKind.Git && search.Length == 0 ? CommitGraph.Build(history.Commits)
                    : history.Commits.Select(commit => new HistoryRow(commit)).ToArray();
            var branchTip = branch?.Target is { } id ? rows.FirstOrDefault(row => row.Commit.Id == id) : null;
            return (History: history, Rows: rows, Submodules: submodules, Count: loadedCount, BranchTip: branchTip);
        }, result =>
        {
            var (history, rows, submodules, loadedCount, branchTip) = result;
            _historyCount = loadedCount;
            _referenceName = history.Scope?.Name;
            _historyStashId = history.Scope is { Group: "贮藏" } stash ? stash.Target : null;
            var activeFilters = history.Scope is { Target: null } && filtered is { Count: > 0 }
                ? history.References.Count(item => item.IsBranch && filtered.Contains(item.Name) && hidden?.Contains(item.Name) != true) : 0;
            RepositoryStatus.SetText(() =>
            {
                var context = history.IsRevisionLookup ? UiText.Get("版本查询") : activeFilters > 0
                    ? UiText.Format("已筛选 {0} 个分支", activeFilters)
                    : history.Scope is { Name.Length: 0 } ? UiText.Get("全部提交") : history.Scope?.Label ?? "SVN";
                var text = search.Length > 0 ? UiText.Format("{0} 条匹配 · {1}", rows.Length, context)
                    : rows.Length == 0 ? UiText.Get("此范围暂无历史记录。") : UiText.Format("{0} 条近期记录 · {1}", rows.Length, context);
                if (search.Length > 0 && repository.Kind == RepositoryKind.Svn && !history.IsRevisionLookup)
                    text += UiText.Format(" · 最近 {0} 条范围", loadedCount);
                if (history.HasMore && loadedCount == HistoryLimit)
                    text += UiText.Format(" · 已达 {0} 条显示上限", HistoryLimit);
                return text;
            });
            MoreHistoryButton.Visibility = history.HasMore && loadedCount < HistoryLimit ? Visibility.Visible : Visibility.Collapsed;
            MoreHistoryButton.IsEnabled = true;

            SetReferenceList(history.References, history.Scope, submodules, revealReference);
            if (!ReferenceEquals(rows, previousRows))
            {
                _updating = true;
                CommitSubjectColumn.MinWidth = 160 + rows.Select(row => row.GraphWidth).DefaultIfEmpty().Max();
                CommitList.ItemsSource = rows;
                var restored = branchToLocate is null ? rows.Where(row => selectedIds.Contains(row.Commit.Id)).ToArray() : [];
                if (restored.Length > 1)
                {
                    foreach (var row in restored)
                        CommitList.SelectedItems.Add(row);
                }
                else if (branchToLocate is null)
                {
                    CommitList.SelectedItem = restored.FirstOrDefault()
                        ?? rows.FirstOrDefault(row => row.Commit.Id == _rememberedCommit) ?? rows.FirstOrDefault();
                }
                else if (branchTip is not null)
                    SelectBranchTip(branchTip);
                _updating = false;
            }
            if (branchToLocate is not null && branchTip is null)
                RepositoryStatus.SetText(() => UiText.Get("找不到该分支的最新提交，请刷新后重试。"));

            // A commit and its parents identify the open comparison even when refs and graph lanes change.
            if (refresh && HasReusablePreview && string.Equals(scope, _referenceName, StringComparison.Ordinal))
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

        _individualHistorySelection = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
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
            if (CommitList.Items.IndexOf(rows[^1]) - CommitList.Items.IndexOf(rows[0]) + 1 != rows.Length)
                _individualHistorySelection = true;
            LoadHistorySelectionRange(repository, rows);
            return;
        }
        _individualHistorySelection = false;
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
        ResetDiff("没有可显示的文件差异。");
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
            ShowCommitOverview(repository, commit, parent?.Id, result.Details, result.Files);
            CommitInfo.ScrollToHome();
            ShowFiles(result.Files);
        }, message =>
        {
            ClearCommitOverview(message);
            ResetDiff(message);
        }, defer: IsRapidSelection(ref _lastCommitRead));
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

    private async void LoadFile(bool keepPreview = false)
    {
        if (RepositoryTabs.SelectedItem is not VcsRepository repository || _previewFile is not { } file)
        {
            ResetRead();
            SetDiffFocus(false);
            ResetDiff("没有可显示的文件差异。");
            return;
        }
        var commit = file.SourceCommit ?? _fileHistoryCommit ?? (HistoryView.IsChecked == true ? (CommitList.SelectedItem as HistoryRow)?.Commit : null);
        var parent = commit is null || file.SourceCommit is not null ? null : ComparisonParent.SelectedItem as ParentChoice;
        var pair = ActiveComparison;
        var options = CurrentDiffOptions;
        var encoding = CurrentDiffEncoding;
        var comparison = pair?.Label ?? (parent is not null ? $"{parent.Label} → {commit!.Abbreviation}"
            : commit?.Abbreviation ?? file.Group);
        _rememberedFile = file;
        if (VcsReader.CanPreviewImage(file))
        {
            await LoadImagePreviewAsync(repository, file, commit, parent?.Id, pair, comparison, keepPreview);
            return;
        }
        var canCompare = VcsReader.CanCompareFileContents(file);
        var format = canCompare ? VcsReader.KnownFileComparisonFormat(file.Path) : null;
        var versions = canCompare && file.Area == ChangeArea.History
            ? HistoryFileVersions(repository, file, commit, parent?.Id, pair) : default;
        keepPreview = keepPreview && (_previewPatch is not null || _fileComparison is not null)
            && _diffFileLabel == file.Label && comparison == _diffComparison;
        if (keepPreview)
        {
            _refreshingPreview = true;
            UpdateHunkButton();
        }
        else
        {
            FilesList(file).ScrollIntoView(file);
            ResetDiff(UiText.Get("正在读取差异…"));
            SetDiffTitle(file);
        }
        var existingPatch = keepPreview && encoding == _displayedDiffEncoding && comparison == _diffComparison ? _previewPatch : null;
        var previousComparison = _fileComparison;
        await RunAsync<(VcsPatch? Patch, DecodedDiff? Preview, FileComparison? Files)>(async token =>
        {
            if (format is { } known)
                return (null, null, await CompareContents(known, token));
            var patch = pair is null
                ? await VcsReader.PatchAsync(repository, file, commit, token, parent?.Id, options).ConfigureAwait(false)
                : await VcsReader.ComparePatchAsync(repository, pair, file, token, options).ConfigureAwait(false);
            if (canCompare && patch.IsBinary)
                return (null, null, await CompareContents(FileComparisonFormat.Binary, token));
            return (patch, patch == existingPatch ? null : await DecodeDiffAsync(repository, patch, encoding, token), null);
        }, result =>
        {
            _refreshingPreview = false;
            _loadedDiffOptions = options;
            DiffStatus.ToolTip = null;
            if (result.Files is { } files)
            {
                if (_previewPatch is not null)
                {
                    ResetDiff("");
                    SetDiffTitle(file);
                }
                _diffComparison = comparison;
                ShowFileComparison(files, comparison);
                return;
            }
            if (_fileComparison is not null)
                ClearFileComparison();
            if (result.Preview is null)
            {
                UpdateDiffTools();
                UpdateHunkButton();
                return;
            }
            _previewPatch = result.Patch;
            _diffComparison = comparison;
            EncodingChoice.IsEnabled = result.Patch is { IsRaw: true, Content.Length: > 0 };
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
        }, defer: !keepPreview && IsRapidSelection(ref _lastFileRead));

        async Task<FileComparison> CompareContents(FileComparisonFormat kind, CancellationToken token) =>
            await VcsReader.ReadFileComparisonAsync(repository, file, versions, pair?.ToWorkingTree == true,
                kind, previousComparison, token).ConfigureAwait(false);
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
        await RunAsync(token => DecodeDiffAsync(repository, patch, encoding, token), preview =>
        {
            _refreshingPreview = false;
            RenderPatch(preview, encoding);
        }, message =>
        {
            DiffStatus.ToolTip = message;
            UpdateHunkButton();
        });
    }

    private sealed record DecodedDiff(string Text, DiffLine[] Paired, DiffLine[] Inline, bool HasDecodingErrors);

    private static async Task<DecodedDiff> DecodeDiffAsync(VcsRepository repository, VcsPatch patch, DiffEncoding encoding,
        CancellationToken token)
    {
        var text = VcsReader.DisplayPatch(patch, encoding, repository.Kind, out var errors);
        var paired = DiffLine.Parse(text, token);
        await VcsReader.CompleteHunkTitlesAsync(repository, patch, paired, encoding, token).ConfigureAwait(false);
        return new(text, paired, DiffLine.ToInline(paired, token), errors);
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
        _pairedDiff = preview.Paired;
        _inlineDiff = preview.Inline;
        var added = 0;
        var removed = 0;
        foreach (var line in preview.Paired)
        {
            if (line.Added) added++;
            if (line.Removed) removed++;
        }
        DiffAdded.Text = $"+{added}";
        DiffRemoved.Text = $"−{removed}";
        DiffCounts.Visibility = added + removed > 0 ? Visibility.Visible : Visibility.Collapsed;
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

    private string? _diffFileLabel;

    private void SetDiffTitle(VcsChange? file)
    {
        _diffFileLabel = file?.Label;
        DiffTitle.Text = file?.DisplayName ?? UiText.Get("文件差异");
        DiffTitle.ToolTip = _diffFileLabel;
        var path = file?.Path.TrimEnd('/') ?? "";
        var slash = path.LastIndexOf('/');
        DiffDirectory.Text = file?.OldPath is not null ? file.Label : slash > 0 ? path[..slash] : "";
    }

    private void ResetDiff(string message)
    {
        _hasDiff = false;
        ClearFileComparison();
        ClearImagePreview();
        _refreshingPreview = false;
        _previewPatch = null;
        EncodingChoice.IsEnabled = false;
        SetDiffTitle(null);
        DiffCounts.Visibility = Visibility.Collapsed;
        DiffStatus.SetText(() => UiText.Get(message));
        DiffStatus.ToolTip = null;
        _pairedDiff = [];
        _inlineDiff = [];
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

    private static bool IsRapidSelection(ref long? lastRead)
    {
        var previous = lastRead;
        lastRead = Stopwatch.GetTimestamp();
        return previous is { } last && Stopwatch.GetElapsedTime(last) < TimeSpan.FromMilliseconds(180);
    }

    private async Task RunAsync<T>(Func<CancellationToken, Task<T>> read, Action<T> show, Action<string> error,
        bool defer = false)
    {
        ResetRead();
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        _request = request;
        try
        {
            // Keep the first click immediate. Superseded selections can cancel before a process starts.
            if (defer)
                await Task.Delay(110, request.Token);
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
