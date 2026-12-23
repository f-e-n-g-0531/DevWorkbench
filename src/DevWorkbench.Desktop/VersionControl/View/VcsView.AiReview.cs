using System.Windows;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private VcsChange[] PendingReviewFiles()
    {
        if (_closed || _writing || HistoryView.IsChecked == true || _working is not { } state)
            return [];
        return RepositoryTabs.SelectedItem is VcsRepository { Kind: RepositoryKind.Git }
            ? state.Changes.Where(file => file.Area == ChangeArea.Staged).ToArray()
            : ChangedFiles.SelectedItems.OfType<VcsChange>().Where(RepositoryCommit.CanCommitSvnFile).ToArray();
    }

    private void ReviewPendingCommit()
    {
        if (RepositoryTabs.SelectedItem is VcsRepository repository && PendingReviewFiles() is { Length: > 0 } files)
            ReviewFiles(repository, files);
    }

    private void ReviewFiles(VcsRepository repository, VcsChange[] files)
    {
        var commit = HistoryView.IsChecked == true ? (CommitList.SelectedItem as HistoryRow)?.Commit : null;
        var parent = (ComparisonParent.SelectedItem as ParentChoice)?.Id;
        ReviewFiles(repository, files, commit, parent, ActiveComparison, CurrentDiffEncoding);
    }

    private void ReviewFiles(VcsRepository repository, VcsChange[] files, VcsCommit? commit, string? parent,
        RevisionPair? comparison, DiffEncoding encoding)
    {
        var scope = UiText.Format("{0} 个所选文件 · {1}", files.Length, AiReviewWorkflow.BuildFileRangeHint(files.Select(file => file.Label)));
        if (files.Any(file => file.SourceCommit is not null))
            scope += " · " + string.Join(", ", files.Select(file => file.SourceCommit?.Abbreviation).Distinct());
        else if ((comparison?.Label ?? commit?.Abbreviation) is { } revision)
            scope = $"{scope} · {revision}";
        (Window.GetWindow(this) as MainWindow)?.StartAiReview(repository.Name, repository.KindLabel, scope,
            (batch, token) => batch.CollectAsync(repository, files, encoding, token, commit, parent, comparison));
    }

    private void ReviewCommits(VcsRepository repository, VcsCommit[] commits, string? parent)
    {
        var encoding = CurrentDiffEncoding;
        var scope = AiReviewWorkflow.BuildCommitRangeHint(commits.Select(commit => commit.Id), parent);
        (Window.GetWindow(this) as MainWindow)?.StartAiReview(repository.Name, repository.KindLabel, scope, async (batch, token) =>
        {
            var patches = new List<string>();
            foreach (var commit in commits)
            {
                var files = await VcsCompare.RevisionFilesAsync(repository, commit, token, parent);
                var text = await batch.CollectAsync(repository, files, encoding, token, commit, parent);
                if (text.Length > 0)
                    patches.Add($"Revision: {commit.Id}{Environment.NewLine}" + text);
            }
            return string.Join(Environment.NewLine, patches);
        });
    }
}
