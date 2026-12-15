using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml.Linq;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record VcsRepository(string Path, RepositoryKind Kind)
{
    internal DesktopSession? Session { get; init; }
    public string Name => new DirectoryInfo(Path).Name;
    public string KindLabel => Kind == RepositoryKind.Git ? "Git" : "SVN";
    public string Label => $"{Name} · {KindLabel}";
}

internal enum ChangeArea { Working, Staged, Untracked, Conflict, History }

internal sealed record VcsChange(string Path, string Status, ChangeArea Area, string? OldPath = null, bool IsSubmodule = false)
{
    public bool IsDirectory { get; init; }
    public VcsCommit? SourceCommit { get; init; }

    public string DisplayName
    {
        get
        {
            var path = Path.TrimEnd('/');
            return path[(path.LastIndexOf('/') + 1)..];
        }
    }
    public int DisplayIndent => Math.Min(16, Path.Count(character => character == '/')) * 13 + 5;
    public string Label => OldPath is null ? Path : $"{OldPath} → {Path}";
    public string Group => Area switch
    {
        ChangeArea.Staged => UiText.Get("已暂存"),
        ChangeArea.Untracked => UiText.Get("未跟踪"),
        ChangeArea.Conflict => UiText.Get("冲突"),
        ChangeArea.History => UiText.Get("变更文件"),
        _ => UiText.Get("工作区变更")
    };
}

internal sealed record VcsCommit(string Id, string Abbreviation, string Subject, string Author, DateTimeOffset? Date,
    string[]? Parents = null, string References = "", string? Message = null)
{
    public string? FirstParent => Parents?.FirstOrDefault();
}

internal sealed record VcsReference(string Name, string Label, string Group, string? Target = null, bool Current = false,
    string Upstream = "", string UpstreamRemote = "", string WorktreePath = "")
{
    public (int Ahead, int Behind) UpstreamDistance { get; init; }
    public string Display => Current ? $"✓ {Label}" : Label;
    public bool IsBranch => Group is "本地分支" or "远端分支";
}

internal sealed record VcsHistory(VcsCommit[] Commits, VcsReference[] References, VcsReference? Scope, bool HasMore,
    bool IsRevisionLookup = false);

internal sealed record GitIndexState(string Head, string Branch, string Entries);
internal sealed record VcsWorkingState(VcsChange[] Changes, string Context, GitIndexState? Index = null)
{
    internal int StagedCount { get; } = Changes.Count(file => file.Area == ChangeArea.Staged);
    internal bool HasConflicts { get; } = Changes.Any(file => file.Area == ChangeArea.Conflict);
}

