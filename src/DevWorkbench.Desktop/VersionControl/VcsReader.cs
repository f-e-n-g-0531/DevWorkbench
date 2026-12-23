using System.IO;
using System.Text;
using System.Xml.Linq;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal static class VcsReader
{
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
            var svnChanges = new List<VcsChange>();
            foreach (var entry in entries)
            {
                if (ReadSvnStatus(entry, repository.Path) is not { } file) continue;
                var directory = Directory.Exists(Path.Combine(repository.Path, file.Path));
                if (!directory && file.Status is "D" or "!")
                {
                    var info = await RepositoryCommand.RunAsync(repository, token, "info", "--show-item", "kind", "--", file.Path + "@");
                    directory = info.ExitCode == 0 && info.Output.Trim() == "dir";
                }
                svnChanges.Add(file with { IsDirectory = directory });
            }
            return new(svnChanges.ToArray(), UiText.Get("SVN 工作副本"));
        }

        var output = await RepositoryCommand.CheckedAsync(repository, token, "status", "--porcelain=v2", "-z", "--branch",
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

        var status = await RepositoryCommand.CheckedAsync(repository, token, "status", "--porcelain=v2", "-z",
            "--untracked-files=normal", "--no-renames");
        return status.Length > 0;
    }

    private static async Task<IEnumerable<XElement>> ReadSvnWorkingEntriesAsync(VcsRepository repository, CancellationToken token)
    {
        var status = await RepositoryCommand.CheckedAsync(repository, token, "status", "--xml", "--ignore-externals", "--", ".");
        return XDocument.Parse(status).Descendants("entry");
    }

    internal static VcsChange? ReadSvnStatus(XElement entry, string? root = null)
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
            ("deleted", _, _) => new(path, "D", ChangeArea.Working),
            ("replaced", _, _) => new(path, "R", ChangeArea.Working),
            ("missing" or "obstructed" or "incomplete", _, _) => new(path, "!", ChangeArea.Working),
            ("modified", _, _) or ("normal", "modified", _) => new(path, "M", ChangeArea.Working),
            _ => null
        };
    }
}
