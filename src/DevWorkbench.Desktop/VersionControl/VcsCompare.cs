using System.Globalization;
using System.IO;
using System.Xml.Linq;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record RevisionPair(string From, string To, string? SvnFromUrl = null, string? SvnToUrl = null,
    bool EmptyBase = false, bool ToWorkingTree = false)
{
    internal string Label => SvnFromUrl is null
        ? $"{(EmptyBase ? UiText.Get("空树") : From[..10])} → {(ToWorkingTree ? UiText.Get("工作区变更") : To[..10])}"
        : $"{(EmptyBase ? UiText.Get("空目录") : $"r{From}")} → r{To}";
}

internal static class VcsCompare
{
    internal static async Task<RevisionPair> ResolveComparisonAsync(VcsRepository repository, string from, string to,
        CancellationToken token)
    {
        if (repository.Kind == RepositoryKind.Git)
        {
            var left = ResolveGit(from);
            var right = ResolveGit(to);
            await Task.WhenAll(left, right);
            return new(await left, await right);
        }

        from = Revision(from);
        to = Revision(to);
        return await ResolveSvnComparisonAsync(repository, from, to, token);

        async Task<string> ResolveGit(string revision) =>
            (await RepositoryCommand.CheckedAsync(repository, token, "rev-parse", "--verify", "--end-of-options", $"{revision}^{{commit}}")).Trim();

        static string Revision(string revision) =>
            long.TryParse(revision.TrimStart('r', 'R'), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? number.ToString(CultureInfo.InvariantCulture)
                : throw new InvalidDataException(UiText.Get("SVN 版本请输入修订号，例如 42 或 r42。"));
    }

    internal static async Task<RevisionPair> ResolveHistoryRangeAsync(VcsRepository repository, VcsCommit oldest,
        VcsCommit newest, CancellationToken token)
    {
        if (repository.Kind == RepositoryKind.Svn)
        {
            var previous = long.Parse(oldest.Id, CultureInfo.InvariantCulture) - 1;
            return await ResolveSvnComparisonAsync(repository, previous.ToString(CultureInfo.InvariantCulture), newest.Id,
                token, allowEmptyBase: true);
        }
        if (oldest.FirstParent is { } parent)
            return new(parent, newest.Id);

        // Git computes the correct empty-tree ID for the repository's object format without writing an object.
        var emptyTree = (await RepositoryCommand.CheckedAsync(repository, token, "hash-object", "-t", "tree", "--", "NUL")).Trim();
        return new(emptyTree, newest.Id, EmptyBase: true);
    }

    internal static async Task<RevisionPair> ResolveSvnComparisonAsync(VcsRepository repository, string from, string to,
        CancellationToken token, bool allowEmptyBase = false, string? fromTarget = null, string? toTarget = null)
    {
        var oldInfo = SvnInfo(from, fromTarget ?? ".", allowEmptyBase);
        var newInfo = SvnInfo(to, toTarget ?? ".", allowMissing: false);
        await Task.WhenAll(oldInfo, newInfo);
        var before = await oldInfo;
        var after = await newInfo ?? throw new InvalidDataException(UiText.Format("找不到 r{0} 对应的仓库路径。", to));
        if (before is not null)
            return new(from, to, before.Value.Url, after.Url);
        if (after.Root is null)
            throw new InvalidDataException(UiText.Get("无法确定 SVN 仓库根路径。"));
        return new("0", to, after.Root, after.Url, EmptyBase: true);

        async Task<(string Url, string? Root)?> SvnInfo(string revision, string target, bool allowMissing)
        {
            var result = await RepositoryCommand.RunAsync(repository, token, "info", "--xml", "-r", revision, "--", target);
            if (result.ExitCode != 0)
            {
                if (allowMissing && (result.Error.Contains("E195012:", StringComparison.Ordinal)
                    || result.Error.Contains("E160013:", StringComparison.Ordinal)))
                    return null;
                throw new IOException(UiText.Format("SVN 返回错误（{0}）。{1}", result.ExitCode, result.Error.Trim()));
            }
            var info = XDocument.Parse(result.Output).Descendants("entry").FirstOrDefault();
            return (info?.Element("url")?.Value ?? throw new InvalidDataException(UiText.Format("找不到 r{0} 对应的仓库路径。", revision)),
                info?.Element("repository")?.Element("root")?.Value);
        }
    }

    internal static async Task<VcsChange[]> RevisionFilesAsync(VcsRepository repository, VcsCommit commit,
        CancellationToken token, string? gitParent = null)
    {
        if (repository.Kind == RepositoryKind.Svn)
        {
            var summary = await RepositoryCommand.CheckedAsync(repository, token, "diff", "--summarize", "--xml", "-c", commit.Id, "--", ".");
            return XDocument.Parse(summary).Descendants("path").Select(item =>
            {
                var status = item.Attribute("item")?.Value switch
                {
                    "added" => "A",
                    "deleted" => "D",
                    "replaced" => "R",
                    _ => "M"
                };
                return new VcsChange(item.Value.Replace('\\', '/'), status, ChangeArea.History)
                {
                    IsDirectory = (string?)item.Attribute("kind") == "dir"
                };
            }).ToArray();
        }

        var output = (gitParent ?? commit.FirstParent) is { } parent
            ? await RepositoryCommand.CheckedAsync(repository, token, "diff", "--name-status", "-z", "-M", parent, commit.Id, "--")
            : await RepositoryCommand.CheckedAsync(repository, token, "diff-tree", "--root", "--no-commit-id", "-r", "--name-status", "-z",
                "-M", commit.Id, "--");
        return ParseGitChangedFiles(output);
    }

    private static VcsChange[] ParseGitChangedFiles(string output)
    {
        var parts = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var files = new List<VcsChange>();
        for (var i = 0; i < parts.Length;)
        {
            var status = parts[i++];
            var path = parts[i++];
            files.Add(status[0] is 'R' or 'C'
                ? new(parts[i++], status[..1], ChangeArea.History, path)
                : new(path, status[..1], ChangeArea.History));
        }
        return files.ToArray();
    }

    internal static async Task<VcsChange[]> CompareFilesAsync(VcsRepository repository, RevisionPair pair, CancellationToken token)
    {
        if (repository.Kind == RepositoryKind.Git)
        {
            if (pair.ToWorkingTree)
            {
                var tracked = RepositoryCommand.CheckedAsync(repository, token, "diff", "--name-status", "-z", "-M", pair.From, "--");
                var untracked = RepositoryCommand.CheckedAsync(repository, token, "ls-files", "--others", "--exclude-standard", "-z", "--");
                await Task.WhenAll(tracked, untracked);
                var files = ParseGitChangedFiles(await tracked);
                var paths = files.Where(file => file.Status != "D").Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
                return [.. files, .. (await untracked).Split('\0', StringSplitOptions.RemoveEmptyEntries)
                    .Where(path => paths.Add(path)).Select(path => new VcsChange(path, "?", ChangeArea.Untracked))];
            }
            return await RevisionFilesAsync(repository, AsCommit(pair.To), token, pair.From);
        }

        var old = pair.SvnFromUrl!;
        var next = pair.SvnToUrl!;
        var xml = await RepositoryCommand.CheckedAsync(repository, token, "diff", "--summarize", "--xml",
            $"--old={old}@{pair.From}", $"--new={next}@{pair.To}");
        return XDocument.Parse(xml).Descendants("path").Select(entry =>
        {
            var status = entry.Attribute("item")?.Value switch
            {
                "added" => "A",
                "deleted" => "D",
                "replaced" => "R",
                _ => "M"
            };
            var path = RelativeSvnPath(entry.Value, status == "A" ? next : old)
                ?? RelativeSvnPath(entry.Value, status == "A" ? old : next)
                ?? throw new InvalidDataException(UiText.Get("差异文件不在比较路径内。"));
            return new VcsChange(path, status, ChangeArea.History)
            {
                IsDirectory = (string?)entry.Attribute("kind") == "dir"
            };
        }).ToArray();
    }

    internal static VcsCommit AsCommit(string id) => new(id, id[..10], "", "", null);

    private static string? RelativeSvnPath(string target, string root)
    {
        var path = Uri.UnescapeDataString(new Uri(target).AbsolutePath).TrimEnd('/');
        var prefix = Uri.UnescapeDataString(new Uri(root).AbsolutePath).TrimEnd('/');
        if (path == prefix)
            return ".";
        return path.StartsWith(prefix + "/", StringComparison.Ordinal) ? path[(prefix.Length + 1)..] : null;
    }
}
