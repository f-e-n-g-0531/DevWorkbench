using System.ComponentModel;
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

internal sealed record GitChoice(string Value, string Label, string? ObjectId = null)
{
    public override string ToString() => Label;
}

internal sealed record GitLocalBranch(string Name, string Head, string UpstreamRemote, string UpstreamRef);

internal sealed record GitRepositoryState(VcsReference[] References, string[] Remotes, GitChoice[] Stashes,
    string Branch, string? Operation, string Head, GitChoice[] Reflog, GitLocalBranch[] LocalBranches)
{
    public bool HasCommit => Head.Length > 0;
    public GitLocalBranch? CurrentBranch => LocalBranches.FirstOrDefault(item => item.Name == Branch);
    public string UpstreamRemote => CurrentBranch?.UpstreamRemote ?? "";

    public IEnumerable<GitRemoteBranch> RemoteBranches(string remote)
    {
        const string prefix = "refs/remotes/";
        var remotePrefix = $"{prefix}{remote}/";
        return References.Where(reference => reference.Name.StartsWith(remotePrefix, StringComparison.Ordinal)
                && !Remotes.Any(other => other.Length > remote.Length && reference.Name.StartsWith($"{prefix}{other}/", StringComparison.Ordinal)))
            .Select(reference => new GitRemoteBranch(remote, $"refs/heads/{reference.Name[remotePrefix.Length..]}", reference.Target));
    }
}

internal sealed record GitRemoteBranch(string Remote, string Ref, string? Head = null)
{
    public string Name => Ref["refs/heads/".Length..];
    public string Label => $"{Remote}/{Name}";
}

internal abstract record GitRemoteRequest;
internal sealed record GitFetchRequest(string? Remote) : GitRemoteRequest;
internal sealed record GitPullRequest(GitRemoteBranch Source, bool Rebase, bool Autostash) : GitRemoteRequest;
internal sealed record GitPushRequest(GitLocalBranch Source, GitRemoteBranch Target, bool Tags, bool Force) : GitRemoteRequest;
internal sealed record GitDeleteRemoteBranchRequest(VcsReference Reference, GitRemoteBranch Target) : GitRemoteRequest;
internal sealed record GitTagCreation(string Name, string Message, string StartPoint, VcsReference? Source, string? Remote);
internal sealed record GitBranchDeletion(VcsReference Branch, GitDeleteRemoteBranchRequest? Upstream, VcsReference? ComparisonRef)
{
    public string Label => Branch.Label;
}

internal static partial class VcsReader
{
    internal static async Task<GitRepositoryState> GitRepositoryAsync(VcsRepository repository, CancellationToken token)
    {
        await RequireGitRootAsync(repository, token);
        var refs = GitReferencesAsync(repository, token);
        var remotes = RepositoryCommand.CheckedAsync(repository, token, "remote");
        var stashes = RepositoryCommand.CheckedAsync(repository, token, "stash", "list", "--format=%gd%x00%H%x00%gs", "-n", "200");
        var reflog = RepositoryCommand.CheckedAsync(repository, token, "reflog", "show", "--all", "--date=iso-strict",
            "--format=%gd%x00%H%x00%gs", "-n", "150");
        var gitDir = RepositoryCommand.CheckedAsync(repository, token, "rev-parse", "--absolute-git-dir");
        var localBranches = RepositoryCommand.CheckedAsync(repository, token, "for-each-ref",
            "--format=%(refname)%00%(objectname)%00%(upstream:remotename)%00%(upstream:remoteref)", "refs/heads");
        await Task.WhenAll(refs, remotes, stashes, reflog, gitDir, localBranches);
        var references = await refs;
        var current = references.FirstOrDefault(reference => reference.Current);
        var symbolic = await RepositoryCommand.RunAsync(repository, token, "symbolic-ref", "--quiet", "HEAD");
        var branchRef = symbolic.Output.TrimEnd('\r', '\n');
        var branch = symbolic.ExitCode == 0 && branchRef.StartsWith("refs/heads/", StringComparison.Ordinal)
            ? BranchName(branchRef) : "";
        var branches = (await localBranches).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r').Split('\0'))
            .Where(fields => fields.Length == 4)
            .Select(fields => new GitLocalBranch(BranchName(fields[0]), fields[1], fields[2], fields[3])).ToArray();
        var path = (await gitDir).TrimEnd('\r', '\n');
        var operation = Directory.Exists(Path.Combine(path, "rebase-merge")) || Directory.Exists(Path.Combine(path, "rebase-apply")) ? "rebase"
            : File.Exists(Path.Combine(path, "MERGE_HEAD")) ? "merge"
            : File.Exists(Path.Combine(path, "CHERRY_PICK_HEAD")) ? "cherry-pick"
            : File.Exists(Path.Combine(path, "REVERT_HEAD")) ? "revert" : null;
        return new(references, (await remotes).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            ParseReflog(await stashes), branch, operation, current?.Target ?? "", ParseReflog(await reflog), branches);
    }

