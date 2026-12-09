using System.IO;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal enum GitAction
{
    SwitchBranch, NewBranch, TrackBranch, RenameBranch, DeleteBranch,
    Fetch, Pull, Push, AddRemote, RenameRemote, RemoveRemote,
    SaveStash, ApplyStash, PopStash, DropStash,
    CheckoutCommit, NewTag, DeleteTag, RecoverBranch, Merge, Rebase, CherryPick, Revert, Continue, Abort,
    UpdateSubmodule, SyncSubmodule, LfsPull, LfsTrack, LfsUntrack, VerifySignature,
    GitFlowInit, GitFlowFeatureStart, GitFlowFeatureFinish, GitFlowReleaseStart, GitFlowReleaseFinish,
    GitFlowHotfixStart, GitFlowHotfixFinish
}

internal sealed record GitChoice(string Value, string Label, string? ObjectId = null)
{
    public override string ToString() => Label;
}

internal sealed record GitRepositoryState(VcsReference[] References, string[] Remotes, GitChoice[] Stashes,
    string Branch, string UpstreamRemote, string UpstreamRef, string? Operation, string Head, GitChoice[] Reflog)
{
    public bool HasCommit => Head.Length > 0;
}

internal static partial class VcsReader
{
    internal static async Task<GitRepositoryState> GitRepositoryAsync(VcsRepository repository, CancellationToken token)
    {
        await RequireGitRootAsync(repository, token);
        var refs = GitReferencesAsync(repository, token);
        var remotes = CheckedAsync(repository, token, "remote");
        var stashes = CheckedAsync(repository, token, "stash", "list", "--format=%gd%x00%H%x00%gs", "-n", "200");
        var reflog = CheckedAsync(repository, token, "reflog", "show", "--all", "--date=iso-strict",
            "--format=%gd%x00%H%x00%gs", "-n", "150");
        var gitDir = CheckedAsync(repository, token, "rev-parse", "--absolute-git-dir");
        await Task.WhenAll(refs, remotes, stashes, reflog, gitDir);
        var references = await refs;
        var current = references.FirstOrDefault(reference => reference.Current);
        var symbolic = await RunAsync(repository, token, "symbolic-ref", "--quiet", "HEAD");
        var branchRef = symbolic.Output.TrimEnd('\r', '\n');
        var branch = symbolic.ExitCode == 0 && branchRef.StartsWith("refs/heads/", StringComparison.Ordinal)
            ? BranchName(branchRef) : "";
        var upstream = branch.Length == 0 ? [] : (await CheckedAsync(repository, token, "for-each-ref",
            "--format=%(upstream:remotename)%00%(upstream:remoteref)", $"refs/heads/{branch}"))
            .TrimEnd('\r', '\n').Split('\0');
        var path = (await gitDir).TrimEnd('\r', '\n');
        var operation = Directory.Exists(Path.Combine(path, "rebase-merge")) || Directory.Exists(Path.Combine(path, "rebase-apply")) ? "rebase"
            : File.Exists(Path.Combine(path, "MERGE_HEAD")) ? "merge"
            : File.Exists(Path.Combine(path, "CHERRY_PICK_HEAD")) ? "cherry-pick"
            : File.Exists(Path.Combine(path, "REVERT_HEAD")) ? "revert" : null;
        return new(references, (await remotes).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            ParseReflog(await stashes), branch, upstream.FirstOrDefault() ?? "", upstream.ElementAtOrDefault(1) ?? "",
            operation, current?.Target ?? "", ParseReflog(await reflog));
    }

