using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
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
    private RepositoryPreferences? _preferences;
    private RepositoryCredentials? _credentials;
    private VcsOperationLog? _operations;
    private WorkspaceRecord? _workspace;
    private readonly RepositoryRead _read = new();
    // Selecting a preview must not cancel the status read that validates the next write.
    private readonly RepositoryRead _postWriteRead = new();
    private CancellationTokenSource? _workingChangesRequest;
    private CancellationTokenSource? _svnBranchRequest;
    private bool _svnBranchReady;
    private VcsRepository? _svnBranchRepository;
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
    private readonly Dictionary<VcsRepository, CommitDraft> _drafts = new();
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

    internal void Attach(RepositoryPreferences preferences, RepositoryCredentials credentials, VcsOperationLog operations)
    {
        SetDiffLayout(preferences.ReadDiffLayout());
        SetDiffEncoding(preferences.ReadDiffEncoding());
        _preferences = preferences;
        RestoreDiffTools(preferences.ReadDiffTools());
        _credentials = credentials;
        _operations = operations;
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

    internal (RepositoryKind? Kind, bool Ready, bool SvnAdd, bool SvnCommit, bool History) RepositoryMenuState
    {
        get
        {
            var kind = (RepositoryTabs.SelectedItem as VcsRepository)?.Kind;
            var history = HistoryView.IsChecked == true;
            return (kind, !_writing && !_openingGitAction && !_comparingVersions,
                StageButton.IsEnabled, CommitButton.IsEnabled, history);
        }
    }

    private void NotifyRepositoryMenuChanged() => RepositoryMenuChanged?.Invoke();

    internal void ConfigureAuthentication()
    {
        if (_closed || !RepositoryMenuState.Ready || _credentials is not { } credentials
            || RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;

        if (!RepositoryAuthenticationDialog.Edit(Window.GetWindow(this), credentials, repository.Kind, repository, out var usesDefault)
            || !Equals(RepositoryTabs.SelectedItem, repository))
            return;
        RefreshSelectedRepository();
        RecordOperation(repository, UiText.Get("项目认证设置"), usesDefault ? UiText.Get("此项目已改用默认认证。") : UiText.Get("已保存此项目的认证设置。"));
    }

    internal void ShowRepositoryView(bool history)
    {
        if (RepositoryMenuState.Ready && RepositoryTabs.SelectedItem is VcsRepository)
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
        _repositoryTabUsage = workspace is { } activeWorkspace
            ? _preferences?.ReadRepositoryTabUsage(activeWorkspace.Id) ?? new() : new();
        var sort = _preferences?.ReadRepositoryTabSort(workspace?.Id ?? Guid.Empty) ?? "discovery";
        RepositorySort.SelectedItem = RepositorySort.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => Equals(item.Tag, sort)) ?? RepositorySort.Items[0];
        _read.Cancel();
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
        _read.Close();
        _postWriteRead.Close();
        if (ImagePreviewHost.Content is ImageComparisonView imageComparison)
            imageComparison.CancelAnalysis();
        _ = _workingChangesRequest?.CancelAsync();
        _ = _svnBranchRequest?.CancelAsync();
        _ = _repositoryTabStatusRequest?.CancelAsync();
        _ = _diffWidthRequest?.CancelAsync();
        _ = CancelCommitPreviewsAsync();
        _fileFilterTimer.Stop();
        _referenceFilterTimer.Stop();
        _ = _fileProjectionRequest?.CancelAsync();
        _fileProjectionRequest = null;
        _fileProjectionVersion++;
    }

    private async void Discover(WorkspaceRecord workspace, VcsRepository? previous)
    {
        _lastRepositoryRead = Stopwatch.GetTimestamp();
        if (previous is null)
            RepositoryStatus.SetText(() => UiText.Get("正在查找 Git / SVN 仓库…"));
        var openTabs = RepositoryTabs.ItemsSource as VcsRepository[] ?? [];
        var depth = _preferences?.ReadRepositoryScanDepth(workspace.Id) ?? RepositoryPreferences.DefaultRepositoryScanDepth;
        string? saved = null;
        try
        {
            saved = _preferences?.ReadRepository(workspace.Id);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        string[] openedSubmodules = [];
        try
        {
            openedSubmodules = _preferences?.ReadOpenedSubmodules(workspace.Id) ?? [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        await _read.RunAsync(token => DiscoverWithSubmodulesAsync(workspace.Path, depth, openedSubmodules, openTabs, saved, token),
            discovered =>
            {
                var repositories = discovered.Select(repository => repository with { Credentials = _credentials }).ToArray();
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

    private void SelectRepositorySort(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || _workspace is not { } workspace || RepositorySort.SelectedItem is not ComboBoxItem { Tag: string sort })
            return;
        _preferences?.RememberRepositoryTabSort(workspace.Id, sort);
        _repositoryTabUsage = _preferences?.ReadRepositoryTabUsage(workspace.Id) ?? new();
        if (RepositoryTabs.ItemsSource is VcsRepository[] repositories)
            SetRepositories(repositories, RepositoryTabs.SelectedItem as VcsRepository);
    }

    private VcsRepository[] SortRepositories(VcsRepository[] repositories) =>
        ((RepositorySort.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "name-ascending" => [.. repositories.OrderBy(repository => repository.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(repository => repository.Path, StringComparer.OrdinalIgnoreCase)],
            "name-descending" => [.. repositories.OrderByDescending(repository => repository.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(repository => repository.Path, StringComparer.OrdinalIgnoreCase)],
            "recent-use" => [.. repositories.OrderByDescending(repository => UsageFor(repository)?.LastUsed ?? DateTimeOffset.MinValue)
                .ThenBy(repository => repository.Name, StringComparer.OrdinalIgnoreCase)],
            "use-frequency" => [.. repositories.OrderByDescending(repository => UsageFor(repository)?.UseCount ?? 0)
                .ThenByDescending(repository => UsageFor(repository)?.LastUsed ?? DateTimeOffset.MinValue)
                .ThenBy(repository => repository.Name, StringComparer.OrdinalIgnoreCase)],
            _ => repositories
        };

    private RepositoryTabUsage? UsageFor(VcsRepository repository) =>
        _repositoryTabUsage.GetValueOrDefault(RepositoryKey(repository));

    private void SetRepositories(VcsRepository[] repositories, VcsRepository? selection = null)
    {
        if (!ReferenceEquals(RepositoryTabs.ItemsSource, repositories))
            VcsRepository.UpdateNames(repositories);
        repositories = SortRepositories(repositories);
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
        if (_closed || _writing || _openingGitAction || _comparingVersions || _read.IsBusy)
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
        try
        {
            _repositoryTabUsage = _preferences?.RememberRepositoryTabUse(workspace.Id, RepositoryKey(repository)) ?? new();
            if ((RepositorySort.SelectedItem as ComboBoxItem)?.Tag as string is "recent-use" or "use-frequency"
                && RepositoryTabs.ItemsSource is VcsRepository[] repositories)
                SetRepositories(repositories, repository);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ToolTip = UiText.Format("无法保存仓库使用记录。{0}", error.Message);
        }
        ResetWorkingChangesIndicator();
        try
        {
            _preferences?.RememberRepository(workspace.Id, RepositoryKey(repository));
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

    private void LoadRepository(string? preferredParent = null, bool refresh = false, string? branchToLocate = null,
        bool revealReference = false)
    {
        if (RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;

        var history = HistoryView.IsChecked == true;
        _lastRepositoryRead = Stopwatch.GetTimestamp();
        if (repository.Kind == RepositoryKind.Svn)
        {
            if (!ReferenceEquals(_svnBranchRepository, repository))
                SetSvnBranchLoading(repository);
            RefreshSvnBranch(repository);
        }
        else if (_svnBranchRepository is not null || _svnBranchReady)
        {
            _svnBranchRepository = null;
            _svnBranchReady = false;
            SvnBranchBar.Visibility = Visibility.Collapsed;
        }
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

        _ = LoadWorkingAsync(repository, refresh);
    }

    private Task LoadWorkingAsync(VcsRepository repository, bool refresh, bool afterWrite = false, bool workingOnly = false)
    {
        _ = _workingChangesRequest?.CancelAsync();
        if (!refresh)
            RepositoryStatus.SetText(() => UiText.Get("正在读取工作区变更…"));
        var previousTree = refresh ? _fileTree : null;
        var previous = _working;
        var query = FileFilter.Text;
        var collapsed = new HashSet<(string Path, bool Staged)>(_collapsedFolders);
        var reader = afterWrite ? _postWriteRead : _read;
        return reader.RunAsync(async token =>
        {
            var status = VcsReader.WorkingAsync(repository, token);
            VcsReference[]? references = null;
            SidebarSubmodule[] modules = [];
            var loadSidebar = repository.Kind == RepositoryKind.Git;
            if (loadSidebar && workingOnly)
            {
                var current = await status;
                loadSidebar = previous?.Index is not { } index || current.Index?.Head != index.Head
                    || current.Index.Branch != index.Branch || previous.Context != current.Context;
            }
            if (loadSidebar)
            {
                var refs = VcsReader.BrowseReferencesAsync(repository, token);
                var submodules = ReadSidebarSubmodulesAsync(repository, token);
                await Task.WhenAll(status, refs, submodules);
                references = await refs;
                modules = await submodules;
            }
            var result = await status;
            token.ThrowIfCancellationRequested();
            var tree = previousTree is not null && previousTree.Files.SequenceEqual(result.Changes)
                ? previousTree : new ChangeTree(result.Changes);
            var rows = tree == previousTree ? null : tree.Project(query, collapsed, token);
            return (Status: result, References: references, Submodules: modules, Tree: tree, Rows: rows);
        }, data =>
        {
            var result = data.Status;
            if (data.References is not null)
                SetReferenceList(data.References, null, data.Submodules);
            _working = result;
            SetRepositoryTabStatus(repository, result.Changes.Length > 0);
            SetWorkingChangesIndicator(result.Changes.Length);
            var changeCount = result.Changes.Length;
            var context = result.Context;
            RepositoryStatus.SetText(() => changeCount == 0 ? UiText.Format("{0} · 工作目录干净", context)
                : UiText.Format("{0} · {1} 项变更", context, changeCount));
            if (data.Rows is null)
                LoadFile(keepPreview: true);
            else
            {
                _fileTree = data.Tree;
                var sameFilter = query == FileFilter.Text && collapsed.SetEquals(_collapsedFolders);
                if (sameFilter || afterWrite)
                {
                    _fileFilterTimer.Stop();
                    _fileProjectionVersion++;
                    _ = _fileProjectionRequest?.CancelAsync();
                    var rows = sameFilter ? data.Rows : data.Tree.Project(FileFilter.Text, _collapsedFolders);
                    ApplyShownFiles(rows, preserveSelection: refresh, refreshPreview: refresh);
                }
                else
                    ShowFiles(result.Changes, preserveSelection: refresh, refreshPreview: refresh);
            }
            UpdateWriteControls();
        }, message =>
        {
            if (afterWrite)
            {
                _read.Cancel();
                ClearLists();
            }
            RepositoryStatus.Text = message;
        });
    }

    private void SetSvnBranchLoading(VcsRepository repository)
    {
        _svnBranchRepository = repository;
        _svnBranchReady = false;
        if (repository.Kind != RepositoryKind.Svn)
        {
            SvnBranchBar.Visibility = Visibility.Collapsed;
            return;
        }
        SvnBranchBar.Visibility = Visibility.Visible;
        SvnBranchPath.Text = UiText.Get("正在读取分支路径…");
        SvnBranchPath.ToolTip = null;
        SvnSwitchBranch.IsEnabled = false;
    }

    private void SetSvnBranch(VcsRepository repository, SvnLocation location)
    {
        _svnBranchRepository = repository;
        if (repository.Kind != RepositoryKind.Svn)
        {
            _svnBranchReady = false;
            SvnBranchBar.Visibility = Visibility.Collapsed;
            return;
        }
        _svnBranchReady = true;
        SvnBranchBar.Visibility = Visibility.Visible;
        SvnBranchPath.Text = VcsReader.SvnBranchPath(location);
        SvnBranchPath.ToolTip = location.Url;
        SvnSwitchBranch.IsEnabled = RepositoryMenuState.Ready;
    }

    private async void RefreshSvnBranch(VcsRepository repository)
    {
        _ = _svnBranchRequest?.CancelAsync();
        using var request = new CancellationTokenSource();
        _svnBranchRequest = request;
        try
        {
            var location = await VcsReader.SvnLocationAsync(repository, request.Token);
            if (!_closed && !request.IsCancellationRequested && Equals(RepositoryTabs.SelectedItem, repository))
                SetSvnBranch(repository, location);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or Win32Exception or XmlException)
        {
            if (!_closed && !request.IsCancellationRequested && Equals(RepositoryTabs.SelectedItem, repository))
            {
                _svnBranchReady = false;
                SvnBranchBar.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            if (ReferenceEquals(_svnBranchRequest, request))
                _svnBranchRequest = null;
        }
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

    private void ClearLists()
    {
        _postWriteRead.Cancel();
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

    private static bool IsRapidSelection(ref long? lastRead)
    {
        var previous = lastRead;
        lastRead = Stopwatch.GetTimestamp();
        return previous is { } last && Stopwatch.GetElapsedTime(last) < TimeSpan.FromMilliseconds(180);
    }

    private sealed record ParentChoice(string Id, string Label);
}
