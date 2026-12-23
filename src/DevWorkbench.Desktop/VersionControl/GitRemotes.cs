using System.ComponentModel;
using System.IO;

namespace DevWorkbench.Desktop;

internal sealed record GitRemoteBranch(string Remote, string Ref, string? Head = null)
{
    public string Name => Ref["refs/heads/".Length..];
    public string Label => $"{Remote}/{Name}";
}

internal abstract record GitRemoteRequest;
internal sealed record GitFetchRequest(string? Remote) : GitRemoteRequest;
internal enum GitPullStrategy { FastForwardOnly, Merge, Rebase }
internal sealed record GitPullRequest(GitRemoteBranch Source, GitPullStrategy Strategy, bool Autostash) : GitRemoteRequest;
internal sealed record GitPushRequest(GitLocalBranch Source, GitRemoteBranch Target, bool Tags, bool Force) : GitRemoteRequest;
internal sealed record GitDeleteRemoteBranchRequest(VcsReference Reference, GitRemoteBranch Target) : GitRemoteRequest;

internal static class GitRemotes
{
    internal static async Task ExecuteAsync(VcsRepository repository, GitRepositoryState expected,
        GitRemoteRequest request, CancellationToken token)
    {
        var current = await GitRepositoryState.ReadAsync(repository, token);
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
                string[] strategy = pull.Strategy switch
                {
                    GitPullStrategy.Rebase => ["--rebase"],
                    GitPullStrategy.Merge => ["--no-rebase", "--ff", "--no-edit"],
                    _ => ["--no-rebase", "--ff-only"]
                };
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

    internal static async Task<string[]> PrepareRemoteBranchDeletionAsync(VcsRepository repository, GitRepositoryState current,
        GitDeleteRemoteBranchRequest request, CancellationToken token)
    {
        var target = request.Target;
        if (!current.References.Any(reference => reference.Name == request.Reference.Name && reference.Target == target.Head)
            || await ResolveRemoteBranchAsync(repository, current, request.Reference, token) != target)
            throw new InvalidDataException(UiText.Get("所选远端分支已变化，请重新发起删除。"));

        return ["-c", $"remote.{target.Remote}.mirror=false", "push", "--no-follow-tags", "--recurse-submodules=no",
            $"--force-with-lease={target.Ref}:{target.Head}", "--", target.Remote, $":{target.Ref}"];
    }

    internal static async Task<GitRemoteBranch> ResolveRemoteBranchAsync(VcsRepository repository, GitRepositoryState state,
        VcsReference reference, CancellationToken token)
    {
        var specs = await GitRepositoryState.ReadFetchSpecsAsync(repository, token);
        return GitRepositoryState.ResolveRemoteBranch(state.Remotes, reference, specs)
            ?? throw new InvalidDataException(UiText.Get("无法从抓取规则唯一确定此远端分支。"));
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
}