    internal static async Task GitRemoteActionAsync(VcsRepository repository, GitRepositoryState expected,
        GitRemoteRequest request, CancellationToken token)
    {
        var current = await GitRepositoryAsync(repository, token);
        var remote = request switch
        {
            GitFetchRequest fetch => fetch.Remote,
            GitPullRequest pull => pull.Source.Remote,
            GitPushRequest push => push.Target.Remote,
            GitDeleteRemoteBranchRequest delete => delete.Target.Remote,
            _ => throw new InvalidDataException(UiText.Get("当前仓库状态不支持此操作。"))
        };
        if (remote is not null && !current.Remotes.Contains(remote, StringComparer.Ordinal))
            throw new InvalidDataException(UiText.Get("所选远端已不存在。"));

        string[] arguments;
        switch (request)
        {
            case GitFetchRequest { Remote: null }:
                arguments = ["fetch", "--all"];
                break;
            case GitFetchRequest fetch:
                arguments = ["fetch", "--", fetch.Remote!];
                break;
            case GitPullRequest pull:
                if (expected.Branch.Length == 0 || expected.Branch != current.Branch || expected.Head != current.Head
                    || current.Operation is not null)
                    throw new InvalidDataException(UiText.Get("当前分支或操作状态已变化，请重新发起拉取。"));
                string[] strategy = pull.Rebase ? ["--rebase"] : ["--no-rebase", "--ff", "--no-edit"];
                arguments = ["pull", .. strategy, pull.Autostash ? "--autostash" : "--no-autostash",
                    "--", pull.Source.Remote, pull.Source.Ref];
                break;
            case GitPushRequest push:
                if (!current.LocalBranches.Contains(push.Source))
                    throw new InvalidDataException(UiText.Get("所选本地分支或其上游已变化，请重新发起推送。"));
                var target = push.Target;
                arguments = ["-c", $"remote.{target.Remote}.mirror=false", "push", "--no-follow-tags", "--recurse-submodules=no",
                    .. push.Tags ? new[] { "--tags" } : [],
                    .. push.Force ? new[] { $"--force-with-lease={target.Ref}:{target.Head}" } : [],
                    .. push.Source.UpstreamRef.Length == 0 ? new[] { "--set-upstream" } : [],
                    "--", target.Remote, $"refs/heads/{push.Source.Name}:{target.Ref}"];
                break;
            case GitDeleteRemoteBranchRequest delete:
                arguments = await PrepareRemoteBranchDeletionAsync(repository, current, delete, token);
                break;
            default:
                throw new InvalidDataException(UiText.Get("当前仓库状态不支持此操作。"));
        }
        await RepositoryCommand.CheckedAsync(repository, token, arguments);
        if (request is GitPullRequest { Autostash: true })
        {
            // A successful pull can still leave an unmerged index after Git reapplies the autostash.
            string conflicts;
            try
            {
                conflicts = await RepositoryCommand.CheckedAsync(repository, token,
                    "-c", "core.quotePath=false", "diff", "--name-only", "--diff-filter=U", "--");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or OperationCanceledException)
            {
                throw new VcsAttentionException(UiText.Get("命令已执行，无法核对工作区状态，请刷新后检查。") + "\n" + error.Message);
            }
            if (!string.IsNullOrWhiteSpace(conflicts))
                throw new VcsAttentionException(UiText.Get("拉取后仍有未解决的冲突，请检查工作区和贮藏列表。") + "\n" + conflicts.TrimEnd());
        }
    }

