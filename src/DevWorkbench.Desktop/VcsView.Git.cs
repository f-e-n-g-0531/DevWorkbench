using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private bool _openingGitAction;

    internal void ShowGitHubNotifications(object sender, RoutedEventArgs e) =>
        new GitHubNotificationsWindow { Owner = Window.GetWindow(this) }.ShowDialog();

    internal void ShowGitTree(object sender, RoutedEventArgs e)
    {
        if (RepositoryTabs.SelectedItem is VcsRepository { Kind: RepositoryKind.Git } repository
            && CommitList.SelectedItem is HistoryRow row)
            new GitTreeWindow(repository, row.Commit) { Owner = Window.GetWindow(this) }.ShowDialog();
    }

    internal async void RunGitAction(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string name } || !Enum.TryParse<GitAction>(name, out var action))
            return;
        var title = (sender is MenuItem menu ? menu.Header : ((Button)sender).Content)?.ToString() ?? name;
        await RunGitActionAsync(action, title.TrimEnd('…'));
    }

    private async Task RunGitActionAsync(GitAction action, string title, VcsReference? target = null,
        VcsRepository? targetRepository = null)
    {
        if (_closed || _writing || _openingGitAction || _comparingVersions
            || RepositoryTabs.SelectedItem is not VcsRepository { Kind: RepositoryKind.Git } repository
            || targetRepository is not null && !Equals(targetRepository, repository))
            return;
        var workspace = _workspace?.Id;
        var commit = target is null && HistoryView.IsChecked == true ? (CommitList.SelectedItem as HistoryRow)?.Commit : null;
        _openingGitAction = true;
        NotifyRepositoryMenuChanged();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var state = await VcsReader.GitRepositoryAsync(repository, timeout.Token);
            var submodules = action is GitAction.UpdateSubmodule or GitAction.SyncSubmodule
                ? await VcsReader.GitSubmodulesAsync(repository, timeout.Token) : [];
            if (!IsCurrent())
                return;
            GitLocalBranch? localBranch = null;
            GitRemoteBranch? remoteBranch = null;
            if (target is not null)
            {
                var selected = state.References.FirstOrDefault(reference => reference.Name == target.Name && reference.Target == target.Target);
                if (selected is null)
                    throw new InvalidDataException("所选分支已变化，请刷新后重试。");
                target = selected;
                var isRemote = selected.Group == "远端分支";
                if (!isRemote)
                    localBranch = state.LocalBranches.FirstOrDefault(branch => branch.Name == selected.Label)
                        ?? throw new InvalidDataException("所选本地分支已不存在。");
                if (action == GitAction.Pull && !isRemote && !selected.Current)
                    throw new InvalidDataException("请先检出该分支再拉取。");
                if (isRemote && action is (GitAction.Pull or GitAction.Push or GitAction.CreatePullRequest
                        or GitAction.DeleteRemoteBranch or GitAction.TrackBranch))
                {
                    remoteBranch = await VcsReader.ResolveRemoteBranchAsync(repository, state, selected, timeout.Token);
                    if (!IsCurrent())
                        return;
                }
                if (action == GitAction.CreatePullRequest)
                {
                    var url = remoteBranch is not null
                        ? await VcsReader.PullRequestUrlAsync(repository, remoteBranch.Remote, remoteBranch.Name, timeout.Token)
                        : await VcsReader.PullRequestUrlAsync(repository, state, localBranch!, timeout.Token);
                    if (IsCurrent())
                    {
                        using var browser = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url.AbsoluteUri)
                            { UseShellExecute = true });
                        RecordOperation(repository, title, $"已打开 {selected.Label} 的 Pull Request 页面。");
                    }
                    return;
                }
                if (action == GitAction.CheckoutWorktree)
                {
                    var detached = isRemote || selected.Current || selected.WorktreePath.Length > 0;
                    var picker = new Microsoft.Win32.OpenFolderDialog
                    {
                        Title = detached ? $"选择工作树目录（{selected.Label} · 分离 HEAD）" : $"选择工作树目录（{selected.Label}）"
                    };
                    if (picker.ShowDialog(Window.GetWindow(this)) == true && IsCurrent())
                        await RunWriteAsync(repository, title, async token =>
                        {
                            await VcsReader.GitActionAsync(repository, action, state, new(selected.Name, selected.Label, selected.Target),
                                picker.FolderName, selected.Target, detached, token);
                            return $"已创建工作树 · {picker.FolderName}";
                        });
                    return;
                }
            }
            if (action is GitAction.Fetch or GitAction.Pull or GitAction.Push or GitAction.SaveStash)
            {
                await RunGitOperationAsync(action, title, repository, state, localBranch, remoteBranch);
                return;
            }
            var dialog = CreateGitDialog(action, title, repository, state, commit, submodules, target, remoteBranch);
            dialog.Owner = Window.GetWindow(this);
            if (dialog.ShowDialog() != true || !IsCurrent())
                return;
            if (action == GitAction.DeleteRemoteBranch && target is not null && remoteBranch is not null)
            {
                await RunWriteAsync(repository, title, async token =>
                {
                    await VcsReader.GitRemoteActionAsync(repository, state, new GitDeleteRemoteBranchRequest(target, remoteBranch), token);
                    return $"已删除远端分支 · {remoteBranch.Label}";
                });
                return;
            }
            var choice = target is not null ? new GitChoice(target.Name, target.Label, target.Target)
                : action == GitAction.AddRemote ? new GitChoice(dialog.Extra, dialog.Extra) : dialog.Choice;
            var input = action == GitAction.SetBranchUpstream ? dialog.Choice?.Value ?? "" : dialog.Input;
            var checkedOutBranch = action switch
            {
                GitAction.SwitchBranch => choice?.Value,
                GitAction.TrackBranch => $"refs/heads/{input}",
                GitAction.NewBranch when dialog.Option && HistoryView.IsChecked == true => $"refs/heads/{input}",
                _ => null
            };
            await RunWriteAsync(repository, title, async token =>
            {
                var result = await VcsReader.GitActionAsync(repository, action, state, choice, input, target?.Target ?? commit?.Id, dialog.Option, token);
                return action == GitAction.VerifySignature && result.Length > 0 ? result : $"{title}已完成。";
            }, checkedOutBranch: checkedOutBranch);
        }
        catch (OperationCanceledException)
        {
            RecordOperation(repository, title, "读取 Git 仓库状态超时。", VcsOperationResult.TimedOut);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
        {
            RecordOperation(repository, title, error.Message, VcsOperationResult.Failed);
        }
        finally
        {
            _openingGitAction = false;
            NotifyRepositoryMenuChanged();
        }

        bool IsCurrent() => !_closed && workspace == _workspace?.Id && Equals(RepositoryTabs.SelectedItem, repository);
    }

    private async Task RunGitOperationAsync(GitAction action, string title, VcsRepository repository,
        GitRepositoryState state, GitLocalBranch? branch, GitRemoteBranch? remoteBranch)
    {
        if (action != GitAction.SaveStash && state.Remotes.Length == 0)
            throw new InvalidDataException("当前仓库没有配置远端。");
        if (action == GitAction.Pull && state.Branch.Length == 0)
            throw new InvalidDataException("请先切换到要接收远端变更的本地分支。");
        if (action == GitAction.Push && state.LocalBranches.Length == 0)
            throw new InvalidDataException("推送需要至少一个有提交的本地分支。");

        var dialog = new GitOperationDialog(action, state, branch, remoteBranch) { Owner = Window.GetWindow(this) };
        var workspace = _workspace?.Id;
        if (dialog.ShowDialog() != true || _closed || workspace != _workspace?.Id
            || !Equals(RepositoryTabs.SelectedItem, repository))
            return;

        await RunWriteAsync(repository, title, async token =>
        {
            if (dialog.Request is { } request)
                await VcsReader.GitRemoteActionAsync(repository, state, request, token);
            else
                await VcsReader.GitActionAsync(repository, action, state, null, dialog.Message, null, dialog.IncludeNewFiles, token);
            return $"{title}已完成。";
        });
    }

    private static GitActionDialog CreateGitDialog(GitAction action, string title, VcsRepository repository,
        GitRepositoryState state, VcsCommit? commit, GitChoice[] submodules, VcsReference? target, GitRemoteBranch? remoteBranch)
    {
        var branchLabel = target?.Label ?? (state.Branch.Length > 0 ? state.Branch : "分离的 HEAD");
        var context = $"{repository.Label} · {branchLabel}";
        GitChoice[]? choices = null;
        string? preferred = null;
        string? input = null;
        string? extra = null;
        string? option = null;
        string? initialInput = null;
        var required = false;
        var parentNumber = commit?.Parents is { Length: > 1 } ? "主线父提交序号" : null;

        switch (action)
        {
            case GitAction.SwitchBranch:
            case GitAction.RenameBranch:
            case GitAction.DeleteBranch:
                if (target is null)
                    choices = References("refs/heads/");
                if (action == GitAction.RenameBranch)
                {
                    input = "新分支名";
                    required = true;
                }
                break;
            case GitAction.FastForwardBranch:
                if (target is { Group: "远端分支" })
                    context += $"\n将 {state.Branch} 快进到 {target.Label}";
                else if (target is { Current: true, Upstream.Length: > 0 })
                    context += $"\n快进至 {target.Upstream}";
                else
                    throw new InvalidDataException("快进合并需要检出已有上游的本地分支。");
                break;
            case GitAction.SetBranchUpstream:
                choices = References("refs/remotes/");
                preferred = target?.Upstream;
                break;
            case GitAction.TrackBranch:
                if (target is null)
                    choices = References("refs/remotes/");
                initialInput = remoteBranch?.Name;
                input = "本地分支名";
                required = true;
                break;
            case GitAction.TrackRemoteUpstream:
                context += $"\n将 {target?.Label} 设为 {state.Branch} 的上游";
                break;
            case GitAction.DeleteRemoteBranch:
                context += $"\n将在远端仓库删除 {remoteBranch?.Label}。";
                break;
            case GitAction.RenameRemote:
            case GitAction.RemoveRemote:
                choices = state.Remotes.Select(remote => new GitChoice(remote, remote)).ToArray();
                preferred = state.UpstreamRemote.Length > 0 ? state.UpstreamRemote : "origin";
                if (action == GitAction.RenameRemote)
                {
                    input = "新远端名称";
                    required = true;
                }
                break;
            case GitAction.AddRemote:
                input = "远端名称";
                extra = "远端地址";
                required = true;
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
                if (!state.HasCommit && commit is null && target?.Target is null)
                    throw new InvalidDataException("请先创建一个提交。");
                context += $"\n起点：{commit?.Abbreviation ?? (target?.Target ?? state.Head)[..10]}";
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
                if (target is not null)
                {
                    context += $"\n当前分支：{state.Branch}";
                    break;
                }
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
        return new GitActionDialog(title.TrimEnd('…'), context, choices, preferred, input, extra, option, required, initialInput);

        GitChoice[] References(string prefix) => state.References
            .Where(reference => reference.Name.StartsWith(prefix, StringComparison.Ordinal))
            .Select(reference => new GitChoice(reference.Name, reference.Display, reference.Target)).ToArray();
    }
}
