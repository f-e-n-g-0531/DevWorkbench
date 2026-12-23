using System.IO;
using System.Text;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal static class VcsGitFiles
{
    internal static async Task StageAllGitFilesAsync(VcsRepository repository, CancellationToken token)
    {
        await GitRepositoryState.RequireRootAsync(repository, token);
        await RepositoryCommand.CheckedAsync(repository, token, "add", "-A", "--", ".");
    }

    internal static async Task DiscardGitFilesAsync(VcsRepository repository, VcsChange[] files, CancellationToken token)
    {
        await GitRepositoryState.RequireRootAsync(repository, token);
        var current = await VcsReader.WorkingAsync(repository, token);
        var changes = current.Changes.ToHashSet();
        if (files.Length == 0 || files.Any(file => file.IsSubmodule || file.Area != ChangeArea.Working
            || !changes.Contains(file)))
            throw new InvalidDataException(UiText.Get("所选文件的变更已变化，请刷新后重试。"));

        await RunGitSelectionAsync(repository, files, ["restore", "--worktree"], token);
    }

    internal static async Task RunGitSelectionAsync(VcsRepository repository, VcsChange[] files,
        string[] command, CancellationToken token)
    {
        // A literal Git pathspec still matches descendants when a file has become a directory.
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            if ((!file.IsDirectory && !file.IsSubmodule && Directory.Exists(Path.Combine(repository.Path, file.Path)))
                || (file.OldPath is { } old && Directory.Exists(Path.Combine(repository.Path, old))))
                throw new InvalidDataException(UiText.Get("所选文件的变更已变化，请刷新后重试。"));
        }

        var pathspecFile = Path.Combine(Path.GetTempPath(), $"DevWorkbench-git-pathspec-{Guid.NewGuid():N}.tmp");
        try
        {
            var pathspecs = string.Join('\0', GitFilePaths(files)) + '\0';
            await File.WriteAllBytesAsync(pathspecFile, Encoding.UTF8.GetBytes(pathspecs), token);
            await RepositoryCommand.CheckedAsync(repository, token,
                [.. command, $"--pathspec-from-file={pathspecFile}", "--pathspec-file-nul"]);
        }
        finally
        {
            RepositoryCommand.DeleteTemporaryFile(pathspecFile);
        }
    }

    internal static async Task StopTrackingAsync(VcsRepository repository, VcsChange[] files, CancellationToken token)
    {
        await GitRepositoryState.RequireRootAsync(repository, token);
        var changes = (await VcsReader.WorkingAsync(repository, token)).Changes;
        var eligible = StopTrackingCandidates(changes, changes);
        if (files.Length == 0 || files.Except(eligible).Any())
            throw new InvalidDataException(UiText.Get("所选文件的变更已变化，请刷新后重试。"));
        foreach (var file in files)
            WorkingFileAccess.RequireLocalWorkingFile(repository, file.Path);
        await RunGitSelectionAsync(repository, files.Select(file => file with { OldPath = null }).ToArray(), ["rm", "--cached"], token);
    }

    internal static VcsChange[] StopTrackingCandidates(VcsChange[] files, VcsChange[] changes)
    {
        var staged = GitFilePaths(changes.Where(file => file.Area == ChangeArea.Staged)).ToHashSet(StringComparer.Ordinal);
        return files.Where(file => file is { Area: ChangeArea.Working, Status: "M", IsDirectory: false, IsSubmodule: false }
            && !staged.Contains(file.Path)).ToArray();
    }

    internal static async Task DiscardGitSubmoduleAsync(VcsRepository repository, string path, CancellationToken token)
    {
        await GitRepositoryState.RequireRootAsync(repository, token);
        var directory = VcsSubmodules.FindSubmoduleDirectory(repository.Path, path);
        var entry = (await RepositoryCommand.CheckedAsync(repository, token, "ls-files", "--stage", "-z", "--", path))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var header = entry is [string row] ? row.Split('\t', 2)[0].Split(' ') : [];
        if (directory is null || header is not ["160000", var revision, "0"])
            throw new InvalidDataException(UiText.Get("子模块尚未检出或存在冲突。"));

        var child = new VcsRepository(directory, RepositoryKind.Git) { Credentials = repository.Credentials };
        await GitRepositoryState.RequireRootAsync(child, token);
        await RepositoryCommand.CheckedAsync(child, token, "cat-file", "-e", $"{revision}^{{commit}}");
        await RepositoryCommand.CheckedAsync(child, token, "restore", "--source=HEAD", "--staged", "--worktree", "--no-recurse-submodules", "--", ".");
        await RepositoryCommand.CheckedAsync(child, token, "checkout", "--detach", "--no-recurse-submodules", "--no-overwrite-ignore", revision);
    }

    internal static Task<string> GitWorkingFileDetailsAsync(VcsRepository repository, VcsChange file, bool blame, CancellationToken token) =>
        blame ? RepositoryCommand.CheckedAsync(repository, token, "blame", "--date=short", "--", file.Path)
            : RepositoryCommand.CheckedAsync(repository, token, ["log", "--max-count=100", "--format=%h  %as  %an  %s", "--no-notes",
                .. file.IsSubmodule ? Array.Empty<string>() : ["--follow"], "--",
                file.Area == ChangeArea.Working && file.OldPath is { } previous ? previous : file.Path]);

    internal static async Task GitExternalDiffAsync(VcsRepository repository, VcsChange[] files, CancellationToken token)
    {
        await GitRepositoryState.RequireRootAsync(repository, token);
        var tool = await ConfiguredGitDiffToolAsync(repository, token);
        string[] options = files.All(file => file.Area == ChangeArea.Staged) ? ["--cached"] : [];
        await RepositoryCommand.CheckedAsync(repository, token, ["difftool", "--no-prompt", $"--tool={tool}", .. options, "--", .. GitFilePaths(files)]);
    }

    internal static async Task<string> ConfiguredGitDiffToolAsync(VcsRepository repository, CancellationToken token)
    {
        var configured = await RepositoryCommand.RunAsync(repository, token, "config", "--get", "diff.tool");
        if (configured.ExitCode != 0 || string.IsNullOrWhiteSpace(configured.Output))
            throw new InvalidDataException(UiText.Get("请先在 Git 配置中设置 diff.tool。"));
        return configured.Output.Trim();
    }

    internal static async Task IgnoreGitFilesAsync(VcsRepository repository, VcsChange[] files, bool local, CancellationToken token)
    {
        await GitRepositoryState.RequireRootAsync(repository, token);
        var ignoreFile = local
            ? Path.GetFullPath((await RepositoryCommand.CheckedAsync(repository, token, "rev-parse", "--git-path", "info/exclude")).TrimEnd('\r', '\n'), repository.Path)
            : Path.Combine(repository.Path, ".gitignore");
        if (File.Exists(ignoreFile) && File.GetAttributes(ignoreFile).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException(UiText.Get("此路径包含链接，无法处理文件。"));
        Directory.CreateDirectory(Path.GetDirectoryName(ignoreFile)!);
        await File.AppendAllTextAsync(ignoreFile, "\n" + string.Join('\n', files.Select(file => "/" + EscapeGitFilePattern(file.Path))) + "\n", token);
    }

    internal static async Task TrackGitFilesWithLfsAsync(VcsRepository repository, VcsChange[] files, CancellationToken token)
    {
        await GitRepositoryState.RequireRootAsync(repository, token);
        await RepositoryCommand.CheckedAsync(repository, token, ["lfs", "track", "--filename", "--", .. files.Select(file => file.Path)]);
    }

    internal static string[] GitFilePaths(IEnumerable<VcsChange> files) => files
        .SelectMany(file => file.OldPath is { } old ? new[] { old, file.Path } : [file.Path])
        .Distinct(StringComparer.Ordinal).ToArray();

    private static string EscapeGitFilePattern(string path) =>
        string.Concat(path.Select(character => character is '[' or ']' or '?' or '*' or '\\' or ' ' ? $"\\{character}" : character.ToString()));
}
