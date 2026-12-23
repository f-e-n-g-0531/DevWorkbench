using System.ComponentModel;
using System.IO;

namespace DevWorkbench.Desktop;

internal enum GitResetMode { Soft, Mixed, Hard }

internal sealed record GitTagCreation(string Name, string Message, string StartPoint, VcsReference? Source, string? Remote);
internal sealed record GitBranchDeletion(VcsReference Branch, GitDeleteRemoteBranchRequest? Upstream, VcsReference? ComparisonRef)
{
    public string Label => Branch.Label;
}

internal static class GitBranches
{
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
        var current = await GitRepositoryState.ReadAsync(repository, token);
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
            remoteArguments = await GitRemotes.PrepareRemoteBranchDeletionAsync(repository, current, upstream, token);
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
        var current = await GitRepositoryState.ReadAsync(repository, token);
        expected.RequireUnchanged(current);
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

    internal static async Task ResetGitBranchAsync(VcsRepository repository, GitRepositoryState expected,
        VcsCommit commit, GitResetMode mode, CancellationToken token)
    {
        var current = await GitRepositoryState.ReadAsync(repository, token);
        expected.RequireUnchanged(current);
        if (current.Branch.Length == 0 || current.Operation is not null)
            throw new InvalidDataException(UiText.Get("请先检出本地分支并结束当前 Git 操作。"));
        var option = mode switch
        {
            GitResetMode.Soft => "--soft",
            GitResetMode.Mixed => "--mixed",
            GitResetMode.Hard => "--hard",
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        await RepositoryCommand.CheckedAsync(repository, token, "reset", option, "--no-recurse-submodules", commit.Id, "--");
    }
}
