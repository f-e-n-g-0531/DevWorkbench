using System.Globalization;
using System.IO;
using System.Xml.Linq;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record CodeReportVersionCatalog(VcsReference[] Scopes, VcsReference[] Tags, string? Notice = null,
    SvnCodeReportTree? Svn = null);
internal sealed record SvnCodeReportTree(string Root, string Revision, string LayoutPath, string[] Folders)
{
    internal VcsReference Directory(string path) => new(path, "^/" + path, "SVN",
        $"{VcsReader.SvnChild(Root, path)}@{Revision}");
}
internal sealed record CodeReportVersionPage(CodeReportRevision[] Versions, bool HasMore);

internal static partial class VcsReader
{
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
            .ThenBy(reference => reference.Label, StringComparer.OrdinalIgnoreCase).ToArray();
        var tags = references.Where(reference => reference.Group == "标签")
            .OrderBy(reference => reference.Label, StringComparer.OrdinalIgnoreCase).ToArray();
        return new(scopes, tags);
    }

    private static async Task<CodeReportVersionCatalog> ReadSvnCodeReportScopesAsync(VcsRepository repository,
        CancellationToken token)
    {
        var info = await RepositoryCommand.CheckedAsync(repository, token, "info", "--xml", "--", ".");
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
        var layoutPath = layoutIndex < 0 ? "" : string.Join('/', parts.Take(layoutIndex));
        var layoutUrl = SvnChild(root, layoutPath);
        try
        {
            var peg = (await RepositoryCommand.CheckedAsync(repository, token, "info", "--show-item", "revision", "-r", "HEAD", "--", $"{layoutUrl}@HEAD")).Trim();
            if (!long.TryParse(peg, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                throw new InvalidDataException(UiText.Get("无法读取 SVN 仓库的最新修订号。"));

            var folders = await ReadSvnCodeReportDirectoriesAsync(repository, $"{layoutUrl}@{peg}", token);
            var latest = $"{url}@{peg}";
            if (await IsSvnReportDirectoryAsync(repository, latest, token))
                current = current with { Target = latest };
            return new([current], [], Svn: new(root, peg, layoutPath, folders));
        }
        catch (Exception error) when (error is IOException or InvalidDataException)
        {
            return new([current], [], UiText.Format("无法列出 SVN 分支和标签。{0}", error.Message));
        }
    }

    internal static async Task<bool> IsSvnReportDirectoryAsync(VcsRepository repository, string target, CancellationToken token)
    {
        var info = await RepositoryCommand.RunAsync(repository, token, "info", "--show-item", "kind", "--", target);
        return info.ExitCode == 0 && info.Output.Trim() == "dir";
    }

    internal static async Task<string[]> ReadSvnCodeReportDirectoriesAsync(VcsRepository repository, string target,
        CancellationToken token)
    {
        var listing = await RepositoryCommand.CheckedAsync(repository, token, "list", "--xml", "--depth", "immediates", "--", target);
        return XDocument.Parse(listing).Descendants("entry").Where(item => (string?)item.Attribute("kind") == "dir")
            .Select(item => (string?)item.Element("name")).OfType<string>()
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ThenBy(name => name, StringComparer.Ordinal).ToArray();
    }

    internal static async Task<CodeReportVersionPage> ReadCodeReportVersionsAsync(VcsRepository repository,
        CodeReportVersionCatalog catalog, VcsReference scope, int skip, string? oldest, CancellationToken token)
    {
        var count = (CodeReportVersionPageSize + 1).ToString(CultureInfo.InvariantCulture);
        if (repository.Kind == RepositoryKind.Svn && scope.Target is { } target)
        {
            var start = oldest is null ? target[(target.LastIndexOf('@') + 1)..]
                : (long.Parse(oldest, CultureInfo.InvariantCulture) - 1).ToString(CultureInfo.InvariantCulture);
            var log = await RepositoryCommand.CheckedAsync(repository, token, "log", "--xml", "--limit", count, "-r", $"{start}:0", "--", target);
            var entries = XDocument.Parse(log).Descendants("logentry").Where(entry => entry.Attribute("revision") is not null)
                .Select(entry =>
                {
                    var id = entry.Attribute("revision")!.Value;
                    var subject = Subject(entry.Element("msg")?.Value);
                    return new CodeReportRevision(id, $"r{id} · {scope.Label}", scope.Name, $"r{id}  {subject}", target);
                }).ToArray();
            return new(entries.Take(CodeReportVersionPageSize).ToArray(), entries.Length > CodeReportVersionPageSize);
        }

        if (scope.Group == "标签")
        {
            var id = scope.Target!;
            return new([new(id, scope.Label, scope.Name, $"{scope.Label}  ·  {id[..10]}")], false);
        }

        var output = await RepositoryCommand.CheckedAsync(repository, token, "log", "--topo-order", "--no-notes", "--no-decorate",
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
