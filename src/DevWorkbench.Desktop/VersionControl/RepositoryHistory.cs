using System.Globalization;
using System.IO;
using System.Xml.Linq;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal static class RepositoryHistory
{
    // With git log -z the last NUL terminates the record. Earlier NULs may delimit empty fields.
    internal static IEnumerable<string[]> GitRecords(string output, int width)
    {
        if (output.Length == 0) yield break;
        var fields = output.Split('\0');
        if (width <= 0 || fields[^1].Length != 0 || (fields.Length - 1) % width != 0)
            throw new InvalidDataException(UiText.Get("Git 返回了无法识别的提交信息。"));
        for (var start = 0; start < fields.Length - 1; start += width)
            yield return fields[start..(start + width)];
    }

    internal static async Task<VcsHistory> HistoryAsync(VcsRepository repository, CancellationToken token,
        string? referenceName = null, int limit = 100, string search = "", bool author = false,
        IReadOnlySet<string>? hiddenBranches = null, IReadOnlySet<string>? filteredBranches = null, string? stashId = null)
    {
        var count = (limit + 1).ToString(CultureInfo.InvariantCulture);
        if (repository.Kind == RepositoryKind.Svn)
        {
            var start = search.StartsWith('r') || search.StartsWith('R') ? 1 : 0;
            if (!author && long.TryParse(search.AsSpan(start), NumberStyles.None, CultureInfo.InvariantCulture, out var revision))
            {
                var id = revision.ToString(CultureInfo.InvariantCulture);
                var lookup = await RepositoryCommand.RunAsync(repository, token, "log", "--xml", "-r", id, "--", ".");
                if (lookup.ExitCode == 0)
                    return new(ParseSvnLog(lookup.Output), [], null, false, IsRevisionLookup: true);
                if (lookup.Error.Contains("E160006:", StringComparison.Ordinal)
                    || lookup.Error.Contains("E160013:", StringComparison.Ordinal))
                    return new([], [], null, false, IsRevisionLookup: true);
                throw new IOException(UiText.Format("SVN 返回错误（{0}）。{1}", lookup.ExitCode, lookup.Error.Trim()));
            }
            var log = await RepositoryCommand.CheckedAsync(repository, token, "log", "--xml", "--limit", count, "-r", "HEAD:0", "--", ".");
            var revisions = ParseSvnLog(log);
            return new(revisions.Take(limit).Where(commit => search.Length == 0 ||
                (author ? commit.Author : commit.Message ?? "").Contains(search, StringComparison.OrdinalIgnoreCase))
                .ToArray(), [], null, revisions.Length > limit);
        }

        const string historyFormat = "%H%x00%P%x00%aN%x00%aI%x00%s";
        var refs = GitReferencesAsync(repository, token, includeUpstreamDistance: true);
        var stash = RepositoryCommand.CheckedAsync(repository, token, "stash", "list", "-n", "100", "-z", $"--format=%gd%x00{historyFormat}");
        await Task.WhenAll(refs, stash).ConfigureAwait(false);
        var branches = await refs;
        var stashes = GitRecords(await stash, 6).ToArray();
        var references = branches.Concat(stashes.Select(fields => new VcsReference(fields[0], fields[0], "贮藏", fields[1]))).ToArray();
        var scope = references.FirstOrDefault(item => item.Name == referenceName && (stashId is null || item.Target == stashId))
            ?? (stashId is null ? null : references.FirstOrDefault(item => item.Group == "贮藏" && item.Target == stashId))
            ?? references[0];
        bool Hidden(VcsReference item) => item.IsBranch && hiddenBranches?.Contains(item.Name) == true;
        var labels = branches.Where(item => item.Target is not null && (!Hidden(item) || item == scope))
            .ToLookup(item => item.Target, item => item.Display);
        if (!author && search.Length > 0)
        {
            var id = await ResolveGitHistorySearchAsync(repository, branches, search, token).ConfigureAwait(false);
            if (id is not null)
            {
                var match = await RepositoryCommand.CheckedAsync(repository, token, "log", "-1", "--no-show-signature", "--no-decorate", "--no-notes",
                    "-z", $"--format={historyFormat}", id, "--").ConfigureAwait(false);
                return new(ParseGitLog(match).ToArray(), references, scope, false, IsRevisionLookup: true);
            }
        }
        if (references.Length == 1)
            return new([], references, scope, false);

        var filteredTips = scope.Target is null && filteredBranches is { Count: > 0 }
            ? branches.Where(item => item.IsBranch && !Hidden(item) && filteredBranches.Contains(item.Name))
                .Select(item => item.Target!).Distinct(StringComparer.Ordinal).ToArray()
            : [];
        var stored = stashes.Where(fields => (scope.Target is null && filteredTips.Length == 0) || fields[0] == scope.Name)
            .Select(fields => ParseCommit(fields[1..], fields[0], firstParentOnly: true)).ToArray();
        // Full object IDs keep a selected reference's history tied to the tip shown in the sidebar.
        string[] tips = scope.Group == "贮藏" ? [stored[0].FirstParent ?? stored[0].Id]
            : scope.Target is { } target ? [target]
            : filteredTips.Length > 0 ? filteredTips : AllVisibleTips();
        var filter = search.Length == 0 ? [] : new[]
        {
            "--fixed-strings", "--regexp-ignore-case", author ? $"--author={search}" : $"--grep={search}"
        };
        var output = tips.Length > 0 && (branches.Length > 1 || scope.Target is not null)
            ? await RepositoryCommand.CheckedAsync(repository, token, ["log", "--topo-order", "--no-show-signature", "--no-decorate", "--no-notes",
                "-n", count, "-z", $"--format={historyFormat}", .. filter, .. tips, "--"]).ConfigureAwait(false) : "";
        var combined = stored.Where(commit => search.Length == 0 ||
                (author ? commit.Author : commit.Subject).Contains(search, StringComparison.OrdinalIgnoreCase))
            .Concat(ParseGitLog(output)).DistinctBy(commit => commit.Id).Take(limit + 1).ToArray();
        return new(combined.Take(limit).ToArray(), references, scope, combined.Length > limit);

        string[] AllVisibleTips()
        {
            if (!branches.Any(item => item.Target is not null && !Hidden(item)))
                return [];
            var detached = branches.FirstOrDefault(item => item.Name == "HEAD")?.Target;
            var hiddenLocal = branches.Where(item => item.Group == "本地分支" && Hidden(item)).Select(item => $"--exclude={item.Label}");
            var hiddenRemote = branches.Where(item => item.Group == "远端分支" && Hidden(item)).Select(item => $"--exclude={item.Label}");
            return [.. hiddenLocal, "--branches", .. hiddenRemote, "--remotes", "--tags", .. detached is null ? [] : new[] { detached }];
        }

        IEnumerable<VcsCommit> ParseGitLog(string log) => GitRecords(log, 5)
            .Select(fields => ParseCommit(fields, string.Join("  ·  ", labels[fields[0]])));

        static VcsCommit[] ParseSvnLog(string log) => XDocument.Parse(log).Descendants("logentry")
            .Where(entry => entry.Attribute("revision") is not null)
            .Select(entry =>
            {
                var id = entry.Attribute("revision")!.Value;
                var message = entry.Element("msg")?.Value;
                return new VcsCommit(id, $"r{id}", Subject(message), entry.Element("author")?.Value ?? "",
                    Date(entry.Element("date")?.Value), Message: message);
            }).ToArray();

        static VcsCommit ParseCommit(string[] fields, string label, bool firstParentOnly = false)
        {
            var parents = fields[1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (firstParentOnly)
                parents = parents.Take(1).ToArray();
            return new(fields[0], fields[0][..10], Subject(fields[4]), fields[2], Date(fields[3]), parents, label);
        }
    }

    private static async Task<string?> ResolveGitHistorySearchAsync(VcsRepository repository, VcsReference[] references,
        string search, CancellationToken token)
    {
        if (search.Length is >= 4 and <= 64 && search.All(char.IsAsciiHexDigit))
        {
            // Resolve the object prefix directly so a same-named branch cannot shadow the hash.
            var candidates = (await RepositoryCommand.CheckedAsync(repository, token, "rev-parse", $"--disambiguate={search.ToLowerInvariant()}"))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (candidates is [var candidate])
            {
                var commit = await RepositoryCommand.RunAsync(repository, token, "rev-parse", "--verify", "--quiet", "--end-of-options",
                    $"{candidate}^{{commit}}");
                if (commit.ExitCode == 0)
                    return commit.Output.Trim();
            }
        }
        var tagName = search.StartsWith("refs/tags/", StringComparison.Ordinal) ? search["refs/tags/".Length..] : search;
        var tags = references.Where(item => item.Group == "标签");
        var exact = tags.FirstOrDefault(item => item.Label == tagName);
        if (exact is not null)
            return exact.Target;
        return tagName == search && char.IsAsciiDigit(search[0]) && search.Contains('.')
            ? tags.FirstOrDefault(item => item.Label == $"v{search}")?.Target : null;
    }

    internal static async Task<VcsReference[]> GitReferencesAsync(VcsRepository repository, CancellationToken token,
        bool includeUpstreamDistance = false)
    {
        const string format = "--format=%(refname)%00%(objectname)%00%(objecttype)%00%(*objectname)%00%(*objecttype)%00%(HEAD)%00%(symref)%00%(upstream)%00%(upstream:remotename)%00%(worktreepath)";
        // The tracking atom uses translated words. Request its stable C-locale output for parsing.
        var trackingFormat = includeUpstreamDistance ? format + "%00%(upstream:track,nobracket)" : format;
        var output = await RepositoryCommand.CheckedAsync(repository, token,
            ["for-each-ref", trackingFormat, "refs/heads", "refs/remotes", "refs/tags"],
            includeUpstreamDistance ? new Dictionary<string, string> { ["LC_ALL"] = "C", ["GIT_NO_LAZY_FETCH"] = "1" } : null)
            .ConfigureAwait(false);
        var references = new List<VcsReference> { new("", UiText.Get("全部提交"), "") };
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.TrimEnd('\r').Split('\0');
            if (fields.Length != (includeUpstreamDistance ? 11 : 10) || fields[6].Length > 0)
                continue;
            var target = fields[2] == "commit" ? fields[1] : fields[4] == "commit" ? fields[3] : null;
            if (target is null)
                continue;
            var path = fields[0].Split('/', 3);
            var group = path[1] switch
            {
                "heads" => "本地分支",
                "remotes" => "远端分支",
                _ => "标签"
            };
            references.Add(new(fields[0], path[2], group, target, fields[5] == "*", fields[7], fields[8], fields[9])
            {
                UpstreamDistance = includeUpstreamDistance ? ParseUpstreamDistance(fields[10]) : default
            });
        }
        if (!references.Any(item => item.Current))
        {
            var head = await RepositoryCommand.RunAsync(repository, token, "rev-parse", "--verify", "--quiet", "HEAD").ConfigureAwait(false);
            if (head.ExitCode == 0)
                references.Insert(1, new("HEAD", UiText.Get("分离的 HEAD"), "", head.Output.Trim(), Current: true));
        }
        return references.ToArray();
    }

    private static (int Ahead, int Behind) ParseUpstreamDistance(string tracking)
    {
        var ahead = 0;
        var behind = 0;
        foreach (var part in tracking.Split(", ", StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.StartsWith("ahead ", StringComparison.Ordinal))
                int.TryParse(part.AsSpan("ahead ".Length), NumberStyles.None, CultureInfo.InvariantCulture, out ahead);
            else if (part.StartsWith("behind ", StringComparison.Ordinal))
                int.TryParse(part.AsSpan("behind ".Length), NumberStyles.None, CultureInfo.InvariantCulture, out behind);
        }
        return (ahead, behind);
    }

    internal static async Task<CommitOverviewData> CommitDetailsAsync(VcsRepository repository, VcsCommit commit, CancellationToken token)
    {
        if (repository.Kind == RepositoryKind.Svn)
            return new(commit.Author, $"{commit.Date:yyyy-MM-dd HH:mm:ss zzz}", "", "", commit.Abbreviation, [], commit.Message ?? "");
        var output = await RepositoryCommand.CheckedAsync(repository, token, "show", "-s", "--no-show-signature", "--no-notes",
            "--no-decorate", "--format=%H%x00%aN <%aE>%x00%aI%x00%cN <%cE>%x00%cI%x00%B", commit.Id, "--");
        var fields = output.Split('\0', 6);
        if (fields.Length != 6)
            throw new InvalidDataException(UiText.Get("Git 返回了无法识别的提交信息。"));
        var refs = commit.References.Split("  ·  ", StringSplitOptions.RemoveEmptyEntries);
        return new(fields[1], fields[2], fields[3], fields[4], fields[0], refs, fields[5].TrimEnd());
    }

    internal static async Task<VcsReference[]> BrowseReferencesAsync(VcsRepository repository, CancellationToken token)
    {
        var references = GitReferencesAsync(repository, token, includeUpstreamDistance: true);
        var stored = RepositoryCommand.CheckedAsync(repository, token, "stash", "list", "-n", "100", "-z", "--format=%gd%x00%H");
        await Task.WhenAll(references, stored);
        var stashes = GitRecords(await stored, 2)
            .Select(parts => new VcsReference(parts[0], parts[0], "贮藏", parts[1]));
        return (await references).Concat(stashes).ToArray();
    }

    internal static string Subject(string? message) =>
        message?.Split('\n', 2)[0].Trim() is { Length: > 0 } subject ? subject : UiText.Get("（无说明）");

    private static DateTimeOffset? Date(string? value) =>
        DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var date)
            ? date.ToLocalTime() : null;
}
