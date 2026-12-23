using System.IO;

namespace DevWorkbench.Desktop;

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

    private string[] ConventionalRemotes { get; init; } = [];
    internal bool UsesDefaultFetch(string remote) => ConventionalRemotes.Contains(remote, StringComparer.Ordinal);

    private GitRemoteBranch[] MappedBranches { get; init; } = [];

    public IEnumerable<GitRemoteBranch> RemoteBranches(string remote) =>
        MappedBranches.Where(branch => branch.Remote == remote);

    internal static async Task<GitRepositoryState> ReadAsync(VcsRepository repository, CancellationToken token)
    {
        await RequireRootAsync(repository, token);
        var refs = RepositoryHistory.GitReferencesAsync(repository, token);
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
        var names = (await remotes).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var specs = await ReadFetchSpecsAsync(repository, token);
        return new(references, names,
            ParseReflog(await stashes), branch, operation, current?.Target ?? "", ParseReflog(await reflog), branches)
        {
            ConventionalRemotes = names.Where(remote =>
                specs[$"remote.{remote}.fetch"].Select(spec => spec.TrimStart('+'))
                    .SequenceEqual([$"refs/heads/*:refs/remotes/{remote}/*"])).ToArray(),
            MappedBranches = references.Where(reference => reference.Group == "远端分支")
                .Select(reference => ResolveRemoteBranch(names, reference, specs))
                .OfType<GitRemoteBranch>().Distinct().ToArray()
        };
    }

    internal static async Task<ILookup<string, string>> ReadFetchSpecsAsync(VcsRepository repository, CancellationToken token)
    {
        var config = await RepositoryCommand.RunAsync(repository, token, "config", "--null", "--get-regexp", "^remote\\..*\\.fetch$");
        if (config.ExitCode != 0 && (config.ExitCode != 1 || config.Error.Length > 0))
            throw new IOException(config.Error.Trim());
        return config.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(entry => entry.Split('\n', 2)).Where(fields => fields.Length == 2)
            .ToLookup(fields => fields[0], fields => fields[1], StringComparer.Ordinal);
    }

    internal static GitRemoteBranch? ResolveRemoteBranch(string[] remotes, VcsReference reference, ILookup<string, string> specs)
    {
        var matches = new HashSet<GitRemoteBranch>();
        foreach (var remote in remotes)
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
        return matches.Count == 1 ? matches.Single() : null;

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

    internal void RequireUnchanged(GitRepositoryState current)
    {
        if (Branch != current.Branch || Head != current.Head || Operation != current.Operation)
            throw new InvalidDataException(UiText.Get("当前分支或操作状态已变化，请重新发起操作。"));
    }

    internal static string BranchName(string fullName) => fullName["refs/heads/".Length..];

    internal static GitChoice[] ParseReflog(string output) => output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.TrimEnd('\r').Split('\0', 3)).Where(fields => fields.Length == 3)
        .Select(fields => new GitChoice(fields[0], $"{fields[0]} · {fields[1][..10]} · {fields[2]}", fields[1])).ToArray();

    internal static async Task RequireRootAsync(VcsRepository repository, CancellationToken token)
    {
        var root = await RepositoryCommand.CheckedAsync(repository, token, "rev-parse", "--show-toplevel");
        if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root.TrimEnd('\r', '\n'))),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository.Path)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(UiText.Get("当前目录已不再是选中的 Git 仓库。"));
    }
}
