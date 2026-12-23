using System.IO;
using System.Text;
using System.Xml.Linq;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record HistoryFileVersion(string Revision, string Path, string? SvnUrl = null)
{
    internal string Label => Revision.Length >= 40 ? Revision[..10] : $"r{Revision}";
}

internal static class VcsHistoryFiles
{
    internal static async Task<string> SvnHistoryFileTargetAsync(VcsRepository repository, HistoryFileVersion version,
        CancellationToken token)
    {
        if (version.Revision == "BASE")
            return version.Path + "@BASE";
        var url = version.SvnUrl;
        if (url is null)
        {
            var info = await RepositoryCommand.CheckedAsync(repository, token, "info", "--xml", "-r", version.Revision, "--", ".");
            url = XDocument.Parse(info).Descendants("url").FirstOrDefault()?.Value
                ?? throw new InvalidDataException(UiText.Get("无法确定 SVN 工作副本对应的仓库地址。"));
        }
        return $"{SvnChild(url, version.Path)}@{version.Revision}";
    }

    internal static async Task ExportHistoryFileAsync(VcsRepository repository, HistoryFileVersion version,
        Stream output, CancellationToken token, int? previewLimit = null)
    {
        var args = repository.Kind == RepositoryKind.Git
            ? new[] { "cat-file", "blob", $"{version.Revision}:{version.Path}" }
            : new[] { "cat", "--ignore-keywords", "-r", version.Revision, "--",
                await SvnHistoryFileTargetAsync(repository, version, token) };
        var result = await RepositoryCommand.RunAsync(repository, token, args, null, outputStream: output, outputLimit: previewLimit);
        if (result.ExitCode != 0)
            throw new IOException(result.Error.Trim());
    }

    internal static async Task<string> HistoryFileDetailsAsync(VcsRepository repository, HistoryFileVersion version,
        string mode, DiffEncoding encoding, CancellationToken token)
    {
        if (mode == "文件内容")
        {
            using var preview = new MemoryStream();
            await ExportHistoryFileAsync(repository, version, preview, token, previewLimit: 2 * 1024 * 1024);
            var text = Encoding.Latin1.GetString(preview.GetBuffer(), 0, (int)preview.Length);
            return text.Contains('\0') ? UiText.Get("文件无法以 UTF-8 文本预览。")
                : VcsPatch.DecodeSourceLine(text, encoding);
        }

        var blame = mode == "逐行追踪";
        if (repository.Kind == RepositoryKind.Git)
            return blame
                ? await RepositoryCommand.CheckedAsync(repository, token, "blame", "--date=short", version.Revision, "--", version.Path)
                : await RepositoryCommand.CheckedAsync(repository, token, "log", "--max-count=100", "--format=%h  %as  %an  %s", "--no-notes",
                    "--follow", version.Revision, "--", version.Path);

        var target = await SvnHistoryFileTargetAsync(repository, version, token);
        return blame
            ? await RepositoryCommand.CheckedAsync(repository, token, "blame", "--", target)
            : await RepositoryCommand.CheckedAsync(repository, token, "log", "--limit", "100", "--", target);
    }

    internal static async Task RestoreHistoryFileAsync(VcsRepository repository, HistoryFileVersion version,
        CancellationToken token)
    {
        if (repository.Kind == RepositoryKind.Git)
        {
            await GitRepositoryState.RequireRootAsync(repository, token);
            var kind = await RepositoryCommand.CheckedAsync(repository, token, "cat-file", "-t", $"{version.Revision}:{version.Path}");
            if (kind.Trim() != "blob")
                throw new InvalidDataException(UiText.Get("所选修订中没有此文件。"));
            await RepositoryCommand.CheckedAsync(repository, token, "restore", $"--source={version.Revision}", "--worktree",
                "--overlay", "--no-recurse-submodules", "--", version.Path);
            return;
        }
        var svnTarget = await SvnHistoryFileTargetAsync(repository, version, token);
        var svnKind = await RepositoryCommand.CheckedAsync(repository, token, "info", "--show-item", "kind", "--", svnTarget);
        if (svnKind.Trim() != "file")
            throw new InvalidDataException(UiText.Get("所选修订中没有此文件。"));
        var output = await RepositoryCommand.CheckedAsync(repository, token, "update", "--ignore-externals", "--accept", "postpone",
            "--depth", "empty", "-r", version.Revision, "--", $"{version.Path}@");
        await SvnOperations.CheckSvnResultAsync(repository, output, token);
    }

    internal static async Task CompareHistoryFileExternallyAsync(VcsRepository repository, VcsChange file,
        HistoryFileVersion? before, HistoryFileVersion? after, string? workingFile, CancellationToken token)
    {
        var git = repository.Kind == RepositoryKind.Git ? repository : new(repository.Path, RepositoryKind.Git);
        var tool = await VcsGitFiles.ConfiguredGitDiffToolAsync(git, token);
        var temporary = Directory.CreateTempSubdirectory("DevWorkbench-diff-");
        try
        {
            var extension = Path.GetExtension(file.Path);
            var name = extension.Length <= 16 && extension.Skip(1).All(char.IsAsciiLetterOrDigit) ? "file" + extension : "file";
            var left = Path.Combine(temporary.CreateSubdirectory("before").FullName, name);
            var right = Path.Combine(temporary.CreateSubdirectory("after").FullName, name);
            await WriteVersionAsync(left, before);
            if (workingFile is not null)
                File.Copy(workingFile, right);
            else
                await WriteVersionAsync(right, after);

            var result = await RepositoryCommand.RunAsync(git, token, "-c", "core.autocrlf=false", "difftool", "--no-index",
                "--no-prompt", $"--tool={tool}", "--", left, right);
            if (result.ExitCode > 1)
                throw new IOException(result.Error.Trim());
        }
        finally
        {
            temporary.Delete(recursive: true);
        }

        async Task WriteVersionAsync(string path, HistoryFileVersion? version)
        {
            await using var output = File.Create(path);
            if (version is not null)
                await ExportHistoryFileAsync(repository, version, output, token);
        }
    }
    internal static async Task<(string Target, string Peg, string Before)> SvnHistoryTargetAsync(
        VcsRepository repository, VcsChange file, VcsCommit commit, CancellationToken token)
    {
        var revision = long.Parse(commit.Id, System.Globalization.CultureInfo.InvariantCulture);
        var before = (revision - 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var peg = file.Status == "D" ? before : commit.Id;
        var info = await RepositoryCommand.CheckedAsync(repository, token, "info", "--xml", "-r", peg, "--", ".");
        var url = XDocument.Parse(info).Descendants("url").FirstOrDefault()?.Value
            ?? throw new InvalidDataException(UiText.Get("无法确定 SVN 工作副本对应的仓库地址。"));
        return (SvnChild(url, file.Path), peg, before);
    }

    internal static string SvnChild(string url, string file) => file is "" or "." ? url
        : $"{url.TrimEnd('/')}/{string.Join('/', file.Split('/', '\\').Select(Uri.EscapeDataString))}";
}