    internal static async Task<string> GitActionAsync(VcsRepository repository, GitAction action, GitRepositoryState expected,
        GitChoice? choice, string input, string? commit, bool option, CancellationToken token)
    {
        if (repository.Kind != RepositoryKind.Git)
            throw new InvalidDataException("当前操作需要 Git 仓库。");
        var current = await GitRepositoryAsync(repository, token);
        if (expected.Branch != current.Branch || expected.Head != current.Head || expected.Operation != current.Operation)
            throw new InvalidDataException("当前分支或操作状态已变化，请重新发起操作。");

        var selected = choice?.Value ?? "";
        var startPoint = commit ?? current.Head;
        if (choice?.ObjectId is { } id)
        {
            var live = current.References.Any(item => item.Name == selected && item.Target == id)
                || current.Stashes.Any(item => item.Value == selected && item.ObjectId == id)
                || action == GitAction.RecoverBranch && current.Reflog.Any(item => item.Value == selected && item.ObjectId == id);
            if (!live)
                throw new InvalidDataException("所选分支、标签或贮藏已变化，请重新选择。");
        }
        if (action is GitAction.Fetch or GitAction.Pull or GitAction.Push or GitAction.RenameRemote or GitAction.RemoveRemote
            && !current.Remotes.Contains(selected, StringComparer.Ordinal))
            throw new InvalidDataException("所选远端已不存在。");
        if (action is GitAction.Pull or GitAction.Push &&
            (current.UpstreamRemote != expected.UpstreamRemote || current.UpstreamRef != expected.UpstreamRef))
            throw new InvalidDataException("上游分支已变化，请重新发起同步。");
        if (action is GitAction.UpdateSubmodule or GitAction.SyncSubmodule
            && !(await GitSubmodulesAsync(repository, token)).Any(module => module.Value == selected))
            throw new InvalidDataException("所选子模块已不存在。");
        if (action is >= GitAction.GitFlowInit and <= GitAction.GitFlowHotfixFinish)
        {
            var probe = await RunAsync(repository, token, "flow", "version");
            if (probe.ExitCode != 0)
                throw new IOException("找不到 Git Flow 扩展。Git Flow 操作需要 PATH 中的 git-flow 命令。");
            if (action != GitAction.GitFlowInit && (input.Length == 0 || input.StartsWith('-')))
                throw new InvalidDataException("请输入 Git Flow 分支名称。");
        }

        string[] arguments = action switch
        {
            GitAction.SwitchBranch => ["switch", "--no-guess", "--no-overwrite-ignore", "--", BranchName(selected)],
            GitAction.NewBranch when option => ["switch", "--no-overwrite-ignore", "-c", input, "--", startPoint],
            GitAction.NewBranch => ["branch", "--", input, startPoint],
            GitAction.TrackBranch => ["switch", "--no-overwrite-ignore", "--track", "-c", input, "--", selected],
            GitAction.RenameBranch => ["branch", "-m", "--", BranchName(selected), input],
            GitAction.DeleteBranch => ["branch", "-d", "--", BranchName(selected)],
            GitAction.Fetch => ["fetch", "--", selected],
            GitAction.Pull when current.UpstreamRef.StartsWith("refs/heads/", StringComparison.Ordinal)
                && selected == current.UpstreamRemote => ["pull", option ? "--rebase" : "--ff-only", "--", selected, current.UpstreamRef],
            GitAction.Push when current.Branch.Length > 0 => PushArguments(current, selected),
            GitAction.AddRemote => ["remote", "add", "--", input, selected],
            GitAction.RenameRemote => ["remote", "rename", "--", selected, input],
            GitAction.RemoveRemote => ["remote", "remove", "--", selected],
            GitAction.SaveStash => ["stash", "push", .. option ? new[] { "--include-untracked" } : [],
                .. input.Length > 0 ? new[] { "--message", input } : []],
            GitAction.ApplyStash => ["stash", "apply", .. option ? new[] { "--index" } : [], "--", choice!.ObjectId!],
            GitAction.PopStash => ["stash", "pop", .. option ? new[] { "--index" } : [], "--", selected],
            GitAction.DropStash => ["stash", "drop", "--", selected],
            GitAction.CheckoutCommit => ["switch", "--detach", "--no-overwrite-ignore", "--", startPoint],
            GitAction.NewTag => ["tag", "--", input, startPoint],
            GitAction.DeleteTag => ["tag", "-d", "--", selected["refs/tags/".Length..]],
            GitAction.RecoverBranch when option => ["switch", "--no-overwrite-ignore", "-c", input, "--", choice!.ObjectId!],
            GitAction.RecoverBranch => ["branch", "--", input, choice!.ObjectId!],
            GitAction.Merge => ["merge", "--no-edit", "--no-overwrite-ignore", "--", choice!.ObjectId!],
            GitAction.Rebase => ["rebase", "--no-autostash", "--", choice!.ObjectId!],
            GitAction.CherryPick => ["cherry-pick", "--no-edit", .. Mainline(input), "--", startPoint],
            GitAction.Revert => ["revert", "--no-edit", .. Mainline(input), "--", startPoint],
            GitAction.Continue when current.Operation is { } operation => [operation, "--continue"],
            GitAction.Abort when current.Operation is { } operation => [operation, "--abort"],
            GitAction.UpdateSubmodule => ["submodule", "update", "--init", .. option ? new[] { "--recursive" } : [], "--", selected],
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
            _ => throw new InvalidDataException("当前仓库状态不支持此操作。")
        };
        if (action != GitAction.VerifySignature)
            return await CheckedAsync(repository, token, arguments);
        var verification = await RunAsync(repository, token, arguments);
        if (verification.ExitCode != 0)
            throw new IOException(verification.Error.Trim() is { Length: > 0 } reason ? reason : "提交没有可验证的签名。");
        return verification.Error.Trim();
    }

    internal static Task CreateGitRepositoryAsync(string destination, string? source, CancellationToken token)
    {
        var local = new VcsRepository(destination, RepositoryKind.Git);
        if (source is not null)
            return CheckedAsync(local, token, "clone", "--", source, ".");
        return CheckedAsync(local, token, "init");
    }

    internal static async Task<GitChoice[]> GitSubmodulesAsync(VcsRepository repository, CancellationToken token)
    {
        if (!File.Exists(Path.Combine(repository.Path, ".gitmodules")))
            return [];
        var output = await RunAsync(repository, token, "config", "--file", ".gitmodules", "--null",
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

    private static string[] PushArguments(GitRepositoryState state, string remote)
    {
        var source = $"refs/heads/{state.Branch}";
        var tracksSelection = remote == state.UpstreamRemote && state.UpstreamRef.StartsWith("refs/heads/", StringComparison.Ordinal);
        var target = tracksSelection ? state.UpstreamRef : source;
        return ["-c", $"remote.{remote}.mirror=false", "push", "--no-follow-tags", "--recurse-submodules=no",
            .. state.UpstreamRef.Length == 0 ? new[] { "--set-upstream" } : [], "--", remote, $"{source}:{target}"];
    }
}