internal static partial class VcsReader
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private static readonly Encoding NativeEncoding = CodePagesEncodingProvider.Instance.GetEncoding(0) ?? Encoding.UTF8;
    private static readonly Encoding StrictNativeEncoding = CodePagesEncodingProvider.Instance.GetEncoding(NativeEncoding.CodePage,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback) ?? StrictUtf8;

    internal static VcsRepository[] Discover(string root, int maxDepth, CancellationToken token)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var folders = new Queue<(string Path, int Depth)>();
        folders.Enqueue((root, 0));
        var repositories = new List<VcsRepository>();
        while (folders.TryDequeue(out var entry))
        {
            token.ThrowIfCancellationRequested();
            var (folder, depth) = entry;
            var git = Path.Combine(folder, ".git");
            if (Directory.Exists(git) || File.Exists(git))
                repositories.Add(new(folder, RepositoryKind.Git));
            if (Directory.Exists(Path.Combine(folder, ".svn")))
                repositories.Add(new(folder, RepositoryKind.Svn));
            if (depth >= maxDepth)
                continue;

            foreach (var child in Directory.EnumerateDirectories(folder, "*", options).Order(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(child);
                if (!name.Equals(".git", StringComparison.OrdinalIgnoreCase) && !name.Equals(".svn", StringComparison.OrdinalIgnoreCase))
                    folders.Enqueue((child, depth + 1));
            }
        }
        return repositories.ToArray();
    }

    internal static async Task<VcsWorkingState> WorkingAsync(VcsRepository repository, CancellationToken token)
    {
        if (repository.Kind == RepositoryKind.Svn)
        {
            var entries = await ReadSvnWorkingEntriesAsync(repository, token);
            return new(entries.Select(entry => ReadSvnStatus(entry, repository.Path)).OfType<VcsChange>().ToArray(),
                UiText.Get("SVN 工作副本"));
        }

        var output = await CheckedAsync(repository, token, "status", "--porcelain=v2", "-z", "--branch",
            "--untracked-files=all", "--find-renames");
        var records = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var changes = new List<VcsChange>();
        var index = new StringBuilder();
        var head = "";
        var branch = "";
        var upstream = "";
        var counts = "";
        for (var i = 0; i < records.Length; i++)
        {
            var entry = records[i];
            if (entry.StartsWith("# ", StringComparison.Ordinal))
            {
                if (entry.StartsWith("# branch.oid ", StringComparison.Ordinal))
                    head = entry[13..];
                else if (entry.StartsWith("# branch.head ", StringComparison.Ordinal))
                    branch = entry[14..];
                else if (entry.StartsWith("# branch.upstream ", StringComparison.Ordinal))
                    upstream = entry[18..];
                else if (entry.StartsWith("# branch.ab ", StringComparison.Ordinal))
                    counts = entry[12..];
                continue;
            }
            if (entry.StartsWith("? ", StringComparison.Ordinal))
            {
                changes.Add(new(entry[2..], "?", ChangeArea.Untracked) { IsDirectory = entry.EndsWith('/') });
                continue;
            }

            var length = entry[0] switch { '1' => 9, '2' => 10, 'u' => 11, _ => 0 };
            var fields = length == 0 ? [] : entry.Split(' ', length);
            if (fields.Length != length || length == 0 || fields[1].Length != 2)
                throw new InvalidDataException(UiText.Get("Git 返回了无法识别的文件状态。"));

            var path = fields[^1];
            var isSubmodule = fields[2].StartsWith('S') || fields[3] == "160000";
            if (entry[0] == 'u')
            {
                changes.Add(new(path, "U", ChangeArea.Conflict, IsSubmodule: isSubmodule));
                continue;
            }

            var previousPath = entry[0] == '2' ? records[++i] : null;
            var marker = fields[1];
            if (marker[0] != '.')
            {
                var oldPath = RenameSource(marker[0], previousPath);
                changes.Add(new(path, marker[..1], ChangeArea.Staged, oldPath, isSubmodule));
                index.Append(marker[0]).Append('\0').Append(fields[4]).Append('\0').Append(fields[7])
                    .Append('\0').Append(path).Append('\0').Append(oldPath).Append('\0');
            }
            if (marker[1] != '.' || fields[2] is { Length: 4 } submodule && submodule[0] == 'S' && submodule[2..] != "..")
                changes.Add(new(path, marker[1] == '.' ? "M" : marker[1..], ChangeArea.Working,
                    RenameSource(marker[1], previousPath), isSubmodule));
        }

        var context = branch == "(detached)" ? UiText.Format("分离的 HEAD · {0}", head[..Math.Min(10, head.Length)]) : branch;
        if (head == "(initial)")
            context += UiText.Get("（尚无提交）");
        if (upstream.Length > 0)
            context += $" → {upstream}" + (counts is "" or "+0 -0" ? "" : $" [{counts}]");
        return new(changes.OrderBy(file => file.Area).ThenBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToArray(),
            context, new(head, branch, index.ToString()));
    }

    private static string? RenameSource(char marker, string? previous) => marker is 'R' or 'C' ? previous : null;

    internal static async Task<bool> HasWorkingChangesAsync(VcsRepository repository, CancellationToken token)
    {
        if (repository.Kind == RepositoryKind.Svn)
        {
            var entries = await ReadSvnWorkingEntriesAsync(repository, token);
            return entries.Any(entry => ReadSvnStatus(entry) is not null);
        }

        var status = await CheckedAsync(repository, token, "status", "--porcelain=v2", "-z",
            "--untracked-files=normal", "--no-renames");
        return status.Length > 0;
    }

    private static async Task<IEnumerable<XElement>> ReadSvnWorkingEntriesAsync(VcsRepository repository, CancellationToken token)
    {
        var status = await CheckedAsync(repository, token, "status", "--xml", "--ignore-externals", "--", ".");
        return XDocument.Parse(status).Descendants("entry");
    }

    private static VcsChange? ReadSvnStatus(XElement entry, string? root = null)
    {
        if (entry.Attribute("path")?.Value is not { } path || entry.Element("wc-status") is not { } status)
            return null;
        path = path.Replace('\\', '/');
        var marker = status.Attribute("item")?.Value;
        var property = status.Attribute("props")?.Value;
        return (marker, property, status.Attribute("tree-conflicted")?.Value) switch
        {
            { Item1: "conflicted" } or { Item2: "conflicted" } or { Item3: "true" } =>
                new(path, "U", ChangeArea.Conflict),
            ("unversioned", _, _) => new(path, "?", ChangeArea.Untracked)
            {
                IsDirectory = root is not null && Directory.Exists(Path.Combine(root, path))
            },
            ("added", _, _) => new(path, "A", ChangeArea.Working),
            ("deleted" or "missing", _, _) => new(path, "D", ChangeArea.Working),
            ("replaced", _, _) => new(path, "R", ChangeArea.Working),
            ("obstructed" or "incomplete", _, _) => new(path, "!", ChangeArea.Working),
            ("modified", _, _) or ("normal", "modified", _) => new(path, "M", ChangeArea.Working),
            _ => null
        };
    }

    internal static async Task<VcsHistory> HistoryAsync(VcsRepository repository, CancellationToken token,
        string? referenceName = null, int limit = 100, string search = "", bool author = false,
        IReadOnlySet<string>? hiddenBranches = null, IReadOnlySet<string>? filteredBranches = null, string? stashId = null)
    {
        var count = (limit + 1).ToString(CultureInfo.InvariantCulture);
        if (repository.Kind == RepositoryKind.Svn)
        {
            var digits = search.StartsWith('r') || search.StartsWith('R') ? search.AsSpan(1) : search.AsSpan();
            if (!author && long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var revision))
            {
                var id = revision.ToString(CultureInfo.InvariantCulture);
                var lookup = await RunAsync(repository, token, "log", "--xml", "-r", id, "--", ".");
                if (lookup.ExitCode == 0)
                    return new(ParseSvnLog(lookup.Output), [], null, false, IsRevisionLookup: true);
                if (lookup.Error.Contains("E160006:", StringComparison.Ordinal)
                    || lookup.Error.Contains("E160013:", StringComparison.Ordinal))
                    return new([], [], null, false, IsRevisionLookup: true);
                throw new IOException(UiText.Format("SVN 返回错误（{0}）。{1}", lookup.ExitCode, lookup.Error.Trim()));
            }
            var log = await CheckedAsync(repository, token, "log", "--xml", "--limit", count, "-r", "HEAD:0", "--", ".");
            var revisions = ParseSvnLog(log);
            return new(revisions.Take(limit).Where(commit => search.Length == 0 ||
                (author ? commit.Author : commit.Message ?? "").Contains(search, StringComparison.OrdinalIgnoreCase))
                .ToArray(), [], null, revisions.Length > limit);
        }

        const string historyFormat = "%H%x00%P%x00%aN%x00%aI%x00%s";
        var refs = GitReferencesAsync(repository, token, includeUpstreamDistance: true);
        var stash = CheckedAsync(repository, token, "stash", "list", "-n", "100", "-z", $"--format=%gd%x00{historyFormat}");
        await Task.WhenAll(refs, stash).ConfigureAwait(false);
        var branches = await refs;
        var stashes = (await stash).TrimEnd('\0').Split('\0').Chunk(6)
            .Where(fields => fields.Length == 6).ToArray();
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
                var match = await CheckedAsync(repository, token, "log", "-1", "--no-decorate", "--no-notes",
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
            ? await CheckedAsync(repository, token, ["log", "--topo-order", "--no-decorate", "--no-notes",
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

        IEnumerable<VcsCommit> ParseGitLog(string log) => log.TrimEnd('\0').Split('\0').Chunk(5)
            .Where(fields => fields.Length == 5)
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
            var candidates = (await CheckedAsync(repository, token, "rev-parse", $"--disambiguate={search.ToLowerInvariant()}"))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (candidates is [var candidate])
            {
                var commit = await RunAsync(repository, token, "rev-parse", "--verify", "--quiet", "--end-of-options",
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

    private static async Task<VcsReference[]> GitReferencesAsync(VcsRepository repository, CancellationToken token,
        bool includeUpstreamDistance = false)
    {
        const string format = "--format=%(refname)%00%(objectname)%00%(objecttype)%00%(*objectname)%00%(*objecttype)%00%(HEAD)%00%(symref)%00%(upstream)%00%(upstream:remotename)%00%(worktreepath)";
        // The tracking atom uses translated words. Request its stable C-locale output for parsing.
        var trackingFormat = includeUpstreamDistance ? format + "%00%(upstream:track,nobracket)" : format;
        var output = await CheckedAsync(repository, token,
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
            var head = await RunAsync(repository, token, "rev-parse", "--verify", "--quiet", "HEAD").ConfigureAwait(false);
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
        var output = await CheckedAsync(repository, token, "show", "-s", "--no-show-signature", "--no-notes",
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
        var stored = CheckedAsync(repository, token, "stash", "list", "-n", "100", "-z", "--format=%gd%x00%H");
        await Task.WhenAll(references, stored);
        var stashes = (await stored).TrimEnd('\0').Split('\0').Chunk(2).Where(parts => parts.Length == 2)
            .Select(parts => new VcsReference(parts[0], parts[0], "贮藏", parts[1]));
        return (await references).Concat(stashes).ToArray();
    }

    private static string Subject(string? message) =>
        message?.Split('\n', 2)[0].Trim() is { Length: > 0 } subject ? subject : UiText.Get("（无说明）");

    private static DateTimeOffset? Date(string? value) =>
        DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var date)
            ? date.ToLocalTime() : null;

    internal static async Task<VcsChange[]> RevisionFilesAsync(VcsRepository repository, VcsCommit commit,
        CancellationToken token, string? gitParent = null)
    {
        if (repository.Kind == RepositoryKind.Svn)
        {
            var summary = await CheckedAsync(repository, token, "diff", "--summarize", "--xml", "-c", commit.Id, "--", ".");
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
            ? await CheckedAsync(repository, token, "diff", "--name-status", "-z", "-M", parent, commit.Id, "--")
            : await CheckedAsync(repository, token, "diff-tree", "--root", "--no-commit-id", "-r", "--name-status", "-z",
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

    internal static async Task<VcsPatch> PatchAsync(VcsRepository repository, VcsChange file, VcsCommit? commit,
        CancellationToken token, string? gitParent = null, DiffOptions? options = null)
    {
        if (file.SourceCommit is { } source)
        {
            commit = source;
            gitParent = source.FirstParent;
        }
        var display = options ?? DiffOptions.Default;
        if (file.Area == ChangeArea.Untracked)
            return await NewFileAsync(repository.Path, file.Path, token);
        if (repository.Kind == RepositoryKind.Svn)
            return await SvnPatchAsync(repository, file, commit, token, display);

        var parent = gitParent ?? commit?.FirstParent;
        string[] sides = commit switch
        {
            { } when parent is not null => [parent, commit.Id],
            { } => ["--root", commit.Id],
            _ when file.Area == ChangeArea.Staged => ["--cached"],
            _ when file.Area == ChangeArea.Conflict => ["--ours"],
            _ => []
        };
        return await GitFilePatchAsync(repository, file, sides, commit is not null && parent is null, display, token);
    }

    private static Task<VcsPatch> GitFilePatchAsync(VcsRepository repository, VcsChange file, string[] sides,
        bool rootCommit, DiffOptions display, CancellationToken token)
    {
        string[] arguments = ["--no-ext-diff", "--no-textconv", "--no-color", "--no-relative", $"--unified={display.Context}",
            "--src-prefix=a/", "--dst-prefix=b/", "-M", .. display.IgnoreWhitespace ? new[] { "--ignore-all-space" } : []];
        string[] paths = file.OldPath is { } old ? [old, file.Path] : [file.Path];
        return rootCommit
            ? ReadPatchAsync(repository, token, ["diff-tree", "-r", "-p", "--no-commit-id", .. arguments, .. sides, "--", .. paths])
            : ReadPatchAsync(repository, token, ["diff", .. arguments, .. sides, "--", .. paths]);
    }

    private static async Task<VcsPatch> SvnPatchAsync(VcsRepository repository, VcsChange file, VcsCommit? commit,
        CancellationToken token, DiffOptions options)
    {
        if (commit is null)
        {
            var baseline = $"{file.OldPath ?? file.Path}@BASE";
            var patch = await ReadPatchAsync(repository, token, "diff", "--internal-diff", options.SvnExtensions, "--depth", "empty",
                $"--old={file.Path}@BASE", $"--new={file.Path}@");
            return patch with { SvnBase = (baseline, null) };
        }

        var revision = long.Parse(commit.Id, System.Globalization.CultureInfo.InvariantCulture);
        var before = (revision - 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var peg = file.Status == "D" ? before : commit.Id;
        var info = await CheckedAsync(repository, token, "info", "--xml", "-r", peg, "--", ".");
        var url = XDocument.Parse(info).Descendants("url").FirstOrDefault()?.Value
            ?? throw new InvalidDataException(UiText.Get("无法确定 SVN 工作副本对应的仓库地址。"));
        var target = SvnChild(url, file.Path);
        var historyPatch = await ReadPatchAsync(repository, token, "diff", "--internal-diff", options.SvnExtensions, "--depth", "empty",
            "-c", commit.Id, "--", $"{target}@{peg}");
        return historyPatch with { SvnBase = ($"{target}@{peg}", before) };
    }

    private static async Task<VcsPatch> NewFileAsync(string root, string name, CancellationToken token)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var path = Path.GetFullPath(name, root);
        var relative = Path.GetRelativePath(root, path);
        if (relative == "." || relative == ".." || Path.IsPathRooted(relative)
            || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            return new(UiText.Get("路径不在当前工作目录内。"), IsRaw: false);
        for (var candidate = path; !candidate.Equals(root, StringComparison.OrdinalIgnoreCase);
             candidate = Path.GetDirectoryName(candidate)!)
        {
            if (File.GetAttributes(candidate).HasFlag(FileAttributes.ReparsePoint))
                return new(UiText.Get("此路径包含链接，无法预览正文。"), IsRaw: false);
        }
        if (Directory.Exists(path))
            return new(UiText.Get("这是一个未跟踪目录。"), IsRaw: false);

        const int limit = 256 * 1024;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096, useAsync: true);
        if (file.Length > limit)
            return new(UiText.Get("文件超过 256 KiB 预览上限。"), IsRaw: false);
        var bytes = new byte[limit + 1];
        var size = await file.ReadAtLeastAsync(bytes, bytes.Length, false, token);
        if (size > limit)
            return new(UiText.Get("文件超过 256 KiB 预览上限。"), IsRaw: false);
        var content = Encoding.Latin1.GetString(bytes, 0, size);
        if (content.StartsWith("ÿþ", StringComparison.Ordinal) || content.StartsWith("þÿ", StringComparison.Ordinal)
            || content.StartsWith("\0\0þÿ", StringComparison.Ordinal))
        {
            using var buffer = new MemoryStream(bytes, 0, size, writable: false);
            using var reader = new StreamReader(buffer, StrictUtf8, detectEncodingFromByteOrderMarks: true);
            content = await reader.ReadToEndAsync(token);
            if (content.Contains('\0'))
                return new(UiText.Get("二进制文件。"), IsRaw: false);
            content = Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(content));
        }
        else if (content.Contains('\0'))
            return new(UiText.Get("二进制文件。"), IsRaw: false);

        var result = new StringBuilder(Encoding.Latin1.GetString(Encoding.UTF8.GetBytes($"--- /dev/null\n+++ {name}\n")));
        using var lines = new StringReader(content);
        var count = 0;
        var added = new StringBuilder();
        while (lines.ReadLine() is { } line)
        {
            added.Append('+').Append(line).Append('\n');
            count++;
        }
        if (count > 0)
        {
            result.Append($"@@ -0,0 +1,{count} @@\n").Append(added);
            if (content[^1] is not ('\r' or '\n'))
                result.AppendLine(@"\ No newline at end of file");
        }
        return new(result.ToString());
    }

    internal static string DisplayPatch(VcsPatch patch, DiffEncoding encoding, RepositoryKind kind, out bool hasDecodingErrors) =>
        patch.Display(encoding, kind == RepositoryKind.Svn ? StrictNativeEncoding : null, out hasDecodingErrors);

    private static async Task<VcsPatch> ReadPatchAsync(VcsRepository repository, CancellationToken token, params string[] arguments)
    {
        var result = await RunAsync(repository, token, arguments, null, patchBytes: true);
        if (result.ExitCode != 0)
            throw new IOException(UiText.Format("{0} 返回错误（{1}）。{2}",
                repository.Kind == RepositoryKind.Git ? "Git" : "SVN", result.ExitCode, result.Error.Trim()));
        return new(result.Output);
    }

    private static async Task<string> CheckedAsync(VcsRepository repository, CancellationToken token, params string[] arguments)
        => await CheckedAsync(repository, token, arguments, null);

    private static async Task<string> CheckedAsync(VcsRepository repository, CancellationToken token, string[] arguments,
        IReadOnlyDictionary<string, string>? environment, RepositoryAuthentication? authenticationOverride = null)
    {
        var result = await RunAsync(repository, token, arguments, environment, authenticationOverride: authenticationOverride);
        if (result.ExitCode != 0)
            throw new IOException(UiText.Format("{0} 返回错误（{1}）。{2}",
                repository.Kind == RepositoryKind.Git ? "Git" : "SVN", result.ExitCode, result.Error.Trim()));
        return result.Output;
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(VcsRepository repository,
        CancellationToken token, params string[] arguments)
        => await RunAsync(repository, token, arguments, null);

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(VcsRepository repository,
        CancellationToken token, string[] arguments, IReadOnlyDictionary<string, string>? environment,
        bool binary = false, bool patchBytes = false, RepositoryAuthentication? authenticationOverride = null,
        Stream? outputStream = null, int? outputLimit = null)
    {
        token.ThrowIfCancellationRequested();
        var git = repository.Kind == RepositoryKind.Git;
        var authentication = authenticationOverride ?? (git || arguments[0] is not ("status" or "add")
            ? repository.Session?.ResolveAuthentication(repository) : null);
        var svnPassword = git ? null : authentication?.Password;
        var executable = git ? "git.exe" : "svn.exe";
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = repository.Path,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = svnPassword is not null,
            StandardInputEncoding = svnPassword is not null ? StrictUtf8 : null,
            StandardOutputEncoding = patchBytes || binary ? Encoding.Latin1 : Encoding.UTF8,
            StandardErrorEncoding = git ? Encoding.UTF8 : NativeEncoding
        };
        string[] defaults = git
            ? ["--no-optional-locks", "--no-pager", "-c", "core.fsmonitor=false"]
            : ["--non-interactive", "--no-auth-cache"];
        if (git)
        {
            start.Environment["GIT_TERMINAL_PROMPT"] = "0";
            if (authentication?.PrivateKey is { } privateKey)
            {
                start.Environment["GIT_SSH_COMMAND"] = GitSshCommand(privateKey);
                start.Environment["GIT_SSH_VARIANT"] = "ssh";
            }
            if (arguments[0] is "merge" or "pull" or "rebase" or "cherry-pick" or "revert" or "flow")
                start.Environment["GIT_EDITOR"] = "true";
        }
        else if (svnPassword is not null && authentication?.Username is { } username)
        {
            defaults = [.. defaults, "--username", username, "--password-from-stdin"];
        }
        if (environment is not null)
            foreach (var variable in environment)
                start.Environment[variable.Key] = variable.Value;
        foreach (var argument in defaults.Concat(arguments))
        {
            if (git && start.ArgumentList.Count == defaults.Length
                && argument is "add" or "restore" or "rm" or "diff" or "difftool" or "diff-tree" or "blame" or "log" or "ls-files" or "checkout")
                start.ArgumentList.Add("--literal-pathspecs");
            start.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 2)
        {
            throw new IOException(UiText.Format("找不到 {0}。请安装对应的命令行工具并将其加入 PATH。", executable), error);
        }
        using var cancellation = token.Register(Stop);
        var output = outputStream is null ? ReadOutputAsync(process.StandardOutput, (binary ? 12 : 2) * 1024 * 1024)
            : CopyOutputAsync(outputStream);
        var errors = ReadOutputAsync(process.StandardError, 32 * 1024);
        var exit = process.WaitForExitAsync(token);
        var input = svnPassword is null ? Task.CompletedTask : SendSvnPasswordAsync(svnPassword);
        await Task.WhenAll(output, errors, exit, input);
        return (process.ExitCode, await output, await errors);

        async Task<string> CopyOutputAsync(Stream destination)
        {
            try
            {
                var stdout = process.StandardOutput.BaseStream;
                if (outputLimit is not { } limit)
                    await stdout.CopyToAsync(destination, token);
                else
                {
                    var buffer = new byte[8192];
                    var remaining = limit;
                    while (await stdout.ReadAsync(buffer.AsMemory(), token) is var count && count > 0)
                    {
                        if (count > remaining)
                            throw new IOException(UiText.Get("命令输出超过预览上限。"));
                        await destination.WriteAsync(buffer.AsMemory(0, count), token);
                        remaining -= count;
                    }
                }
                return "";
            }
            catch
            {
                Stop();
                throw;
            }
        }

        async Task SendSvnPasswordAsync(string password)
        {
            try
            {
                await using var stdin = process.StandardInput;
                await stdin.WriteLineAsync(password.AsMemory(), token);
                await stdin.FlushAsync(token);
            }
            catch (IOException)
            {
                await exit;
                if (process.ExitCode == 0)
                    throw;
            }
        }

        void Stop()
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception)
            {
            }
        }

        async Task<string> ReadOutputAsync(StreamReader reader, int limit)
        {
            var result = new StringBuilder();
            var buffer = new char[4096];
            while (await reader.ReadAsync(buffer.AsMemory(), token) is var read && read > 0)
            {
                if (result.Length + read > limit)
                {
                    Stop();
                    throw new IOException(UiText.Get("命令输出超过预览上限。"));
                }
                result.Append(buffer, 0, read);
            }
            return result.ToString();
        }
    }

    private static string GitSshCommand(string privateKey)
    {
        // Git runs this setting through its shell. Quote the entire path as one argument.
        var path = privateKey.Replace('\\', '/').Replace("'", "'\\''");
        return $"ssh -F none -o BatchMode=yes -o IdentitiesOnly=yes -i '{path}'";
    }
}
