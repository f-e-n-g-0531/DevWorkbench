using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private RevisionPair? _revisionPair;
    private RevisionPair? _historySelectionPair;
    private RevisionPair? ActiveComparison => _revisionPair ?? _historySelectionPair;
    private bool _comparingVersions;

    private HistoryRow[] SelectedHistoryRows()
    {
        if (CommitList.SelectedItems.Count <= 1)
            return CommitList.SelectedItems.OfType<HistoryRow>().ToArray();

        var selected = CommitList.SelectedItems.OfType<HistoryRow>().ToHashSet<HistoryRow>(ReferenceEqualityComparer.Instance);
        return CommitList.Items.OfType<HistoryRow>().Where(selected.Contains).ToArray();
    }

    private async void LoadHistorySelectionRange(VcsRepository repository, HistoryRow[] rows)
    {
        _rememberedCommit = rows[0].Commit.Id;
        _previewFile = null;
        SetFiles([]);
        ClearCommitOverview();
        ResetDiff(UiText.Get("正在读取所选提交的差异…"));
        ChangeDetails.IsChecked = true;
        ShowHistoryDetail();
        if (_individualHistorySelection)
        {
            _historySelectionPair = null;
            UpdateComparisonLayout();
            await _read.RunAsync(async token =>
            {
                var changes = new List<VcsChange>();
                foreach (var row in rows)
                {
                    token.ThrowIfCancellationRequested();
                    var files = await VcsCompare.RevisionFilesAsync(repository, row.Commit, token);
                    changes.AddRange(files.Select(file => file with { SourceCommit = row.Commit }));
                }
                return changes.ToArray();
            }, files => ShowFiles(files), ResetDiff, defer: IsRapidSelection(ref _lastCommitRead));
            return;
        }
        await _read.RunAsync(async token =>
        {
            var pair = await VcsCompare.ResolveHistoryRangeAsync(repository, rows[^1].Commit, rows[0].Commit, token);
            var files = await VcsCompare.CompareFilesAsync(repository, pair, token);
            return (Pair: pair, Files: files);
        }, result =>
        {
            _historySelectionPair = result.Pair;
            UpdateComparisonLayout();
            ShowFiles(result.Files);
        }, ResetDiff, defer: IsRapidSelection(ref _lastCommitRead));
    }

    internal async void CompareHistory(object sender, RoutedEventArgs e)
    {
        if (RepositoryTabs.SelectedItem is VcsRepository repository)
            await CompareHistoryAsync(repository, SelectedHistoryRows(), _revisionPair);
    }

    private async Task CompareHistoryAsync(VcsRepository repository, HistoryRow[] rows, RevisionPair? comparison)
    {
        if (_closed || _writing || _comparingVersions || !Equals(RepositoryTabs.SelectedItem, repository))
            return;
        var selected = rows.FirstOrDefault()?.Commit;
        var from = comparison?.From ?? (rows.Length > 1 ? rows[^1].Commit.Id : selected?.FirstParent ?? "");
        var to = comparison is { ToWorkingTree: false } pair ? pair.To : selected?.Id ?? "";
        if (repository.Kind == RepositoryKind.Svn && from.Length == 0 && long.TryParse(to, out var revision) && revision > 0)
            from = (revision - 1).ToString(CultureInfo.InvariantCulture);
        var refs = repository.Kind == RepositoryKind.Git
            ? _references.Where(reference => reference.Name.Length > 0)
                .Select(reference => reference.Name).Prepend("HEAD") : [];
        var choices = refs.Concat(CommitList.Items.OfType<HistoryRow>().Select(row => row.Commit.Id)).Distinct().ToArray();
        var dialog = new RevisionPickerWindow(repository, from, to, choices) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true || _closed || !Equals(RepositoryTabs.SelectedItem, repository))
            return;

        var (fromRevision, toRevision) = (dialog.From, dialog.To);
        _comparingVersions = true;
        CompareHistoryButton.IsEnabled = false;
        NotifyRepositoryMenuChanged();
        try
        {
            var completed = false;
            await _read.RunAsync(async token =>
            {
                var endpoints = await VcsCompare.ResolveComparisonAsync(repository, fromRevision, toRevision, token);
                var files = await VcsCompare.CompareFilesAsync(repository, endpoints, token);
                return (Endpoints: endpoints, Files: files);
            }, result =>
            {
                completed = true;
                _revisionPair = result.Endpoints;
                _rememberedFile = null;
                ChangeDetails.IsChecked = true;
                CommitInfo.Text = $"{result.Endpoints.Label}\n{result.Endpoints.From}\n{result.Endpoints.To}";
                UpdateComparisonLayout();
                ShowHistoryDetail();
                RecordOperation(repository, UiText.Get("比较版本"), UiText.Format("版本比较 · {0} · {1} 个文件", result.Endpoints.Label, result.Files.Length));
                ShowFiles(result.Files);
            }, error =>
            {
                completed = true;
                RecordOperation(repository, UiText.Get("比较版本"), error, VcsOperationResult.Failed);
            });
            if (!completed && !_closed)
                RecordOperation(repository, UiText.Get("比较版本"), UiText.Get("版本比较已取消。"), VcsOperationResult.Canceled);
        }
        finally
        {
            _comparingVersions = false;
            if (!_closed)
            {
                CompareHistoryButton.IsEnabled = true;
                NotifyRepositoryMenuChanged();
            }
        }
    }

    private void ReturnToCommit(object sender, RoutedEventArgs e)
    {
        ClearVersionComparison();
        LoadHistorySelection();
    }

    private async void LoadWorkingTreeComparison(VcsRepository repository, RevisionPair pair, bool refresh = false)
    {
        if (!refresh)
        {
            _pendingHistorySelection?.Abort();
            _pendingHistorySelection = null;
            _rememberedFile = _previewFile = null;
            SetFiles([]);
            ResetDiff(UiText.Get("正在读取所选提交的差异…"));
        }
        await _read.RunAsync(token => VcsCompare.CompareFilesAsync(repository, pair, token), files =>
        {
            if (!refresh)
            {
                _historySelectionPair = null;
                _revisionPair = pair;
                ChangeDetails.IsChecked = true;
                UpdateComparisonLayout();
                ShowHistoryDetail();
            }
            if (refresh && _fileTree.Files.SequenceEqual(files))
                LoadFile(keepPreview: true);
            else
                ShowFiles(files, preserveSelection: refresh, refreshPreview: refresh);
        }, error =>
        {
            if (refresh)
                DiffStatus.ToolTip = error;
            else
            {
                ClearVersionComparison();
                ResetDiff(error);
            }
        });
    }

    private void ClearVersionComparison()
    {
        _revisionPair = null;
        _historySelectionPair = null;
        UpdateComparisonLayout();
    }

    private void UpdateComparisonLayout()
    {
        if (ReturnToCommitButton is null || HistorySelectionStatus is null)
            return;
        var count = CommitList.SelectedItems.Count;
        ReturnToCommitButton.Visibility = _revisionPair is null ? Visibility.Collapsed : Visibility.Visible;
        CommitDetails.IsEnabled = _revisionPair is null && count == 1;
        HistorySelectionStatus.Visibility = count > 1 && _revisionPair is null ? Visibility.Visible : Visibility.Collapsed;
        HistorySelectionStatus.Text = _historySelectionPair is { } pair ? UiText.Format("已选 {0} 项 · {1}", count, pair.Label) : UiText.Format("已选 {0} 项", count);
        NotifyRepositoryMenuChanged();
    }
}
