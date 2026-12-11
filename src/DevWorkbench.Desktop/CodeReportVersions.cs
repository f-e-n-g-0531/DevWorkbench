using System.Globalization;
using System.IO;
using System.Xml.Linq;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record CodeReportVersionCatalog(VcsReference[] Scopes, VcsReference[] Tags, string? SvnTarget = null);
internal sealed record CodeReportVersionPage(CodeReportRevision[] Versions, bool HasMore);

internal static partial class VcsReader
{
    internal const string CodeReportTagsScope = "tags";
    internal const int CodeReportVersionPageSize = 80;

    internal static async Task<CodeReportVersionCatalog> ReadCodeReportVersionCatalogAsync(VcsRepository repository,
        CancellationToken token)
    {
        if (repository.Kind == RepositoryKind.Svn)
        {
            var info = await CheckedAsync(repository, token, "info", "--xml", "--", ".");
            var entry = XDocument.Parse(info).Root?.Element("entry");
            var url = entry?.Element("url")?.Value;
            var revision = entry?.Attribute("revision")?.Value;
            if (string.IsNullOrEmpty(url) || !long.TryParse(revision, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                throw new InvalidDataException(UiText.Get("无法读取项目的 SVN 工作副本地址。"));
            var label = entry?.Element("relative-url")?.Value ?? UiText.Get("当前 SVN 路径");
            return new([new("svn", label, "SVN", Current: true)], [], $"{url}@{revision}");
        }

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

    internal static async Task<CodeReportVersionPage> ReadCodeReportVersionsAsync(VcsRepository repository,
        CodeReportVersionCatalog catalog, VcsReference scope, int skip, string? oldest, CancellationToken token)
    {
        var count = (CodeReportVersionPageSize + 1).ToString(CultureInfo.InvariantCulture);
        if (catalog.SvnTarget is { } target)
        {
            var start = oldest is null ? "HEAD"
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
