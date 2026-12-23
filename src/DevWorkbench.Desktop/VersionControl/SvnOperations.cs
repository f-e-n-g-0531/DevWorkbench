using System.IO;
using System.Xml.Linq;

namespace DevWorkbench.Desktop;

internal sealed record SvnLocation(string Root, string Url, string Revision);
internal sealed record SvnBrowserEntry(string Name, bool Folder, string Revision, string Author, string Owner);
internal sealed record SvnListing(SvnLocation Location, string Directory, SvnBrowserEntry[] Entries);

internal static class SvnOperations
{
    internal static async Task<SvnLocation> SvnLocationAsync(VcsRepository repository, CancellationToken token)
    {
        var xml = await RepositoryCommand.CheckedAsync(repository, token, "info", "--xml", "--", ".");
        var entry = XDocument.Parse(xml).Root?.Element("entry");
        if (entry?.Element("repository")?.Element("root")?.Value is not { } root
            || entry.Element("url")?.Value is not { } url || entry.Attribute("revision")?.Value is not { } revision)
            throw new InvalidDataException(UiText.Get("无法确定 SVN 工作副本对应的仓库地址。"));
        return new(root, url, revision);
    }

    internal static string SvnBranchPath(SvnLocation location)
    {
        var root = location.Root.TrimEnd('/');
        var url = location.Url.TrimEnd('/');
        return url == root ? "^/" : "^/" + url[(root.Length + 1)..];
    }

    internal static async Task<SvnListing> BrowseSvnAsync(VcsRepository repository, SvnLocation? location,
        string? directory, CancellationToken token)
    {
        location ??= await SvnLocationAsync(repository, token);
        directory ??= location.Url;
        CheckSvnDirectory(location, directory);
        var xml = await RepositoryCommand.CheckedAsync(repository, token, "list", "--xml", "--depth", "immediates",
            "--", directory + "@HEAD");
        var entries = XDocument.Parse(xml).Descendants("entry").Select(entry => new SvnBrowserEntry(
            entry.Element("name")!.Value, (string?)entry.Attribute("kind") == "dir",
            (string?)entry.Element("commit")?.Attribute("revision") ?? "",
            entry.Element("commit")?.Element("author")?.Value ?? "", entry.Element("lock")?.Element("owner")?.Value ?? ""))
            .OrderByDescending(row => row.Folder).ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        return new(location, directory, entries);
    }

    private static void CheckSvnDirectory(SvnLocation location, string directory)
    {
        if (directory != location.Root && !directory.StartsWith(location.Root.TrimEnd('/') + "/", StringComparison.Ordinal))
            throw new InvalidDataException(UiText.Get("目标目录不在当前 SVN 仓库内。"));
    }

    internal static async Task<string> SwitchSvnAsync(VcsRepository repository, SvnLocation original, string directory,
        CancellationToken token)
    {
        var current = await SvnLocationAsync(repository, token);
        CheckSvnDirectory(current, directory);
        if (current != original)
            throw new InvalidDataException(UiText.Get("工作副本已变化，请重新打开仓库浏览器。"));
        var output = await RepositoryCommand.CheckedAsync(repository, token, "switch", "--ignore-externals", "--accept",
            "postpone", "--", directory + "@HEAD", ".");
        return await CheckSvnResultAsync(repository, output, token);
    }

    internal static async Task<string> SvnIncomingAsync(VcsRepository repository, CancellationToken token, params string[] paths)
    {
        string[] targets = paths.Length == 0 ? ["."] : paths.Select(path => path + "@").ToArray();
        var xml = await RepositoryCommand.CheckedAsync(repository, token, ["status", "--show-updates", "--xml",
            "--ignore-externals", "--", .. targets]);
        var doc = XDocument.Parse(xml);
        var lines = new List<string>();
        foreach (var entry in doc.Descendants("entry"))
        {
            var remote = entry.Element("repos-status");
            var status = (string?)remote?.Attribute("item") switch
            {
                "added" => "A", "modified" => "M", "deleted" => "D", "replaced" => "R",
                _ => (string?)remote?.Attribute("props") == "modified" ? "P" : null
            };
            if (status is null) continue;
            var local = VcsReader.ReadSvnStatus(entry);
            lines.Add($"{status}   {entry.Attribute("path")?.Value}" +
                (local is null ? "" : "    " + UiText.Get("（本地也有变更）")));
        }
        var revision = doc.Descendants("against").FirstOrDefault()?.Attribute("revision")?.Value ?? "HEAD";
        var title = UiText.Format("远端修订 {0} · {1} 项待更新", revision, lines.Count);
        return lines.Count == 0 ? title : title + "\n" + UiText.Get("A 新增    M 修改    D 删除    R 替换    P 属性") +
            "\n\n" + string.Join('\n', lines);
    }