    private static async Task<string[]> PrepareRemoteBranchDeletionAsync(VcsRepository repository, GitRepositoryState current,
        GitDeleteRemoteBranchRequest request, CancellationToken token)
    {
        var target = request.Target;
        if (!current.References.Any(reference => reference.Name == request.Reference.Name && reference.Target == target.Head)
            || await ResolveRemoteBranchAsync(repository, current, request.Reference, token) != target)
            throw new InvalidDataException(UiText.Get("所选远端分支已变化，请重新发起删除。"));

        return ["-c", $"remote.{target.Remote}.mirror=false", "push", "--no-follow-tags", "--recurse-submodules=no",
            $"--force-with-lease={target.Ref}:{target.Head}", "--", target.Remote, $":{target.Ref}"];
    }

    internal static GitBranchDeletion[] GitBranchDeletionChoices(GitRepositoryState state, VcsReference? target)
    {
        var branches = state.References.Where(reference => reference.IsBranch)
            .ToDictionary(reference => reference.Name, StringComparer.Ordinal);
        var head = state.References.FirstOrDefault(reference => reference.Current);
        var localBranches = state.LocalBranches.ToDictionary(branch => branch.Name, StringComparer.Ordinal);
        return state.References.Where(branch => branch.Group == "本地分支" && !branch.Current && branch.WorktreePath.Length == 0
                && (target is null || branch.Name == target.Name))
            .Select(branch =>
            {
                GitDeleteRemoteBranchRequest? upstream = null;
                branches.TryGetValue(branch.Upstream, out var tracking);
                if (localBranches.TryGetValue(branch.Label, out var local)
                    && local.UpstreamRef.StartsWith("refs/heads/", StringComparison.Ordinal)
                    && state.Remotes.Contains(local.UpstreamRemote, StringComparer.Ordinal)
                    && tracking is { Group: "远端分支", Target: not null })
                    upstream = new(tracking, new(local.UpstreamRemote, local.UpstreamRef, tracking.Target));
                // Like git branch -d, compare against a resolvable upstream, falling back to HEAD.
                return new GitBranchDeletion(branch, upstream, tracking ?? head);
            }).OrderBy(deletion => deletion.Label, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static async Task<int?> UnmergedCommitCountAsync(VcsRepository repository, GitBranchDeletion deletion,
        CancellationToken token)
    {
        if (deletion.ComparisonRef?.Target is not { } baseline || deletion.Branch.Target is not { } tip)
            return null;
        var result = await RepositoryCommand.RunAsync(repository, token, ["rev-list", "--count", $"{baseline}..{tip}", "--"],
            new Dictionary<string, string> { ["GIT_NO_LAZY_FETCH"] = "1" });
        return result.ExitCode == 0 && int.TryParse(result.Output.Trim(), out var count) ? count : null;
    }

    internal static async Task<string> DeleteLocalGitBranchAsync(VcsRepository repository, GitBranchDeletion deletion,
        bool deleteUpstream, bool forceLocal, CancellationToken token)
    {
        var current = await GitRepositoryAsync(repository, token);
        var branch = current.References.FirstOrDefault(reference => reference.Name == deletion.Branch.Name
            && reference.Group == "本地分支" && reference.Target == deletion.Branch.Target);
        if (branch is null || branch.Current || branch.WorktreePath.Length > 0)
            throw new InvalidDataException(UiText.Get("所选分支已变化或已在工作树中检出，请重新发起删除。"));

        string[]? remoteArguments = null;
        var upstream = deleteUpstream ? deletion.Upstream : null;
        if (deleteUpstream)
        {
            var local = current.LocalBranches.FirstOrDefault(item => item.Name == branch.Label);
            if (upstream is null || local is null || branch.Upstream != upstream.Reference.Name
                || local.UpstreamRemote != upstream.Target.Remote || local.UpstreamRef != upstream.Target.Ref)
                throw new InvalidDataException(UiText.Get("所选分支的上游已变化，请重新发起删除。"));
            remoteArguments = await PrepareRemoteBranchDeletionAsync(repository, current, upstream, token);
        }

        await RepositoryCommand.CheckedAsync(repository, token, "branch", forceLocal ? "-D" : "-d", "--", branch.Label);
        if (upstream is null || remoteArguments is null)
            return UiText.Format("已删除本地分支 · {0}", branch.Label);

        try
        {
            await RepositoryCommand.CheckedAsync(repository, token, remoteArguments);
            return UiText.Format("已删除本地分支 {0} 和远端分支 {1}。", branch.Label, upstream.Target.Label);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or OperationCanceledException)
        {
            var reason = error is OperationCanceledException ? UiText.Get("远端操作超时。") : error.Message;
            throw new IOException(UiText.Format("本地分支 {0} 已删除。远端分支 {1} 的删除未确认。{2}",
                branch.Label, upstream.Target.Label, reason), error);
        }
    }

    internal static async Task<string> CreateGitTagAsync(VcsRepository repository, GitRepositoryState expected,
        GitTagCreation request, CancellationToken token)
    {
        var current = await GitRepositoryAsync(repository, token);
        ValidateGitActionState(expected, current);
        if (request.Source is { } source
            && !current.References.Any(reference => reference.Name == source.Name && reference.Target == source.Target))
            throw new InvalidDataException(UiText.Get("所选分支、标签或贮藏已变化，请重新选择。"));
        if (request.Remote is { } remote && !current.Remotes.Contains(remote, StringComparer.Ordinal))
            throw new InvalidDataException(UiText.Get("所选远端已不存在。"));

        await RepositoryCommand.CheckedAsync(repository, token, "tag", "--annotate", "--cleanup=verbatim", $"--message={request.Message}",
            "--", request.Name, request.StartPoint);
        if (request.Remote is not { } destination)
            return UiText.Format("已创建标签 · {0}", request.Name);

        var tagRef = $"refs/tags/{request.Name}";
        try
        {
            await RepositoryCommand.CheckedAsync(repository, token, "-c", $"remote.{destination}.mirror=false",
                "push", "--no-follow-tags", "--recurse-submodules=no", "--", destination, $"{tagRef}:{tagRef}");
            return UiText.Format("已创建标签 {0} 并推送到 {1}。", request.Name, destination);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or OperationCanceledException)
        {
            var reason = error is OperationCanceledException ? UiText.Get("远端操作超时。") : error.Message;
            throw new IOException(UiText.Format("本地标签 {0} 已创建。推送到 {1} 的结果未确认。{2}",
                request.Name, destination, reason), error);
        }
    }

    private static void ValidateGitActionState(GitRepositoryState expected, GitRepositoryState current)
    {
        if (expected.Branch != current.Branch || expected.Head != current.Head || expected.Operation != current.Operation)
            throw new InvalidDataException(UiText.Get("当前分支或操作状态已变化，请重新发起操作。"));
    }

    private static async Task<string> RenameGitStashAsync(VcsRepository repository, GitChoice choice,
        string message, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(message))
            throw new InvalidDataException(UiText.Get("请输入新的贮藏说明。"));

        var before = await ReadGitStashesAsync(repository, token);
        var index = Array.FindIndex(before, item => item.Value == choice.Value && item.ObjectId == choice.ObjectId);
        if (index < 0)
            throw new InvalidDataException(UiText.Get("所选贮藏已变化，请刷新后重试。"));

        await RepositoryCommand.CheckedAsync(repository, token, "stash", "store", "--message", message, "--", choice.ObjectId!);
        var stored = await ReadGitStashesAsync(repository, token);
        var insertedAtFront = stored.Length == before.Length + 1
            && stored[0].ObjectId == choice.ObjectId
            && before.Select((stash, position) => StashMatches(stored[position + 1], stash)).All(matches => matches);
        if (!insertedAtFront)
            throw new IOException(UiText.Get("新贮藏已创建，但贮藏列表同时发生变化；原贮藏已保留，请刷新后检查重复项。"));

        try
        {
            await RepositoryCommand.CheckedAsync(repository, token, "stash", "drop", "--", stored[index + 1].Value);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or OperationCanceledException)
        {
            var reason = error is OperationCanceledException ? UiText.Get("操作超时。") : error.Message;
            throw new IOException(UiText.Get("新贮藏已创建，但旧条目未能移除；原内容仍保留，请刷新后检查重复项。") + reason, error);
        }

        var after = await ReadGitStashesAsync(repository, token);
        var expectedAfter = stored.Where((_, position) => position != index + 1).ToArray();
        if (after.Length != expectedAfter.Length
            || !after.Zip(expectedAfter).All(pair => StashMatches(pair.First, pair.Second)))
            throw new IOException(UiText.Get("贮藏已重命名，但列表随后发生变化；请刷新检查贮藏列表。"));

        return UiText.Format("已重命名贮藏 · {0}", message);

        static bool StashMatches(GitChoice left, GitChoice right) =>
            left.ObjectId == right.ObjectId && StashSubject(left) == StashSubject(right);
    }

    private static async Task<GitChoice[]> ReadGitStashesAsync(VcsRepository repository, CancellationToken token) =>
        ParseReflog(await RepositoryCommand.CheckedAsync(repository, token, "stash", "list", "--format=%gd%x00%H%x00%gs"));

    private static string StashSubject(GitChoice stash)
    {
        var first = stash.Label.IndexOf(" · ", StringComparison.Ordinal);
        var second = first < 0 ? -1 : stash.Label.IndexOf(" · ", first + 3, StringComparison.Ordinal);
        return second < 0 ? stash.Label : stash.Label[(second + 3)..];
    }

    internal static async Task<string> GitActionAsync(VcsRepository repository, GitAction action, GitRepositoryState expected,
        GitChoice? choice, string input, string? commit, bool option, CancellationToken token)
    {
        if (repository.Kind != RepositoryKind.Git)
            throw new InvalidDataException(UiText.Get("当前操作需要 Git 仓库。"));
        var current = await GitRepositoryAsync(repository, token);
        ValidateGitActionState(expected, current);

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
        if (action == GitAction.RenameStash)
            return await RenameGitStashAsync(repository, choice!, input, token);
        if (action == GitAction.PopStash)
        {
            await RepositoryCommand.CheckedAsync(repository, token, ["stash", "apply", .. option ? new[] { "--index" } : [], "--", choice!.ObjectId!]);
            var stashes = await ReadGitStashesAsync(repository, token);
            if (!stashes.Any(item => item.Value == selected && item.ObjectId == choice.ObjectId))
                throw new IOException(UiText.Get("贮藏已应用，但列表发生变化，未删除条目。"));
            return await RepositoryCommand.CheckedAsync(repository, token, "stash", "drop", "--", selected);
        }
        if (action is GitAction.RenameRemote or GitAction.RemoveRemote
            && !current.Remotes.Contains(selected, StringComparer.Ordinal))
            throw new InvalidDataException(UiText.Get("所选远端已不存在。"));
        if (action is GitAction.UpdateSubmodule or GitAction.SyncSubmodule
            && !(await GitSubmodulesAsync(repository, token)).Any(module => module.Value == selected))
            throw new InvalidDataException(UiText.Get("所选子模块已不存在。"));
        if (action == GitAction.AddSubmodule && (selected.Length == 0 || SubmoduleDirectory(repository.Path, input) is null))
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
            GitAction.SwitchBranch => ["switch", "--no-guess", "--no-overwrite-ignore", "--", BranchName(selected)],
            GitAction.NewBranch when option => ["switch", "--no-overwrite-ignore", "-c", input, "--", startPoint],
            GitAction.NewBranch => ["branch", "--", input, startPoint],
            GitAction.TrackBranch => ["switch", "--no-overwrite-ignore", "--track", "-c", input, "--", selected],
            GitAction.RenameBranch => ["branch", "-m", "--", BranchName(selected), input],
            GitAction.CheckoutWorktree when branch is not null =>
                ["worktree", "add", .. option ? new[] { "--detach" } : [], "--", input,
                    option ? startPoint : BranchName(branch.Name)],
            GitAction.FastForwardBranch when branch is { Current: true, Upstream.Length: > 0 }
                && expected.References.Any(reference => reference.Name == selected && reference.Upstream == branch.Upstream)
                && current.References.FirstOrDefault(reference => reference.Name == branch.Upstream)?.Target is { } upstream =>
                ["merge", "--ff-only", "--no-overwrite-ignore", "--", upstream],
            GitAction.FastForwardBranch when branch is { Group: "远端分支", Target: not null } && current.Branch.Length > 0 =>
                ["merge", "--ff-only", "--no-overwrite-ignore", "--", branch.Target],
            GitAction.SetBranchUpstream when current.References.Any(reference => reference.Name == input) =>
                ["branch", $"--set-upstream-to={input}", "--", BranchName(selected)],
            GitAction.TrackRemoteUpstream when branch is { Group: "远端分支" } && current.Branch.Length > 0 =>
                ["branch", $"--set-upstream-to={branch.Name}", "--", current.Branch],
            GitAction.UnsetBranchUpstream => ["branch", "--unset-upstream", "--", BranchName(selected)],
            GitAction.AddRemote => ["remote", "add", "--", input, selected],
            GitAction.RenameRemote => ["remote", "rename", "--", selected, input],
            GitAction.RemoveRemote => ["remote", "remove", "--", selected],
            GitAction.SaveStash => ["stash", "push", .. option ? new[] { "--include-untracked" } : [],
                .. input.Length > 0 ? new[] { "--message", input } : []],
            GitAction.ApplyStash => ["stash", "apply", .. option ? new[] { "--index" } : [], "--", choice!.ObjectId!],
            GitAction.DropStash => ["stash", "drop", "--", selected],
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
        if (action == GitAction.SaveStash)
            return await PushStashAsync(repository, arguments, token);
        if (checkout && option && current.HasCommit && branch?.Current != true)
        {
            var destination = action switch
            {
                GitAction.SwitchBranch => BranchName(selected),
                GitAction.TrackBranch => input,
                _ => ""
            };
            return await CheckoutWithStashAsync(repository, current, arguments, destination,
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

    internal static Task InitializeGitRepositoryAsync(string destination, CancellationToken token) =>
        RepositoryCommand.CheckedAsync(new VcsRepository(destination, RepositoryKind.Git), token, "init");

    internal static Task CloneGitRepositoryAsync(string destination, string source, string? privateKey, CancellationToken token) =>
        RepositoryCommand.CheckedAsync(new VcsRepository(Path.GetDirectoryName(destination)!, RepositoryKind.Git), token,
            ["clone", "--", source, destination], GitSshEnvironment(privateKey));

    internal static Task TestGitConnectionAsync(string parentFolder, string source, string? privateKey, CancellationToken token) =>
        RepositoryCommand.CheckedAsync(new VcsRepository(parentFolder, RepositoryKind.Git), token,
            ["ls-remote", "--", source, "HEAD"], GitSshEnvironment(privateKey));

    private static Dictionary<string, string>? GitSshEnvironment(string? privateKey) => privateKey is null ? null : new()
    {
        ["GIT_SSH_COMMAND"] = RepositoryCommand.GitSshCommand(privateKey),
        ["GIT_SSH_VARIANT"] = "ssh"
    };

    internal static async Task<GitRemoteBranch> ResolveRemoteBranchAsync(VcsRepository repository, GitRepositoryState state,
        VcsReference reference, CancellationToken token)
    {
        var config = await RepositoryCommand.RunAsync(repository, token, "config", "--null", "--get-regexp", "^remote\\..*\\.fetch$");
        if (config.ExitCode != 0 && (config.ExitCode != 1 || config.Error.Length > 0))
            throw new IOException(config.Error.Trim());
        var specs = config.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(entry => entry.Split('\n', 2)).Where(fields => fields.Length == 2)
            .ToLookup(fields => fields[0], fields => fields[1], StringComparer.Ordinal);
        var matches = new HashSet<GitRemoteBranch>();
        foreach (var remote in state.Remotes)
        {
            var remoteSpecs = specs[$"remote.{remote}.fetch"];
            foreach (var spec in remoteSpecs.Where(spec => !spec.StartsWith('^')))
            {
                var sides = spec.TrimStart('+').Split(':', 2);
                if (sides.Length != 2 || !MatchRef(sides[1], reference.Name, out var wildcard))
                    continue;
                var source = sides[0].Replace("*", wildcard, StringComparison.Ordinal);
                if (source.StartsWith("refs/heads/", StringComparison.Ordinal)
                    && !remoteSpecs.Any(negative => negative.StartsWith('^') && MatchRef(negative[1..], source, out _)))
                    matches.Add(new(remote, source, reference.Target));
            }
        }
        if (matches.Count != 1)
            throw new InvalidDataException(UiText.Get("无法从抓取规则唯一确定此远端分支。"));
        return matches.Single();

        static bool MatchRef(string pattern, string referenceName, out string wildcard)
        {
            wildcard = "";
            var star = pattern.IndexOf('*');
            if (star < 0)
                return pattern == referenceName;
            var suffix = pattern[(star + 1)..];
            if (referenceName.Length < star + suffix.Length
                || !referenceName.StartsWith(pattern[..star], StringComparison.Ordinal)
                || !referenceName.EndsWith(suffix, StringComparison.Ordinal))
                return false;
            wildcard = referenceName.Substring(star, referenceName.Length - star - suffix.Length);
            return true;
        }
    }

    internal static Task<Uri> PullRequestUrlAsync(VcsRepository repository, GitRepositoryState state,
        GitLocalBranch branch, CancellationToken token)
    {
        var remote = state.Remotes.Contains(branch.UpstreamRemote, StringComparer.Ordinal) ? branch.UpstreamRemote
            : state.Remotes.FirstOrDefault(name => name == "origin") ?? state.Remotes.FirstOrDefault();
        if (remote is null)
            throw new InvalidDataException(UiText.Get("当前仓库没有配置远端。"));
        const string branchPrefix = "refs/heads/";
        var branchName = remote == branch.UpstreamRemote && branch.UpstreamRef.StartsWith(branchPrefix, StringComparison.Ordinal)
            ? branch.UpstreamRef[branchPrefix.Length..] : branch.Name;
        return PullRequestUrlAsync(repository, remote, branchName, token);
    }

    internal static async Task<Uri> PullRequestUrlAsync(VcsRepository repository, string remote,
        string branchName, CancellationToken token)
    {
        var address = (await RepositoryCommand.CheckedAsync(repository, token, "remote", "get-url", "--", remote)).Trim();
        if (!address.Contains("://", StringComparison.Ordinal))
        {
            // Git also accepts an SSH address written as user@host:owner/repository.
            var colon = address.IndexOf(':');
            if (colon > 0)
                address = $"ssh://{address[..colon]}/{address[(colon + 1)..].TrimStart('/')}";
        }
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("ssh" or "https" or "http" or "git"))
            throw new InvalidDataException(UiText.Get("此远端没有可用的 Pull Request 页面。"));

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            path = path[..^4];
        if (path.Split('/', StringSplitOptions.RemoveEmptyEntries).Length < 2)
            throw new InvalidDataException(UiText.Get("无法识别远端仓库路径。"));
        var source = Uri.EscapeDataString(branchName);
        var route = uri.Host switch
        {
            "github.com" => $"/compare/{source}?expand=1",
            "gitlab.com" => $"/-/merge_requests/new?merge_request%5Bsource_branch%5D={source}",
            "bitbucket.org" => $"/pull-requests/new?source={source}",
            _ => throw new InvalidDataException(UiText.Get("Pull Request 页面支持 GitHub、GitLab.com 和 Bitbucket Cloud。"))
        };
        return new Uri($"https://{uri.Host}{path}{route}");
    }

    internal static async Task<GitChoice[]> GitSubmodulesAsync(VcsRepository repository, CancellationToken token)
    {
        if (!File.Exists(Path.Combine(repository.Path, ".gitmodules")))
            return [];
        var output = await RepositoryCommand.RunAsync(repository, token, "config", "--file", ".gitmodules", "--null",
            "--get-regexp", "^submodule\\..*\\.path$");
        if (output.ExitCode == 1 && output.Error.Length == 0)
            return [];
        if (output.ExitCode != 0)
            throw new IOException(output.Error.Trim());
        return output.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(entry => entry.Split('\n', 2))
            .Where(fields => fields.Length == 2).Select(fields => new GitChoice(fields[1], fields[1])).ToArray();
    }

    private static string BranchName(string fullName) => fullName["refs/heads/".Length..];

    private static GitChoice[] ParseReflog(string output) => output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.TrimEnd('\r').Split('\0', 3)).Where(fields => fields.Length == 3)
        .Select(fields => new GitChoice(fields[0], $"{fields[0]} · {fields[1][..10]} · {fields[2]}", fields[1])).ToArray();

    private static string[] Mainline(string input) => input.Length > 0 ? ["--mainline", input] : [];

}
