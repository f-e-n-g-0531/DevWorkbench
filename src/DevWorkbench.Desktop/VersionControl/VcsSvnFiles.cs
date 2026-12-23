using System.IO;
using System.Xml.Linq;

namespace DevWorkbench.Desktop;

internal static class VcsSvnFiles
{
    internal static async Task ValidateSvnFileSelectionAsync(VcsRepository repository, VcsChange[] files, CancellationToken token)
    {
        var current = await VcsReader.WorkingAsync(repository, token);
        var changes = current.Changes.ToHashSet();
        if (files.Length == 0 || files.Any(file => !changes.Contains(file)))
            throw new InvalidDataException(UiText.Get("选中的 SVN 变更已变化，请重新检查文件列表。"));
    }

    internal static async Task ApplySvnFileCommandAsync(VcsRepository repository, string[] command, VcsChange[] files,
        CancellationToken token)
    {
        await ValidateSvnFileSelectionAsync(repository, files, token);
        await RepositoryCommand.CheckedAsync(repository, token, [.. command, "--depth", "empty", "--", .. files.Select(SvnLocalTarget)]);
    }

    internal static async Task AddSvnFolderChangesAsync(VcsRepository repository, VcsChange[] files, CancellationToken token)
    {
        await ValidateSvnFileSelectionAsync(repository, files, token);
        await RepositoryCommand.CheckedAsync(repository, token,
            ["add", "--parents", "--depth", "infinity", "--", .. files.Select(SvnLocalTarget)]);
    }

    internal static async Task IgnoreSvnFilesAsync(VcsRepository repository, VcsChange[] files, string folder,
        CancellationToken token)
    {
        await ValidateSvnFileSelectionAsync(repository, files, token);
        var target = folder + "@";
        var properties = await RepositoryCommand.CheckedAsync(repository, token, "proplist", "--verbose", "--xml", "--depth", "empty", "--", target);
        var property = XDocument.Parse(properties).Descendants("property")
            .FirstOrDefault(item => (string?)item.Attribute("name") == "svn:ignore")?.Value ?? "";
        var existing = property.Split('\n').Select(line => line.TrimEnd('\r')).ToHashSet(StringComparer.Ordinal);
        var additions = files.Select(file => string.Concat(file.DisplayName.Select(character => character switch
            {
                '[' => "[[]",
                ']' => "[]]",
                _ => character.ToString()
            }))).Distinct(StringComparer.Ordinal).Where(pattern => !existing.Contains(pattern)).ToArray();
        if (additions.Length == 0)
            return;

        var updated = property.TrimEnd('\r', '\n');
        var valueFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(valueFile, string.Join('\n', new[] { updated }.Where(value => value.Length > 0)
                .Concat(additions)) + "\n", token);
            await RepositoryCommand.CheckedAsync(repository, token, "propset", "svn:ignore", "--file", valueFile, "--", target);
        }
        finally
        {
            RepositoryCommand.DeleteTemporaryFile(valueFile);
        }
    }

    internal static async Task<string> SvnWorkingFileUrlAsync(VcsRepository repository, VcsChange file, CancellationToken token) =>
        (await RepositoryCommand.CheckedAsync(repository, token, "info", "--show-item", "url", "--", SvnLocalTarget(file))).TrimEnd();

    private static string SvnLocalTarget(VcsChange file) => file.Path + "@";
    internal static async Task ChangeSvnListAsync(VcsRepository repository, VcsChange[] files, string? name, CancellationToken token)
    {
        await ValidateSvnFileSelectionAsync(repository, files, token);
        foreach (var file in files)
            WorkingFileAccess.RequireLocalWorkingFile(repository, file.Path);
        string[] args = name is null ? ["--remove", "--"] : ["--", name];
        await RepositoryCommand.CheckedAsync(repository, token, ["changelist", "--depth", "empty", .. args, .. files.Select(SvnLocalTarget)]);
    }

    internal static async Task<string> SvnListsAsync(VcsRepository repository, CancellationToken token)
    {
        var xml = await RepositoryCommand.CheckedAsync(repository, token, "status", "--xml", "--ignore-externals", "--", ".");
        var groups = XDocument.Parse(xml).Descendants("changelist").Select(list =>
            $"[{list.Attribute("name")?.Value}]\n" + string.Join('\n', list.Elements("entry").Select(item => item.Attribute("path")?.Value)));
        var text = string.Join("\n\n", groups);
        return text.Length == 0 ? UiText.Get("当前工作副本没有变更列表。") : text;
    }
}
