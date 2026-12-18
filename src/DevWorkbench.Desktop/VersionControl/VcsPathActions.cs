using System.IO;
using System.Xml.Linq;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal static partial class VcsReader
{
    internal static async Task StopTrackingAsync(VcsRepository repository, VcsChange[] files, CancellationToken token)
    {
        await RequireGitRootAsync(repository, token);
        var changes = (await WorkingAsync(repository, token)).Changes;
        var eligible = StopTrackingCandidates(changes, changes);
        if (files.Length == 0 || files.Except(eligible).Any())
            throw new InvalidDataException(UiText.Get("所选文件的变更已变化，请刷新后重试。"));
        foreach (var file in files)
            RequireLocalWorkingFile(repository, file.Path);
        await RepositoryCommand.CheckedAsync(repository, token, ["rm", "--cached", "--", .. files.Select(file => file.Path)]);
    }

    internal static VcsChange[] StopTrackingCandidates(VcsChange[] files, VcsChange[] changes)
    {
        var staged = GitFilePaths(changes.Where(file => file.Area == ChangeArea.Staged)).ToHashSet(StringComparer.Ordinal);
        return files.Where(file => file is { Area: ChangeArea.Working, Status: "M", IsDirectory: false, IsSubmodule: false }
            && !staged.Contains(file.Path)).ToArray();
    }

    internal static async Task ChangeSvnListAsync(VcsRepository repository, VcsChange[] files, string? name, CancellationToken token)
    {
        await ValidateSvnFileSelectionAsync(repository, files, token);
        foreach (var file in files)
            RequireLocalWorkingFile(repository, file.Path);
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

    internal static async Task<string> FolderHistoryAsync(VcsRepository repository, string path, CancellationToken token)
    {
        if (repository.Kind == RepositoryKind.Git)
            return await RepositoryCommand.CheckedAsync(repository, token, "log", "--max-count=100", "--no-notes",
                "--no-show-signature", "--format=%h  %as  %an  %s", "--", path);
        var xml = await RepositoryCommand.CheckedAsync(repository, token, "log", "--xml", "--limit", "100", "--", path + "@BASE");
        return string.Join('\n', XDocument.Parse(xml).Descendants("logentry").Select(entry =>
            $"r{entry.Attribute("revision")?.Value}  {entry.Element("date")?.Value.Split('T')[0]}  {entry.Element("author")?.Value}  {Subject(entry.Element("msg")?.Value)}"));
    }
}
