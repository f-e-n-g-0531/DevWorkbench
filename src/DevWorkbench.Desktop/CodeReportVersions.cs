using System.Globalization;
using System.IO;
using System.Xml.Linq;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record CodeReportVersionCatalog(VcsReference[] Scopes, VcsReference[] Tags, string? Notice = null);
internal sealed record CodeReportVersionPage(CodeReportRevision[] Versions, bool HasMore);

internal static partial class VcsReader
{
    internal const string CodeReportTagsScope = "tags";
    internal const int CodeReportVersionPageSize = 80;

    internal static async Task<CodeReportVersionCatalog> ReadCodeReportVersionCatalogAsync(VcsRepository repository,
        CancellationToken token)
    {
        if (repository.Kind == RepositoryKind.Svn)
            return await ReadSvnCodeReportScopesAsync(repository, token);

        await RequireGitRootAsync(repository, token);
        var references = await GitReferencesAsync(repository, token);
        var scopes = references.Where(reference => reference.Name == "HEAD" || reference.Group is "本地分支" or "远端分支")
            .OrderByDescending(reference => reference.Current).ThenBy(reference => reference.Group == "远端分支")
            .ThenBy(reference => reference.Label, StringComparer.OrdinalIgnoreCase).ToList();
        var tags = references.Where(reference => reference.Group == "标签")
            .OrderBy(reference => reference.Label, StringComparer.OrdinalIgnoreCase).ToArray();
        if (tags.Length > 0)
            scopes.Add(new(CodeReportTagsScope, UiText.Get("全部标签"), "标签"));
        return new(scopes.ToArray(), tags);
    }