    internal static async Task<string> SvnDetailsAsync(VcsRepository repository, string path, CancellationToken token)
    {
        var target = path + "@";
        var info = await RepositoryCommand.CheckedAsync(repository, token, "info", "--", target);
        var properties = await RepositoryCommand.CheckedAsync(repository, token, "proplist", "--verbose", "--", target);
        return info.TrimEnd() + "\n\n" + (string.IsNullOrWhiteSpace(properties) ? UiText.Get("未设置 SVN 属性。") : properties);
    }

    internal static async Task<string> UpdateSvnPathsAsync(VcsRepository repository, string[] paths, CancellationToken token)
    {
        var output = await RepositoryCommand.CheckedAsync(repository, token, ["update", "--ignore-externals", "--accept", "postpone",
            "--revision", "HEAD", "--", .. paths.Select(path => path + "@")]);
        return await CheckSvnResultAsync(repository, output, token);
    }

    internal static async Task<string> ChangeSvnLockAsync(VcsRepository repository, string path, bool unlock, CancellationToken token)
    {
        WorkingFileAccess.RequireLocalWorkingFile(repository, path);
        var xml = await RepositoryCommand.CheckedAsync(repository, token, "info", "--xml", "--", path + "@");
        var root = XDocument.Parse(xml).Descendants("wcroot-abspath").FirstOrDefault()?.Value;
        if (root is null || !Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository.Path)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(UiText.Get("请选择当前工作副本中的受控文件。"));
        return await RepositoryCommand.CheckedAsync(repository, token, unlock ? "unlock" : "lock", "--", path + "@");
    }

    internal static async Task<string> ReverseSvnRevisionAsync(VcsRepository repository, string revision, SvnLocation expected, bool preview,
        CancellationToken token)
    {
        if (!long.TryParse(revision, out var number) || number <= 0)
            throw new InvalidDataException(UiText.Get("无效的 SVN 修订号。"));
        var location = await SvnLocationAsync(repository, token);
        if (location != expected)
            throw new InvalidDataException(UiText.Get("SVN 工作副本已变化，请重新预演。"));
        string[] options = preview ? ["--dry-run"] : [];
        var output = await RepositoryCommand.CheckedAsync(repository, token, ["merge", .. options, "--accept", "postpone",
            "-c", $"-{number}", "--", location.Url + "@HEAD", "."]);
        return preview ? output : await CheckSvnResultAsync(repository, output, token);
    }

    // SVN can exit successfully with postponed text, property or tree conflicts.
    internal static async Task<string> CheckSvnResultAsync(VcsRepository repository, string output, CancellationToken token)
    {
        try
        {
            var state = await VcsReader.WorkingAsync(repository, token);
            var conflicts = state.Changes.Where(file => file.Area == ChangeArea.Conflict).Select(file => file.Path).ToArray();
            if (conflicts.Length > 0)
                throw new VcsAttentionException(UiText.Format("SVN 工作副本仍有 {0} 项冲突，请检查后再提交。", conflicts.Length)
                    + "\n" + string.Join('\n', conflicts) + "\n" + output);
            if (!string.IsNullOrWhiteSpace(output))
                return output.TrimEnd();
            var location = await SvnLocationAsync(repository, token);
            return UiText.Format("SVN 工作副本根目录当前修订为 r{0}。", location.Revision);
        }
        catch (Exception error) when (error is not VcsAttentionException && error is (IOException or InvalidDataException
            or System.ComponentModel.Win32Exception or UnauthorizedAccessException or System.Xml.XmlException or OperationCanceledException))
        {
            throw new VcsAttentionException(UiText.Get("命令已执行，无法核对工作区状态，请刷新后检查。") + "\n" + error.Message);
        }
    }

    internal static async Task<string> UpdateSvnAsync(VcsRepository repository, CancellationToken token, string? revision = null)
    {
        await RepositoryCommand.CheckedAsync(repository, token, "update", "--ignore-externals", "--accept", "postpone", "--quiet",
            "--revision", revision ?? "HEAD", "--", ".");
        return await CheckSvnResultAsync(repository, "", token);
    }
}
