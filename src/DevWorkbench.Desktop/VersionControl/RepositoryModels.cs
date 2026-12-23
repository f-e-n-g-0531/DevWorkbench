using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record VcsRepository(string Path, RepositoryKind Kind)
{
    internal RepositoryCredentials? Credentials { get; init; }
    public string Name { get; private set; } = FolderDisplayNames.Leaf(Path);
    public string KindLabel => Kind == RepositoryKind.Git ? "Git" : "SVN";
    public string Label => $"{Name} · {KindLabel}";

    internal static void UpdateNames(VcsRepository[] repositories)
    {
        var names = new FolderDisplayNames(repositories.Select(repository => repository.Path));
        foreach (var repository in repositories)
            repository.Name = names[repository.Path];
    }

    // Opening a same-named submodule must not invalidate selection or draft keys.
    public bool Equals(VcsRepository? other) => other is not null && Path == other.Path
        && Kind == other.Kind && Credentials == other.Credentials;
    public override int GetHashCode() => HashCode.Combine(Path, Kind, Credentials);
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

internal sealed record CommitOverviewData(string Author, string Authored, string Committer, string Committed,
    string Revision, string[] References, string Message);