    private static async Task<CodeReportVersionCatalog> ReadSvnCodeReportScopesAsync(VcsRepository repository,
        CancellationToken token)
    {
        var info = await CheckedAsync(repository, token, "info", "--xml", "--", ".");
        var entry = XDocument.Parse(info).Root?.Element("entry");
        var url = entry?.Element("url")?.Value;
        var root = entry?.Element("repository")?.Element("root")?.Value;
        var relative = entry?.Element("relative-url")?.Value;
        var revision = entry?.Attribute("revision")?.Value;
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(root) || relative is null || !relative.StartsWith("^/", StringComparison.Ordinal)
            || !long.TryParse(revision, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            throw new InvalidDataException(UiText.Get("无法读取项目的 SVN 工作副本地址。"));

        var path = Uri.UnescapeDataString(relative[2..]);
        var current = new VcsReference(path, "^/" + path, "SVN", $"{url}@{revision}", Current: true);
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var layoutIndex = Array.FindIndex(parts, part => part is "trunk" or "branches" or "tags");
        var layoutPath = layoutIndex < 0 ? path : string.Join('/', parts.Take(layoutIndex));
        var suffix = layoutIndex < 0 ? "" : string.Join('/', parts.Skip(layoutIndex + (parts[layoutIndex] == "trunk" ? 1 : 2)));
        var layoutUrl = SvnChild(root, layoutPath);
        try
        {
            var peg = (await CheckedAsync(repository, token, "info", "--show-item", "revision", "-r", "HEAD", "--", $"{layoutUrl}@HEAD")).Trim();
            if (!long.TryParse(peg, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                throw new InvalidDataException(UiText.Get("无法读取 SVN 仓库的最新修订号。"));

            var folders = await ReadDirectoriesAsync(layoutPath, peg);
            var scopes = new List<VcsReference> { path == layoutPath ? current with { Target = $"{url}@{peg}" } : current };
            if (folders.Contains("trunk", StringComparer.Ordinal))
                AddScope(JoinPath(JoinPath(layoutPath, "trunk"), suffix), "trunk");

            var groups = await Task.WhenAll(folders.Where(folder => folder is "branches" or "tags").Select(async folder =>
            {
                var folderPath = JoinPath(layoutPath, folder);
                return (Group: folder, Path: folderPath, Children: await ReadDirectoriesAsync(folderPath, peg));
            }));
            foreach (var group in groups)
                foreach (var child in group.Children)
                    AddScope(JoinPath(JoinPath(group.Path, child), suffix), group.Group);

            return new(scopes.OrderByDescending(scope => scope.Current).ThenBy(scope => scope.Group == "tags")
                .ThenBy(scope => scope.Label, StringComparer.OrdinalIgnoreCase).ToArray(), []);

            void AddScope(string scopePath, string group)
            {
                var match = scopePath == path;
                var scope = new VcsReference(scopePath, "^/" + scopePath, group, $"{SvnChild(root, scopePath)}@{peg}", match);
                if (match)
                    scopes[0] = scope;
                else
                    scopes.Add(scope);
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException)
        {
            return new([current], [], UiText.Format("无法列出 SVN 分支和标签。{0}", error.Message));
        }

        async Task<string[]> ReadDirectoriesAsync(string directory, string peg)
        {
            var listing = await CheckedAsync(repository, token, "list", "--xml", "--depth", "immediates", "--", $"{SvnChild(root, directory)}@{peg}");
            return XDocument.Parse(listing).Descendants("entry").Where(item => (string?)item.Attribute("kind") == "dir")
                .Select(item => (string?)item.Element("name")).OfType<string>().ToArray();
        }

        static string JoinPath(string parent, string child) => parent.Length == 0 ? child : child.Length == 0 ? parent : $"{parent}/{child}";
    }

    internal static async Task<CodeReportVersionPage> ReadCodeReportVersionsAsync(VcsRepository repository,
        CodeReportVersionCatalog catalog, VcsReference scope, int skip, string? oldest, CancellationToken token)
    {
        var count = (CodeReportVersionPageSize + 1).ToString(CultureInfo.InvariantCulture);
        if (repository.Kind == RepositoryKind.Svn && scope.Target is { } target)
        {
            var start = oldest is null ? target[(target.LastIndexOf('@') + 1)..]
                : (long.Parse(oldest, CultureInfo.InvariantCulture) - 1).ToString(CultureInfo.InvariantCulture);
            var log = await CheckedAsync(repository, token, "log", "--xml", "--limit", count, "-r", $"{start}:0", "--", target);
            var entries = XDocument.Parse(log).Descendants("logentry").Where(entry => entry.Attribute("revision") is not null)
                .Select(entry =>
                {
                    var id = entry.Attribute("revision")!.Value;
                    var subject = Subject(entry.Element("msg")?.Value);
                    return new CodeReportRevision(id, $"r{id} · {scope.Label}", scope.Name, $"r{id}  {subject}", target);
                }).ToArray();
            return new(entries.Take(CodeReportVersionPageSize).ToArray(), entries.Length > CodeReportVersionPageSize);
        }

        if (scope.Name == CodeReportTagsScope)
        {
            var tags = catalog.Tags.Select(tag => new CodeReportRevision(tag.Target!, tag.Label, scope.Name,
                $"{tag.Label}  ·  {tag.Target![..10]}")).ToArray();
            return new(tags, false);
        }

        var output = await CheckedAsync(repository, token, "log", "--topo-order", "--no-notes", "--no-decorate",
            "--no-show-signature", "-z", "--abbrev=10", "--format=%H%x00%h%x00%s", "-n", count,
            $"--skip={skip.ToString(CultureInfo.InvariantCulture)}", scope.Target!, "--");
        var tagsByCommit = catalog.Tags.ToLookup(tag => tag.Target, tag => tag.Label);
        var commits = output.TrimEnd('\0').Split('\0').Chunk(3).Where(fields => fields.Length == 3)
            .Select(fields =>
            {
                var tags = string.Join(" · ", tagsByCommit[fields[0]]);
                var version = tags.Length == 0 ? fields[1] : $"{fields[1]} · {tags}";
                return new CodeReportRevision(fields[0], $"{scope.Label} · {version}", scope.Name, $"{version}  {Subject(fields[2])}");
            }).ToArray();
        return new(commits.Take(CodeReportVersionPageSize).ToArray(), commits.Length > CodeReportVersionPageSize);
    }
}
