using System.Diagnostics;
using System.Windows.Threading;
using System.Windows.Input;
using System.Windows;
using System.Windows.Controls;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private void ResetHistoryScope(bool clearReferences = true)
    {
        _referenceName = null;
        _selectedBranchName = null;
        _historyCount = HistoryPageSize;
        ResetHistorySearch();
        if (clearReferences)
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
            && !_read.IsBusy && ActiveComparison is null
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
        await _read.RunAsync(async token =>
        {
            var historyRead = RepositoryHistory.HistoryAsync(repository, token, scope, count, search, author, hidden, filtered, stashId);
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
                history = await RepositoryHistory.HistoryAsync(repository, token, scope, loadedCount, search, author, hidden, filtered, stashId)
                    .ConfigureAwait(false);
                branch = history.References.FirstOrDefault(item => item.Name == branchToLocate);
            }
            // A filtered or older tip may be outside the all-commits window. Keep saved filters intact.
            if (branch?.Target is { } requested && !history.Commits.Any(commit => commit.Id == requested))
            {
                loadedCount = HistoryPageSize;
                history = await RepositoryHistory.HistoryAsync(repository, token, branch.Name, loadedCount,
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

            if (refresh && _revisionPair is { } pair)
            {
                UpdateComparisonLayout();
                if (pair.ToWorkingTree)
                    LoadWorkingTreeComparison(repository, pair, refresh: true);
                else if (!HasReusablePreview)
                    LoadFile(keepPreview: true);
                return;
            }

            // A commit and its parents identify the open comparison even when refs and graph lanes change.
            if (refresh && HasReusablePreview && string.Equals(scope, _referenceName, StringComparison.Ordinal))
            {
                var current = SelectedHistoryRows();
                if (current.Length == previousSelection.Length
                    && current.Zip(previousSelection).All(pair => SameCommitData(pair.First.Commit, pair.Second.Commit)))
                    return;
            }

            _historySelectionPair = null;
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
        _read.Cancel();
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
        _read.Cancel();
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
        await _read.RunAsync(async token =>
        {
            var files = VcsCompare.RevisionFilesAsync(repository, commit, token, parent?.Id);
            var details = RepositoryHistory.CommitDetailsAsync(repository, commit, token);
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
}
