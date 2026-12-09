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
    private (VcsRepository Repository, string Commit)? _inlineCommit;

    public VcsView() => InitializeComponent();

    internal void Attach(DesktopSession session) => _session = session;
    internal bool IsWriting => _writing;

    internal void ShowWorkspace(WorkspaceRecord? workspace, bool refresh = false)
    {
        if (_writing && workspace?.Id == _workspace?.Id && workspace?.Availability == _workspace?.Availability)
            return;
        if (_closed || !refresh && workspace?.Id == _workspace?.Id
            && workspace?.Availability == _workspace?.Availability && Repositories.ItemsSource is not null)
            return;

        var sameWorkspace = workspace?.Id == _workspace?.Id;
        var previous = sameWorkspace ? Repositories.SelectedItem as VcsRepository : null;
        _workspace = workspace;
        var pending = _request;
        _request = null;
        pending?.Cancel();
        SetRepositories([]);
        if (!sameWorkspace)
        {
            _rememberedCommit = null;
            _rememberedFile = null;
            FileFilter.Clear();
            ResetHistoryScope();
            ShowWriteStatus("");
            WorkingView.IsChecked = true;
        }

        if (workspace is not { Availability: WorkspaceAvailability.Available })
        {
            VcsRefresh.IsEnabled = false;
            RepositoryStatus.Text = workspace is null ? "从左上角「工程台」菜单打开工作区。" : "当前工作区不可用。";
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
        VcsRefresh.IsEnabled = true;
        RepositoryStatus.Text = "正在查找 Git / SVN 仓库…";
        await RunAsync(token => Task.Run(() => VcsReader.Discover(workspace.Path, token), token),
            repositories =>
            {
                if (repositories.Length == 0)
                {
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
                LoadRepository();
            }, message => RepositoryStatus.Text = message);
    }

    private void SetRepositories(VcsRepository[] repositories, VcsRepository? selection = null)
    {
        _updating = true;
        Repositories.ItemsSource = repositories;
        Repositories.SelectedItem = selection;
        _updating = false;
        Repositories.IsEnabled = repositories.Length > 0;
        RepositoryTabs.Visibility = repositories.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        WorkingView.IsEnabled = HistoryView.IsEnabled = selection is not null;
        Browser.Visibility = selection is null ? Visibility.Collapsed : Visibility.Visible;
        if (selection is null)
            ClearLists();
        UpdateWriteControls();
    }

    private void Refresh(object sender, RoutedEventArgs e) => ShowWorkspace(_workspace, refresh: true);

    private void SelectRepository(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || _workspace is not { } workspace || Repositories.SelectedItem is not VcsRepository repository)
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
        ShowWriteStatus("");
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

    private async void LoadRepository()
    {
        if (Repositories.SelectedItem is not VcsRepository repository)
            return;

        ClearLists();
        var history = HistoryView.IsChecked == true;
        SetHistoryLayout(history, repository.Kind == RepositoryKind.Git);
        SetWriteLayout(repository, history);
        if (history)
        {
            LoadHistory(repository);
            return;
        }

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
            ShowFiles(result.Changes);
            UpdateWriteControls();
        }, message => RepositoryStatus.Text = message);
    }

    private void ResetHistoryScope()
    {
        _referenceName = null;
        _historyCount = HistoryPageSize;
        ResetHistorySearch();
        _updating = true;
        ReferenceList.ItemsSource = null;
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

    private void SelectReference(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || _writing || ReferenceList.SelectedItem is not VcsReference reference
            || Repositories.SelectedItem is not VcsRepository repository)
            return;

        _referenceName = reference.Name;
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
        if (Repositories.SelectedItem is VcsRepository repository)
        {
            _historyCount = Math.Min(_historyCount + HistoryPageSize, HistoryLimit);
            LoadHistory(repository);
        }
    }

    private async void LoadHistory(VcsRepository repository)
    {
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
            CommitList.SelectedItem = rows.FirstOrDefault(row => row.Commit.Id == _rememberedCommit)
                ?? rows.FirstOrDefault();
            _updating = false;
            if (rows.Length > 0)
                LoadCommit();
            else
            {
                ClearCommitOverview();
                SetFiles([]);
                ResetDiff("没有可显示的文件差异。");
            }
        }, message =>
        {
            RepositoryStatus.Text = message;
            MoreHistoryButton.IsEnabled = true;
        });
    }

    private void SelectCommit(object sender, SelectionChangedEventArgs e)
    {
        if (_updating)
            return;
        if (CommitList.SelectedItems.Count != 1)
        {
            ShowHistoryDetail();
            UpdateGitToolbar();
            return;
        }
        ClearVersionComparison();
        _rememberedFile = null;
        LoadCommit();
    }

    private void LoadCommit()
    {
        if (Repositories.SelectedItem is not VcsRepository repository || CommitList.SelectedItem is not HistoryRow row)
            return;
        var commit = row.Commit;
        var parents = (commit.Parents ?? []).Select((id, i) =>
            new ParentChoice(id, $"父提交 {i + 1} · {id[..10]}")).ToArray();
        var previous = _rememberedCommit == commit.Id ? (ComparisonParent.SelectedItem as ParentChoice)?.Id : null;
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
        if (_updating || Repositories.SelectedItem is not VcsRepository repository || CommitList.SelectedItem is not HistoryRow row)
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
        var treeEnabled = history && _revisionPair is null && Repositories.SelectedItem is VcsRepository { Kind: RepositoryKind.Git }
            && CommitList.SelectedItems.Count == 1;
        FileTreeDetails.Visibility = Repositories.SelectedItem is VcsRepository { Kind: RepositoryKind.Git }
            ? Visibility.Visible : Visibility.Collapsed;
        FileTreeDetails.IsEnabled = treeEnabled;
        var details = history && CommitDetails.IsChecked == true;
        var tree = treeEnabled && FileTreeDetails.IsChecked == true;
        CommitOverview.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
        InlineTree.Visibility = tree ? Visibility.Visible : Visibility.Collapsed;
        ChangeBrowser.Visibility = details || tree ? Visibility.Collapsed : Visibility.Visible;
        if (tree && Repositories.SelectedItem is VcsRepository repository && CommitList.SelectedItem is HistoryRow row
            && _inlineCommit != (repository, row.Commit.Id))
        {
            _inlineCommit = (repository, row.Commit.Id);
            InlineTree.Content = new GitTreeView(repository, row.Commit);
        }
        ComparisonParent.Visibility = _revisionPair is null && !details && !tree && history && ComparisonParent.Items.Count > 1
            ? Visibility.Visible : Visibility.Collapsed;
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

    private void ShowFiles(VcsChange[] files, bool preserveSelection = false)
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
        LoadFile();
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

    private async void LoadFile()
    {
        if (Repositories.SelectedItem is not VcsRepository repository || _previewFile is not { } file)
        {
            ResetRead();
            ResetDiff("没有可显示的文件差异。");
            return;
        }
        var commit = HistoryView.IsChecked == true ? (CommitList.SelectedItem as HistoryRow)?.Commit : null;
        var parent = commit is null ? null : ComparisonParent.SelectedItem as ParentChoice;
        var pair = _revisionPair;
        _rememberedFile = file;
        FilesList(file).ScrollIntoView(file);
        ResetDiff("正在读取差异…");
        DiffTitle.Text = file.Label;
        await RunAsync(async token =>
        {
            var patch = pair is null
                ? await VcsReader.PatchAsync(repository, file, commit, token, parent?.Id).ConfigureAwait(false)
                : await VcsReader.ComparePatchAsync(repository, pair, file, token).ConfigureAwait(false);
            return (Patch: patch, Lines: DiffLine.Parse(patch));
        }, result =>
        {
            var (patch, lines) = result;
            _hasDiff = !string.IsNullOrWhiteSpace(patch);
            var hasText = lines.Length > 0;
            var comparison = pair?.Label ?? (parent is not null ? $"{parent.Label} → {commit!.Abbreviation}"
                : commit?.Abbreviation ?? file.Group);
            DiffStatus.Text = !_hasDiff ? "此文件没有可显示的文本差异。"
                : hasText ? comparison : $"{comparison} · 统一差异";
            _pairedDiff = lines;
            RawDiff.Text = patch;
            RawDiff.ScrollToHome();
            RawView.IsEnabled = hasText;
            ChangeDiffLayout(null, null);
            ToggleDiff(null, null);
        }, message => DiffStatus.Text = message);
    }

    private void ResetDiff(string message)
    {
        _hasDiff = false;
        DiffTitle.Text = "文件差异";
        DiffStatus.Text = message;
        SideBySide.ItemsSource = null;
        _pairedDiff = [];
        RawDiff.Clear();
        RawView.IsEnabled = false;
        PrepareHunkNavigation([]);
        ToggleDiff(null, null);
    }

    private void ToggleDiff(object? sender, RoutedEventArgs? e)
    {
        var sideBySide = _hasDiff && RawView.IsEnabled && RawView.IsChecked != true;
        SideBySide.Visibility = sideBySide ? Visibility.Visible : Visibility.Collapsed;
        RawDiff.Visibility = _hasDiff && !sideBySide ? Visibility.Visible : Visibility.Collapsed;
        UpdateHunkButton();
        UpdateImageButton();
        UpdateHunkNavigation();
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
