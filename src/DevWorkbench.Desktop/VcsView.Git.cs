using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private bool _openingGitAction;

    private void ShowGitHubNotifications(object sender, RoutedEventArgs e) =>
        new GitHubNotificationsWindow { Owner = Window.GetWindow(this) }.ShowDialog();

    private void ShowGitTree(object sender, RoutedEventArgs e)
    {
        if (Repositories.SelectedItem is VcsRepository { Kind: RepositoryKind.Git } repository
            && CommitList.SelectedItem is HistoryRow row)
            new GitTreeWindow(repository, row.Commit) { Owner = Window.GetWindow(this) }.ShowDialog();
    }

    private void UpdateGitToolbar()
    {
        if (GitToolbar is null)
            return;
        GitToolbar.Visibility = Repositories.SelectedItem is VcsRepository { Kind: RepositoryKind.Git }
            ? Visibility.Visible : Visibility.Collapsed;
        GitSyncButtons.Visibility = GitToolbar.Visibility;
        GitToolbar.IsEnabled = !_writing && !_openingGitAction;
        GitSyncButtons.IsEnabled = GitToolbar.IsEnabled;
        GitCommitMenu.IsEnabled = HistoryView.IsChecked == true && _revisionPair is null && CommitList.SelectedItems.Count == 1;
    }

    private async void RunGitAction(object sender, RoutedEventArgs e)
    {
        if (_writing || _openingGitAction || sender is not FrameworkElement { Tag: string name }
            || !Enum.TryParse<GitAction>(name, out var action)
            || Repositories.SelectedItem is not VcsRepository { Kind: RepositoryKind.Git } repository)
            return;

        var workspace = _workspace?.Id;
        var commit = HistoryView.IsChecked == true ? (CommitList.SelectedItem as HistoryRow)?.Commit : null;
        var title = (sender is MenuItem menu ? menu.Header : ((Button)sender).Content)?.ToString() ?? name;
        _openingGitAction = true;
        UpdateGitToolbar();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var state = await VcsReader.GitRepositoryAsync(repository, timeout.Token);
            var submodules = action is GitAction.UpdateSubmodule or GitAction.SyncSubmodule
                ? await VcsReader.GitSubmodulesAsync(repository, timeout.Token) : [];
            if (_closed || workspace != _workspace?.Id || !Equals(Repositories.SelectedItem, repository))
                return;
            var dialog = CreateGitDialog(action, title, repository, state, commit, submodules);
            dialog.Owner = Window.GetWindow(this);
            if (dialog.ShowDialog() != true)
                return;
            var choice = action == GitAction.AddRemote ? new GitChoice(dialog.Extra, dialog.Extra) : dialog.Choice;
            await RunWriteAsync(repository, async token =>
            {
                var result = await VcsReader.GitActionAsync(repository, action, state, choice, dialog.Input, commit?.Id, dialog.Option, token);
                return action == GitAction.VerifySignature && result.Length > 0 ? result : $"{title.TrimEnd('…')}已完成。";
            });
        }
        catch (OperationCanceledException)
        {
            ShowWriteStatus("读取 Git 仓库状态超时。");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
        {
            ShowWriteStatus(error.Message);
        }
        finally
        {
            _openingGitAction = false;
            UpdateGitToolbar();
        }
    }

    private static GitActionDialog CreateGitDialog(GitAction action, string title, VcsRepository repository,
        GitRepositoryState state, VcsCommit? commit, GitChoice[] submodules)
    {
        var context = $"{repository.Label} · {(state.Branch.Length > 0 ? state.Branch : "分离的 HEAD")}";
        GitChoice[]? choices = null;
        string? preferred = null;
        string? input = null;
        string? extra = null;
        string? option = null;
        var required = false;
        var parentNumber = commit?.Parents is { Length: > 1 } ? "主线父提交序号" : null;

        switch (action)
        {
            case GitAction.SwitchBranch:
            case GitAction.RenameBranch:
            case GitAction.DeleteBranch:
                choices = References("refs/heads/");
                if (action == GitAction.RenameBranch)
                {
                    input = "新分支名";
                    required = true;
                }
                break;
            case GitAction.TrackBranch:
                choices = References("refs/remotes/");
                input = "本地分支名";
                required = true;
                break;
            case GitAction.Fetch:
            case GitAction.Push:
            case GitAction.RenameRemote:
            case GitAction.RemoveRemote:
                if (action == GitAction.Push && (!state.HasCommit || state.Branch.Length == 0))
                    throw new InvalidDataException("推送需要当前本地分支有提交。");
                choices = state.Remotes.Select(remote => new GitChoice(remote, remote)).ToArray();
                preferred = state.UpstreamRemote.Length > 0 ? state.UpstreamRemote : "origin";
                if (action == GitAction.Push)
                    context += state.UpstreamRef.Length == 0 ? "\n推送当前分支并建立上游。" : "\n推送当前分支到所选远端。";
                if (action == GitAction.RenameRemote)
                {
                    input = "新远端名称";
                    required = true;
                }
                break;
            case GitAction.Pull:
                if (!state.Remotes.Contains(state.UpstreamRemote, StringComparer.Ordinal)
                    || !state.UpstreamRef.StartsWith("refs/heads/", StringComparison.Ordinal))
                    throw new InvalidDataException("当前分支没有远端上游。可在推送时建立上游。");
                choices = [new(state.UpstreamRemote, $"{state.UpstreamRemote}/{state.UpstreamRef["refs/heads/".Length..]}")];
                option = "将本地提交变基到上游（默认仅快进）";
                break;
            case GitAction.AddRemote:
                input = "远端名称";
                extra = "远端地址";
                required = true;
                break;
            case GitAction.SaveStash:
                input = "贮藏说明（可选）";
                option = "包含未跟踪文件";
                break;
            case GitAction.ApplyStash:
            case GitAction.PopStash:
            case GitAction.DropStash:
                choices = state.Stashes;
                if (action is GitAction.ApplyStash or GitAction.PopStash)
                    option = "恢复原暂存区状态";
                break;
            case GitAction.NewBranch:
            case GitAction.NewTag:
                if (!state.HasCommit && commit is null)
                    throw new InvalidDataException("请先创建一个提交。");
                context += $"\n起点：{commit?.Abbreviation ?? state.Head[..10]}";
                required = true;
                input = action == GitAction.NewTag ? "标签名称" : "分支名称";
                if (action == GitAction.NewBranch)
                    option = "创建后切换到该分支";
                break;
            case GitAction.DeleteTag:
                choices = References("refs/tags/");
                break;
            case GitAction.RecoverBranch:
                choices = state.Reflog;
                input = "恢复到新分支";
                required = true;
                option = "创建后切换到该分支";
                break;
            case GitAction.Merge:
            case GitAction.Rebase:
                choices = state.References.Where(reference => !reference.Current && reference.Target is not null
                    && (reference.Name.StartsWith("refs/heads/", StringComparison.Ordinal)
                        || reference.Name.StartsWith("refs/remotes/", StringComparison.Ordinal)))
                    .Select(reference => new GitChoice(reference.Name, reference.Display, reference.Target)).ToArray();
                break;
            case GitAction.CheckoutCommit:
            case GitAction.CherryPick:
            case GitAction.Revert:
            case GitAction.VerifySignature:
                if (commit is null)
                    throw new InvalidDataException("请在历史中选中提交。");
                context += $"\n{commit.Abbreviation}  {commit.Subject}";
                if (action is GitAction.CherryPick or GitAction.Revert)
                {
                    input = parentNumber;
                    required = input is not null;
                }
                break;
            case GitAction.Continue:
            case GitAction.Abort:
                if (state.Operation is null)
                    throw new InvalidDataException("当前没有进行中的合并、变基或拣选操作。");
                context += $"\n当前操作：{state.Operation}";
                break;
            case GitAction.UpdateSubmodule:
            case GitAction.SyncSubmodule:
                choices = submodules;
                if (action == GitAction.UpdateSubmodule)
                    option = "递归更新嵌套子模块";
                break;
            case GitAction.LfsTrack:
            case GitAction.LfsUntrack:
                input = "文件模式";
                required = true;
                break;
            case GitAction.GitFlowFeatureStart:
            case GitAction.GitFlowFeatureFinish:
            case GitAction.GitFlowReleaseStart:
            case GitAction.GitFlowReleaseFinish:
            case GitAction.GitFlowHotfixStart:
            case GitAction.GitFlowHotfixFinish:
                input = "分支名称";
                required = true;
                break;
        }

        if (choices is { Length: 0 })
            throw new InvalidDataException("当前仓库没有可用于此操作的目标。");
        return new GitActionDialog(title.TrimEnd('…'), context, choices, preferred, input, extra, option, required);

        GitChoice[] References(string prefix) => state.References
            .Where(reference => reference.Name.StartsWith(prefix, StringComparison.Ordinal))
            .Select(reference => new GitChoice(reference.Name, reference.Display, reference.Target)).ToArray();
    }
}
