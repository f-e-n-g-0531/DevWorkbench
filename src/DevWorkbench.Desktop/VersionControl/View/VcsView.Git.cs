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

    internal async void RunGitAction(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string name } || !Enum.TryParse<GitAction>(name, out var action))
            return;
        var title = (sender is MenuItem menu ? menu.Header : ((Button)sender).Content)?.ToString() ?? name;
        await RunGitActionAsync(action, title.TrimEnd('…'));
    }

    private async Task RunGitActionAsync(GitAction action, string title, VcsReference? target = null,
        VcsRepository? targetRepository = null, string? submodulePath = null, VcsCommit? targetCommit = null)
    {
        if (_closed || _writing || _openingGitAction || _comparingVersions
            || RepositoryTabs.SelectedItem is not VcsRepository { Kind: RepositoryKind.Git } repository
            || targetRepository is not null && !Equals(targetRepository, repository))
            return;
        var workspace = _workspace?.Id;
        var commit = targetCommit ?? (target is null && HistoryView.IsChecked == true ? (CommitList.SelectedItem as HistoryRow)?.Commit : null);
        _openingGitAction = true;
        NotifyRepositoryMenuChanged();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var state = await GitRepositoryState.ReadAsync(repository, timeout.Token);
            var submodules = action is GitAction.UpdateSubmodule or GitAction.SyncSubmodule
                ? await VcsSubmodules.GitSubmodulesAsync(repository, timeout.Token) : [];
            if (!IsCurrent())
                return;
            if (submodulePath is not null)
            {
                submodules = submodules.Where(module => module.Value == submodulePath).ToArray();
                if (submodules.Length == 0)
                    throw new InvalidDataException(UiText.Get("所选子模块已不存在。"));
            }
            GitLocalBranch? localBranch = null;
            GitRemoteBranch? remoteBranch = null;
            if (target is not null)
            {
                var selected = target.Group == "贮藏"
                    ? state.Stashes.FirstOrDefault(stash => stash.Value == target.Name && stash.ObjectId == target.Target) is { } stash
                        ? new VcsReference(stash.Value, stash.Label, "贮藏", stash.ObjectId)
                        : null
                    : state.References.FirstOrDefault(reference => reference.Name == target.Name && reference.Target == target.Target);
                if (selected is null)
                    throw new InvalidDataException(UiText.Get("所选分支或贮藏已变化，请刷新后重试。"));
                target = selected;
                var isRemote = selected.Group == "远端分支";
                if (selected.Group == "贮藏")
                {
                    if (action is not (GitAction.ApplyStash or GitAction.PopStash or GitAction.DropStash or GitAction.RenameStash))
                        throw new InvalidDataException(UiText.Get("当前操作不支持贮藏目标。"));
                }
                else if (!isRemote)
                    localBranch = state.LocalBranches.FirstOrDefault(branch => branch.Name == selected.Label)
                        ?? throw new InvalidDataException(UiText.Get("所选本地分支已不存在。"));
                if (action == GitAction.Pull && !isRemote && !selected.Current)
                    throw new InvalidDataException(UiText.Get("请先检出该分支再拉取。"));
                if (isRemote && action is (GitAction.Pull or GitAction.Push or GitAction.CreatePullRequest
                        or GitAction.DeleteRemoteBranch or GitAction.TrackBranch))
                {
                    remoteBranch = await GitRemotes.ResolveRemoteBranchAsync(repository, state, selected, timeout.Token);
                    if (!IsCurrent())
                        return;
                }
                if (action == GitAction.CreatePullRequest)
                {
                    var url = remoteBranch is not null
                        ? await GitRemotes.PullRequestUrlAsync(repository, remoteBranch.Remote, remoteBranch.Name, timeout.Token)
                        : await GitRemotes.PullRequestUrlAsync(repository, state, localBranch!, timeout.Token);
                    if (IsCurrent())
                    {
                        using var browser = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url.AbsoluteUri)
                            { UseShellExecute = true });
                        RecordOperation(repository, title, UiText.Format("已打开 {0} 的 Pull Request 页面。", selected.Label));
                    }
                    return;
                }
                if (action == GitAction.CheckoutWorktree)
                {
                    var detached = isRemote || selected.Current || selected.WorktreePath.Length > 0;
                    var picker = new WorkbenchPathPicker(WorkbenchPathPicker.Mode.Folder)
                    {
                        Title = detached ? UiText.Format("选择工作树目录（{0} · 分离 HEAD）", selected.Label) : UiText.Format("选择工作树目录（{0}）", selected.Label)
                    };
                    if (picker.ShowDialog(Window.GetWindow(this)) == true && IsCurrent())
                    {
                        var folder = picker.FolderName;
                        await RunWriteAsync(repository, title, async token =>
                        {
                            await VcsGitActions.ExecuteAsync(repository, action, state, new(selected.Name, selected.Label, selected.Target),
                                folder, selected.Target, detached, token);
                            return UiText.Format("已创建工作树 · {0}", folder);
                        });
                    }
                    return;
                }
            }
            if (action is GitAction.Fetch or GitAction.Pull or GitAction.Push or GitAction.SaveStash)
            {
                await RunGitOperationAsync(action, title, repository, state, localBranch, remoteBranch);
                return;
            }
            if (action == GitAction.TrackBranch)
            {
                var branches = target is null
                    ? state.References.Where(reference => reference.Group == "远端分支")
                        .OrderBy(reference => reference.Label, StringComparer.OrdinalIgnoreCase).ToArray()
                    : [target];
                if (branches.Length == 0)
                    throw new InvalidDataException(UiText.Get("当前仓库没有可用于此操作的目标。"));
                var track = new GitTrackBranchDialog(branches, state.Remotes, remoteBranch) { Owner = Window.GetWindow(this) };
                if (track.ShowDialog() == true && IsCurrent() && track.Source is { } source)
                {
                    var name = track.BranchName;
                    var autostash = track.Autostash.IsChecked == true;
                    var trackingRef = new GitChoice(source.Name, source.Label, source.Target);
                    await RunWriteAsync(repository, title, async token =>
                    {
                        await VcsGitActions.ExecuteAsync(repository, action, state, trackingRef, name, null, autostash, token);
                        return UiText.Format("{0}已完成。", title);
                    }, checkedOutBranch: HistoryView.IsChecked == true ? $"refs/heads/{name}" : null, showFailure: true);
                }
                return;
            }
            if (action == GitAction.DeleteBranch)
            {
                var choices = GitBranches.GitBranchDeletionChoices(state, target);
                if (choices.Length == 0)
                    throw new InvalidDataException(UiText.Get("当前仓库没有可删除的本地分支。"));
                var delete = new GitDeleteBranchDialog(repository, choices, fixedBranch: target is not null) { Owner = Window.GetWindow(this) };
                if (delete.ShowDialog() == true && IsCurrent() && delete.Choice is { } selection)
                {
                    var deleteUpstream = delete.DeleteUpstream;
                    var forceLocal = delete.ForceLocal;
                    await RunWriteAsync(repository, title, token =>
                        GitBranches.DeleteLocalGitBranchAsync(repository, selection, deleteUpstream, forceLocal, token), showResult: true);
                }
                return;
            }
            if (action is GitAction.NewBranch or GitAction.NewTag)
            {
                var startPoint = target?.Target ?? commit?.Id ?? state.Head;
                if (startPoint.Length == 0)
                    throw new InvalidDataException(UiText.Get("请先创建一个提交。"));
                var sourceLabel = target?.Label ?? commit?.Abbreviation
                    ?? (state.Branch.Length > 0 ? state.Branch : $"HEAD · {startPoint[..Math.Min(10, startPoint.Length)]}");
                var sourceIcon = target?.Group == "远端分支" ? "IconRemote" : commit is not null ? "IconCommit" : "IconBranch";
                if (action == GitAction.NewTag)
                {
                    var preferredRemote = target switch
                    {
                        { Group: "远端分支" } reference => state.Remotes
                            .Where(remote => reference.Name.StartsWith($"refs/remotes/{remote}/", StringComparison.Ordinal))
                            .MaxBy(remote => remote.Length),
                        { UpstreamRemote.Length: > 0 } reference => reference.UpstreamRemote,
                        _ => state.UpstreamRemote
                    };
                    var tag = new GitCreateTagDialog(sourceLabel, sourceIcon, state.Remotes, preferredRemote)
                    {
                        Owner = Window.GetWindow(this)
                    };
                    if (tag.ShowDialog() == true && IsCurrent())
                    {
                        var request = new GitTagCreation(tag.TagName, tag.Message, startPoint, target, tag.Remote);
                        await RunWriteAsync(repository, title, token => GitBranches.CreateGitTagAsync(repository, state, request, token));
                    }
                    return;
                }

                var create = new GitCreateBranchDialog(sourceLabel, sourceIcon) { Owner = Window.GetWindow(this) };
                if (create.ShowDialog() == true && IsCurrent())
                {
                    var name = create.BranchName;
                    var checkout = create.Checkout;
                    var source = target is null ? null : new GitChoice(target.Name, target.Label, target.Target);
                    var destination = checkout && HistoryView.IsChecked == true ? $"refs/heads/{name}" : null;
                    await RunWriteAsync(repository, title, async token =>
                    {
                        await VcsGitActions.ExecuteAsync(repository, action, state, source, name, startPoint, checkout, token);
                        return UiText.Format("{0}已完成。", title);
                    }, checkedOutBranch: destination, showFailure: checkout);
                }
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
                    await GitRemotes.ExecuteAsync(repository, state, new GitDeleteRemoteBranchRequest(target, remoteBranch), token);
                    return UiText.Format("已删除远端分支 · {0}", remoteBranch.Label);
                });
                return;
            }
            var choice = target is not null ? new GitChoice(target.Name, target.Label, target.Target)
                : action is GitAction.AddRemote or GitAction.AddSubmodule ? new GitChoice(dialog.Extra, dialog.Extra) : dialog.Choice;
            var input = action == GitAction.SetBranchUpstream ? dialog.Choice?.Value ?? "" : dialog.Input;
            var option = dialog.Option;
            var checkedOutBranch = action == GitAction.SwitchBranch && HistoryView.IsChecked == true ? choice?.Value : null;
            await RunWriteAsync(repository, title, async token =>
            {
                var result = await VcsGitActions.ExecuteAsync(repository, action, state, choice, input, target?.Target ?? commit?.Id, option, token);
                return action is GitAction.VerifySignature or GitAction.RenameStash or GitAction.FastForwardBranch
                    or GitAction.Merge or GitAction.Rebase or GitAction.CherryPick or GitAction.Revert
                    && !string.IsNullOrWhiteSpace(result) ? result.TrimEnd() : UiText.Format("{0}已完成。", title);
            }, checkedOutBranch: checkedOutBranch, showFailure: action is GitAction.SwitchBranch or GitAction.CheckoutCommit);
        }
        catch (OperationCanceledException)
        {
            ReportFailure(UiText.Get("读取 Git 仓库状态超时。"), VcsOperationResult.TimedOut);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
        {
            ReportFailure(error.Message, VcsOperationResult.Failed);
        }
        finally
        {
            _openingGitAction = false;
            NotifyRepositoryMenuChanged();
        }

        bool IsCurrent() => !_closed && workspace == _workspace?.Id && Equals(RepositoryTabs.SelectedItem, repository);

        void ReportFailure(string message, VcsOperationResult result)
        {
            RecordOperation(repository, title, message, result);
            if (action is GitAction.DeleteBranch or GitAction.SwitchBranch or GitAction.TrackBranch or GitAction.CheckoutCommit
                && IsCurrent())
                WorkbenchMessage.Show(Window.GetWindow(this), VcsOperationLog.DisplayMessage(message), title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task RunGitOperationAsync(GitAction action, string title, VcsRepository repository,
        GitRepositoryState state, GitLocalBranch? branch, GitRemoteBranch? remoteBranch)
    {
        if (action != GitAction.SaveStash && state.Remotes.Length == 0)
            throw new InvalidDataException(UiText.Get("当前仓库没有配置远端。"));
        if (action == GitAction.Pull && state.Branch.Length == 0)
            throw new InvalidDataException(UiText.Get("请先切换到要接收远端变更的本地分支。"));
        if (action == GitAction.Push && state.LocalBranches.Length == 0)
            throw new InvalidDataException(UiText.Get("推送需要至少一个有提交的本地分支。"));

        var dialog = new GitOperationDialog(action, state, branch, remoteBranch) { Owner = Window.GetWindow(this) };
        var workspace = _workspace?.Id;
        if (dialog.ShowDialog() != true || _closed || workspace != _workspace?.Id
            || !Equals(RepositoryTabs.SelectedItem, repository))
            return;

        var (request, message, includeNewFiles) = (dialog.Request, dialog.Message, dialog.IncludeNewFiles);
        await RunWriteAsync(repository, title, async token =>
        {
            if (request is not null)
                await GitRemotes.ExecuteAsync(repository, state, request, token);
            else
            {
                var output = await VcsGitActions.ExecuteAsync(repository, action, state, null, message, null, includeNewFiles, token);
                if (!string.IsNullOrWhiteSpace(output)) return output;
            }
            return UiText.Format("{0}已完成。", title);
        });
    }

    private static GitActionDialog CreateGitDialog(GitAction action, string title, VcsRepository repository,
        GitRepositoryState state, VcsCommit? commit, GitChoice[] submodules, VcsReference? target, GitRemoteBranch? remoteBranch)
    {
        var branchLabel = target?.Label ?? (state.Branch.Length > 0 ? state.Branch : UiText.Get("分离的 HEAD"));
        var context = $"{repository.Label} · {branchLabel}";
        GitChoice[]? choices = null;
        string? preferred = null;
        string? input = null;
        string? extra = null;
        string? option = action is GitAction.SwitchBranch or GitAction.CheckoutCommit
            ? UiText.Get("临时贮藏并重新应用本地变更") : null;
        var required = false;
        var parentNumber = commit?.Parents is { Length: > 1 } ? UiText.Get("主线父提交序号") : null;

        switch (action)
        {
            case GitAction.SwitchBranch:
            case GitAction.RenameBranch:
                if (target is null)
                    choices = References("refs/heads/");
                if (action == GitAction.RenameBranch)
                {
                    input = UiText.Get("新分支名");
                    required = true;
                }
                break;
            case GitAction.FastForwardBranch:
                if (target is { Group: "远端分支" })
                    context += UiText.Format("\n将 {0} 快进到 {1}", state.Branch, target.Label);
                else if (target is { Current: true, Upstream.Length: > 0 })
                    context += UiText.Format("\n快进至 {0}", target.Upstream);
                else
                    throw new InvalidDataException(UiText.Get("快进合并需要检出已有上游的本地分支。"));
                break;
            case GitAction.SetBranchUpstream:
                choices = References("refs/remotes/");
                preferred = target?.Upstream;
                break;
            case GitAction.TrackRemoteUpstream:
                context += UiText.Format("\n将 {0} 设为 {1} 的上游", target?.Label, state.Branch);
                break;
            case GitAction.DeleteRemoteBranch:
                context += UiText.Format("\n将在远端仓库删除 {0}。", remoteBranch?.Label);
                break;
            case GitAction.RenameRemote:
            case GitAction.RemoveRemote:
                choices = state.Remotes.Select(remote => new GitChoice(remote, remote)).ToArray();
                preferred = state.UpstreamRemote.Length > 0 ? state.UpstreamRemote : "origin";
                if (action == GitAction.RenameRemote)
                {
                    input = UiText.Get("新远端名称");
                    required = true;
                }
                break;
            case GitAction.AddRemote:
                input = UiText.Get("远端名称");
                extra = UiText.Get("远端地址");
                required = true;
                break;
            case GitAction.ApplyStash:
            case GitAction.PopStash:
            case GitAction.DropStash:
            case GitAction.RenameStash:
                choices = target is { Group: "贮藏" }
                    ? [new GitChoice(target.Name, target.Label, target.Target)]
                    : state.Stashes;
                if (action is GitAction.ApplyStash or GitAction.PopStash)
                    option = UiText.Get("恢复原暂存区状态");
                if (action == GitAction.RenameStash)
                {
                    input = UiText.Get("新贮藏说明");
                    required = true;
                }
                break;
            case GitAction.DeleteTag:
                choices = References("refs/tags/");
                break;
            case GitAction.RecoverBranch:
                choices = state.Reflog;
                input = UiText.Get("恢复到新分支");
                required = true;
                option = UiText.Get("创建后切换到该分支");
                break;
            case GitAction.Merge:
            case GitAction.Rebase:
                if (target is not null)
                {
                    context += UiText.Format("\n当前分支：{0}", state.Branch);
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
                    throw new InvalidDataException(UiText.Get("请在历史中选中提交。"));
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
                    throw new InvalidDataException(UiText.Get("当前没有进行中的合并、变基或拣选操作。"));
                context += UiText.Format("\n当前操作：{0}", state.Operation);
                break;
            case GitAction.UpdateSubmodule:
            case GitAction.SyncSubmodule:
                choices = submodules;
                if (action == GitAction.UpdateSubmodule)
                    option = UiText.Get("递归更新嵌套子模块");
                break;
            case GitAction.UpdateAllSubmodules:
                option = UiText.Get("递归更新嵌套子模块");
                break;
            case GitAction.AddSubmodule:
                input = UiText.Get("子模块相对路径");
                extra = UiText.Get("仓库地址");
                required = true;
                break;
            case GitAction.LfsTrack:
            case GitAction.LfsUntrack:
                input = UiText.Get("文件模式");
                required = true;
                break;
            case GitAction.GitFlowFeatureStart:
            case GitAction.GitFlowFeatureFinish:
            case GitAction.GitFlowReleaseStart:
            case GitAction.GitFlowReleaseFinish:
            case GitAction.GitFlowHotfixStart:
            case GitAction.GitFlowHotfixFinish:
                input = UiText.Get("分支名称");
                required = true;
                break;
        }

        if (choices is { Length: 0 })
            throw new InvalidDataException(UiText.Get("当前仓库没有可用于此操作的目标。"));
        return new GitActionDialog(title.TrimEnd('…'), context, choices, preferred, input, extra, option, required);

        GitChoice[] References(string prefix) => state.References
            .Where(reference => reference.Name.StartsWith(prefix, StringComparison.Ordinal))
            .Select(reference => new GitChoice(reference.Name, reference.Display, reference.Target)).ToArray();
    }
}
