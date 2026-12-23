using System.IO;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal enum GitAction
{
    SwitchBranch, NewBranch, TrackBranch, RenameBranch, DeleteBranch,
    Fetch, Pull, Push, AddRemote, RenameRemote, RemoveRemote,
    SaveStash, ApplyStash, PopStash, DropStash, RenameStash,
    CheckoutCommit, NewTag, DeleteTag, RecoverBranch, Merge, Rebase, CherryPick, Revert, Continue, Abort,
    AddSubmodule, UpdateSubmodule, UpdateAllSubmodules, SyncSubmodule, LfsPull, LfsTrack, LfsUntrack, VerifySignature,
    GitFlowInit, GitFlowFeatureStart, GitFlowFeatureFinish, GitFlowReleaseStart, GitFlowReleaseFinish,
    GitFlowHotfixStart, GitFlowHotfixFinish,
    CheckoutWorktree, FastForwardBranch, SetBranchUpstream, UnsetBranchUpstream, CreatePullRequest,
    TrackRemoteUpstream, DeleteRemoteBranch
}

internal static class VcsGitActions
{
    internal static async Task<string> ExecuteAsync(VcsRepository repository, GitAction action, GitRepositoryState expected,
        GitChoice? choice, string input, string? commit, bool option, CancellationToken token)
    {
        if (repository.Kind != RepositoryKind.Git)
            throw new InvalidDataException(UiText.Get("当前操作需要 Git 仓库。"));
        using var stashLock = action is GitAction.SaveStash or GitAction.RenameStash or GitAction.DropStash or GitAction.PopStash
            ? await GitStashes.LockStashesAsync(repository, token) : null;
        var current = await GitRepositoryState.ReadAsync(repository, token);
        expected.RequireUnchanged(current);

        var selected = choice?.Value ?? "";
        var startPoint = commit ?? current.Head;
        if (choice?.ObjectId is { } id)
        {
            var live = current.References.Any(item => item.Name == selected && item.Target == id)
                || current.Stashes.Any(item => item.Value == selected && item.ObjectId == id)
                || action == GitAction.RecoverBranch && current.Reflog.Any(item => item.Value == selected && item.ObjectId == id);
            if (!live)
                throw new InvalidDataException(UiText.Get("所选分支、标签或贮藏已变化，请重新选择。"));
        }
        if (action is GitAction.DropStash or GitAction.RenameStash or GitAction.PopStash
            or GitAction.ApplyStash or GitAction.SaveStash)
            return await GitStashes.ExecuteAsync(repository, action, choice, input, option, token);

        if (action is GitAction.RenameRemote or GitAction.RemoveRemote
            && !current.Remotes.Contains(selected, StringComparer.Ordinal))
            throw new InvalidDataException(UiText.Get("所选远端已不存在。"));
        if (action is GitAction.UpdateSubmodule or GitAction.SyncSubmodule
            && !(await VcsSubmodules.GitSubmodulesAsync(repository, token)).Any(module => module.Value == selected))
            throw new InvalidDataException(UiText.Get("所选子模块已不存在。"));
        if (action == GitAction.AddSubmodule && (selected.Length == 0 || VcsSubmodules.SubmoduleDirectory(repository.Path, input) is null))
            throw new InvalidDataException(UiText.Get("请输入仓库地址和有效的子模块相对路径。"));
        if (action is >= GitAction.GitFlowInit and <= GitAction.GitFlowHotfixFinish)
        {
            var probe = await RepositoryCommand.RunAsync(repository, token, "flow", "version");
            if (probe.ExitCode != 0)
                throw new IOException(UiText.Get("找不到 Git Flow 扩展。Git Flow 操作需要 PATH 中的 git-flow 命令。"));
            if (action != GitAction.GitFlowInit && (input.Length == 0 || input.StartsWith('-')))
                throw new InvalidDataException(UiText.Get("请输入 Git Flow 分支名称。"));
        }

        var checkout = action is GitAction.SwitchBranch or GitAction.TrackBranch or GitAction.CheckoutCommit;
        if ((checkout || action == GitAction.FastForwardBranch) && current.Operation is not null)
            throw new InvalidDataException(UiText.Get("请先完成当前 Git 操作。"));
        var branch = current.References.FirstOrDefault(reference => reference.Name == selected);
        string[] arguments = action switch
        {
            GitAction.SwitchBranch => ["switch", "--no-guess", "--no-overwrite-ignore", "--", GitRepositoryState.BranchName(selected)],
            GitAction.NewBranch when option => ["switch", "--no-overwrite-ignore", "-c", input, "--", startPoint],
            GitAction.NewBranch => ["branch", "--", input, startPoint],
            GitAction.TrackBranch => ["switch", "--no-overwrite-ignore", "--track", "-c", input, "--", selected],
            GitAction.RenameBranch => ["branch", "-m", "--", GitRepositoryState.BranchName(selected), input],
            GitAction.CheckoutWorktree when branch is not null =>
                ["worktree", "add", .. option ? new[] { "--detach" } : [], "--", input,
                    option ? startPoint : GitRepositoryState.BranchName(branch.Name)],
            GitAction.FastForwardBranch when branch is { Current: true, Upstream.Length: > 0 }
                && expected.References.Any(reference => reference.Name == selected && reference.Upstream == branch.Upstream)
                && current.References.FirstOrDefault(reference => reference.Name == branch.Upstream)?.Target is { } upstream =>
                ["merge", "--ff-only", "--no-overwrite-ignore", "--", upstream],
            GitAction.FastForwardBranch when branch is { Group: "远端分支", Target: not null } && current.Branch.Length > 0 =>
                ["merge", "--ff-only", "--no-overwrite-ignore", "--", branch.Target],
            GitAction.SetBranchUpstream when current.References.Any(reference => reference.Name == input) =>
                ["branch", $"--set-upstream-to={input}", "--", GitRepositoryState.BranchName(selected)],
            GitAction.TrackRemoteUpstream when branch is { Group: "远端分支" } && current.Branch.Length > 0 =>
                ["branch", $"--set-upstream-to={branch.Name}", "--", current.Branch],
            GitAction.UnsetBranchUpstream => ["branch", "--unset-upstream", "--", GitRepositoryState.BranchName(selected)],
            GitAction.AddRemote => ["remote", "add", "--", input, selected],
            GitAction.RenameRemote => ["remote", "rename", "--", selected, input],
            GitAction.RemoveRemote => ["remote", "remove", "--", selected],
            GitAction.CheckoutCommit => ["switch", "--detach", "--no-overwrite-ignore", "--", startPoint],
            GitAction.DeleteTag => ["tag", "-d", "--", selected["refs/tags/".Length..]],
            GitAction.RecoverBranch when option => ["switch", "--no-overwrite-ignore", "-c", input, "--", choice!.ObjectId!],
            GitAction.RecoverBranch => ["branch", "--", input, choice!.ObjectId!],
            GitAction.Merge => ["merge", "--no-edit", "--no-overwrite-ignore", "--", choice!.ObjectId!],
            GitAction.Rebase => ["rebase", "--no-autostash", "--", choice!.ObjectId!],
            GitAction.CherryPick => ["cherry-pick", "--no-edit", .. Mainline(input), "--", startPoint],
            GitAction.Revert => ["revert", "--no-edit", .. Mainline(input), "--", startPoint],
            GitAction.Continue when current.Operation is { } operation => [operation, "--continue"],
            GitAction.Abort when current.Operation is { } operation => [operation, "--abort"],
            GitAction.AddSubmodule => ["submodule", "add", "--", selected, input.Replace('\\', '/')],
            GitAction.UpdateSubmodule => ["submodule", "update", "--init", .. option ? new[] { "--recursive" } : [], "--", selected],
            GitAction.UpdateAllSubmodules => ["submodule", "update", "--init", .. option ? new[] { "--recursive" } : [], "--"],
            GitAction.SyncSubmodule => ["submodule", "sync", "--", selected],
            GitAction.LfsPull => ["lfs", "pull"],
            GitAction.LfsTrack => ["lfs", "track", "--", input],
            GitAction.LfsUntrack => ["lfs", "untrack", "--", input],
            GitAction.VerifySignature => ["verify-commit", "--", startPoint],
            GitAction.GitFlowInit => ["flow", "init", "-d"],
            GitAction.GitFlowFeatureStart => ["flow", "feature", "start", input],
            GitAction.GitFlowFeatureFinish => ["flow", "feature", "finish", input],
            GitAction.GitFlowReleaseStart => ["flow", "release", "start", input],
            GitAction.GitFlowReleaseFinish => ["flow", "release", "finish", "-m", input, input],
            GitAction.GitFlowHotfixStart => ["flow", "hotfix", "start", input],
            GitAction.GitFlowHotfixFinish => ["flow", "hotfix", "finish", "-m", input, input],
            _ => throw new InvalidDataException(UiText.Get("当前仓库状态不支持此操作。"))
        };
        if (action is GitAction.UpdateSubmodule or GitAction.SyncSubmodule)
            return await RepositoryCommand.CheckedAsync(repository, token, arguments, new Dictionary<string, string> { ["GIT_LITERAL_PATHSPECS"] = "1" });
        if (checkout && option && current.HasCommit && branch?.Current != true)
        {
            var destination = action switch
            {
                GitAction.SwitchBranch => GitRepositoryState.BranchName(selected),
                GitAction.TrackBranch => input,
                _ => ""
            };
            return await GitStashes.CheckoutWithStashAsync(repository, current, arguments, destination,
                action == GitAction.CheckoutCommit ? startPoint : branch?.Target, token);
        }
        if (action != GitAction.VerifySignature)
        {
            try
            {
                return await RepositoryCommand.CheckedAsync(repository, token, arguments);
            }
            catch (IOException error) when (arguments[0] == "switch" &&
                error.Message.Contains("Your local changes to the following files would be overwritten by checkout", StringComparison.Ordinal))
            {
                throw new IOException(UiText.Get("切换会覆盖未提交的修改，Git 已取消操作。请先提交或贮藏以下文件的修改，再重试。")
                    + "\n\n" + error.Message, error);
            }
        }
        var verification = await RepositoryCommand.RunAsync(repository, token, arguments);
        if (verification.ExitCode != 0)
            throw new IOException(verification.Error.Trim() is { Length: > 0 } reason ? reason : UiText.Get("提交没有可验证的签名。"));
        return verification.Error.Trim();
    }

    private static string[] Mainline(string input) => input.Length > 0 ? ["--mainline", input] : [];
}
