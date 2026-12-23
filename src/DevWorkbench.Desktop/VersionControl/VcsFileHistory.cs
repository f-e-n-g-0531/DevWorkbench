using System.Globalization;
using System.IO;
using System.Xml.Linq;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record FileHistoryEntry(VcsCommit Commit, VcsChange File, string? SvnUrl = null)
{
    public string DateLabel => Commit.Date?.ToLocalTime().ToString("yyyy-MM-dd") ?? "";
    public string Initial => string.IsNullOrWhiteSpace(Commit.Author) ? "?" : StringInfo.GetNextTextElement(Commit.Author);
    public string Description => $"{Commit.Id}  {Commit.Author}  {Commit.Date:g}\n{Commit.Message ?? Commit.Subject}\n{File.Label}";
    internal HistoryFileVersion Version => new(Commit.Id, File.Path, SvnUrl);
}

internal static class VcsFileHistory
{
    internal static async Task<FileHistoryEntry[]> FileHistoryAsync(VcsRepository repository, HistoryFileVersion start,
        int limit, CancellationToken token)
    {
        var count = limit.ToString(CultureInfo.InvariantCulture);
        if (repository.Kind == RepositoryKind.Git)
        {
            var log = await RepositoryCommand.CheckedAsync(repository, token, "log", "--follow", "--name-status", "-z",
                "--no-color", "--no-notes", "--no-show-signature", "--format=%H%x00%P%x00%aI%x00%an%x00%s",
                "-n", count, start.Revision, "--", start.Path);
            var fields = log.Split('\0');
            var rows = new List<FileHistoryEntry>();
            for (var i = 0; i + 6 < fields.Length;)
            {
                token.ThrowIfCancellationRequested();
                var id = fields[i++];
                var parents = fields[i++].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var date = DateTimeOffset.Parse(fields[i++], CultureInfo.InvariantCulture);
                var author = fields[i++];
                var subject = fields[i++];
                var status = fields[i++].TrimStart('\n');
                if (id.Length < 10 || status.Length == 0)
                    throw new InvalidDataException(UiText.Get("无法解析文件历史。"));
                var path = fields[i++];
                string? old = null;
                if (status[0] is 'R' or 'C')
                {
                    old = path;
                    path = fields[i++];
                }
                rows.Add(new(new(id, id[..10], subject, author, date, parents),
                    new(path, status[..1], ChangeArea.History, old)));
            }
            return rows.ToArray();
        }

        var target = await VcsHistoryFiles.SvnHistoryFileTargetAsync(repository, start, token);
        var info = XDocument.Parse(await RepositoryCommand.CheckedAsync(repository, token, "info", "--xml", "--", target));
        var relative = Uri.UnescapeDataString(info.Descendants("relative-url").First().Value.TrimStart('^'));
        var xml = await RepositoryCommand.CheckedAsync(repository, token, "log", "--xml", "-v", "--stop-on-copy", "--limit", count, "--", target);
        return XDocument.Parse(xml).Descendants("logentry").Select(entry =>
        {
            var revision = entry.Attribute("revision")!.Value;
            var message = entry.Element("msg")?.Value ?? "";
            var status = entry.Descendants("path").FirstOrDefault(p => p.Value == relative)?.Attribute("action")?.Value ?? "M";
            return new FileHistoryEntry(new(revision, $"r{revision}", message.Split('\n')[0].Trim(),
                entry.Element("author")?.Value ?? "", (DateTimeOffset?)entry.Element("date"), Message: message),
                new(start.Path, status, ChangeArea.History), start.SvnUrl);
        }).ToArray();
    }
    internal static async Task<string> FolderHistoryAsync(VcsRepository repository, string path, CancellationToken token)
    {
        if (repository.Kind == RepositoryKind.Git)
            return await RepositoryCommand.CheckedAsync(repository, token, "log", "--max-count=100", "--no-notes",
                "--no-show-signature", "--format=%h  %as  %an  %s", "--", path);
        var xml = await RepositoryCommand.CheckedAsync(repository, token, "log", "--xml", "--limit", "100", "--", path + "@BASE");
        return string.Join('\n', XDocument.Parse(xml).Descendants("logentry").Select(entry =>
            $"r{entry.Attribute("revision")?.Value}  {entry.Element("date")?.Value.Split('T')[0]}  {entry.Element("author")?.Value}  {RepositoryHistory.Subject(entry.Element("msg")?.Value)}"));
    }

    internal static async Task<string> GitCommitInfoAsync(VcsRepository repository, VcsCommit[] commits, CancellationToken token) =>
        (await RepositoryCommand.CheckedAsync(repository, token, ["show", "--no-patch", "--no-show-signature", "--no-notes",
            "--no-decorate", "--no-color", "--format=medium", .. commits.Select(commit => commit.Id), "--"])).TrimEnd();
}
