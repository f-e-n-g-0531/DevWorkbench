using System.IO;
using System.Text;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal static partial class VcsReader
{
    internal static async Task StageAllGitFilesAsync(VcsRepository repository, CancellationToken token)
    {
        await RequireGitRootAsync(repository, token);
        await RepositoryCommand.CheckedAsync(repository, token, "add", "-A", "--", ".");
    }

    internal static async Task DiscardGitFilesAsync(VcsRepository repository, VcsChange[] files, CancellationToken token)
    {
        await RequireGitRootAsync(repository, token);
        var current = await WorkingAsync(repository, token);
        var changes = current.Changes.ToHashSet();
        if (files.Length == 0 || files.Any(file => file.IsSubmodule || file.Area != ChangeArea.Working
            || !changes.Contains(file)))
            throw new InvalidDataException(UiText.Get("所选文件的变更已变化，请刷新后重试。"));

        var pathspecFile = Path.Combine(Path.GetTempPath(), $"DevWorkbench-git-pathspec-{Guid.NewGuid():N}.tmp");
        try
        {
            var pathspecs = string.Join('\0', GitFilePaths(files)) + '\0';
            await File.WriteAllBytesAsync(pathspecFile, Encoding.UTF8.GetBytes(pathspecs), token);
            await RepositoryCommand.CheckedAsync(repository, token,
                ["restore", "--worktree", $"--pathspec-from-file={pathspecFile}", "--pathspec-file-nul"]);
        }
        finally
        {
            try
            {
                File.Delete(pathspecFile);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    internal static async Task DiscardGitSubmoduleAsync(VcsRepository repository, string path, CancellationToken token)
    {
        await RequireGitRootAsync(repository, token);
        var directory = FindSubmoduleDirectory(repository.Path, path);
        var entry = (await RepositoryCommand.CheckedAsync(repository, token, "ls-files", "--stage", "-z", "--", path))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var header = entry is [string row] ? row.Split('\t', 2)[0].Split(' ') : [];
        if (directory is null || header is not ["160000", var revision, "0"])
            throw new InvalidDataException(UiText.Get("子模块尚未检出或存在冲突。"));

        var child = new VcsRepository(directory, RepositoryKind.Git) { Credentials = repository.Credentials };
        await RequireGitRootAsync(child, token);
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
        await RequireGitRootAsync(repository, token);
        var tool = await ConfiguredGitDiffToolAsync(repository, token);
        string[] options = files.All(file => file.Area == ChangeArea.Staged) ? ["--cached"] : [];
        await RepositoryCommand.CheckedAsync(repository, token, ["difftool", "--no-prompt", $"--tool={tool}", .. options, "--", .. GitFilePaths(files)]);
    }

    private static async Task<string> ConfiguredGitDiffToolAsync(VcsRepository repository, CancellationToken token)
    {
        var configured = await RepositoryCommand.RunAsync(repository, token, "config", "--get", "diff.tool");
        if (configured.ExitCode != 0 || string.IsNullOrWhiteSpace(configured.Output))
            throw new InvalidDataException(UiText.Get("请先在 Git 配置中设置 diff.tool。"));
        return configured.Output.Trim();
    }

    private static async Task<string> PushStashAsync(VcsRepository repository, string[] arguments, CancellationToken token)
    {
        var output = await RepositoryCommand.CheckedAsync(repository, token, arguments,
            new Dictionary<string, string> { ["LC_ALL"] = "C" });
        return output.Trim() == "No local changes to save" ? UiText.Get("没有可贮藏的本地变更。") : output.TrimEnd();
    }

    internal static async Task<string> StashGitFilesAsync(VcsRepository repository, VcsChange[] files, string message, CancellationToken token)
    {
        await RequireGitRootAsync(repository, token);
        string[] untracked = files.Any(file => file.Area == ChangeArea.Untracked) ? ["--include-untracked"] : [];
        // Git stash generates its own pathspecs when cleaning untracked files.
        var paths = GitFilePaths(files).Select(path => $":(top,literal){path}");
        return await PushStashAsync(repository, ["stash", "push", .. untracked, "--message", message, "--", .. paths], token);
    }

    internal static async Task IgnoreGitFilesAsync(VcsRepository repository, VcsChange[] files, bool local, CancellationToken token)
    {
        await RequireGitRootAsync(repository, token);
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
        await RequireGitRootAsync(repository, token);
        await RepositoryCommand.CheckedAsync(repository, token, ["lfs", "track", "--filename", "--", .. files.Select(file => file.Path)]);
    }

    internal static async Task ExportGitFilePatchAsync(VcsRepository repository, VcsChange[] files, Stream output,
        CancellationToken token)
    {
        await RequireGitRootAsync(repository, token);
        string[] flags = ["--binary", "--no-ext-diff", "--no-textconv", "--no-color", "--src-prefix=a/", "--dst-prefix=b/"];
        var tracked = GitFilePaths(files.Where(file => file.Area == ChangeArea.Working));
        if (tracked.Length > 0)
            await output.WriteAsync((await ReadPatchAsync(repository, token, ["diff", .. flags, "--", .. tracked])).GetBytes(), token);
        var staged = GitFilePaths(files.Where(file => file.Area == ChangeArea.Staged));
        if (staged.Length > 0)
            await output.WriteAsync((await ReadPatchAsync(repository, token, ["diff", "--cached", .. flags, "--", .. staged])).GetBytes(), token);
        foreach (var file in files.Where(file => file.Area == ChangeArea.Untracked))
        {
            RequireLocalWorkingFile(repository, file.Path);
            var result = await RepositoryCommand.RunAsync(repository, token, ["diff", "--no-index", .. flags, "--", "/dev/null", file.Path], null, patchBytes: true);
            if (result.ExitCode != 1 || result.Output.Length == 0)
                throw new IOException(result.Error.Trim());
            await output.WriteAsync(new VcsPatch(result.Output).GetBytes(), token);
        }
        if (output.Length == 0)
            throw new InvalidDataException(UiText.Get("所选文件没有可导出的补丁。"));
    }

    internal static async Task ExportGitHistoryPatchAsync(VcsRepository repository, VcsChange[] files,
        VcsCommit? selected, string? parent, RevisionPair? comparison, Stream output, CancellationToken token)
    {
        await RequireGitRootAsync(repository, token);
        foreach (var group in files.GroupBy(file => file.SourceCommit).Reverse())
        {
            var commit = group.Key ?? selected;
            var from = group.Key is not null ? group.Key.FirstParent : comparison?.From ?? parent ?? commit?.FirstParent;
            var to = comparison?.To ?? commit?.Id;
            var tracked = GitFilePaths(group.Where(file => file.Area != ChangeArea.Untracked));
            if (tracked.Length > 0)
            {
                string[] endpoints = comparison is { ToWorkingTree: true } ? [from!]
                    : from is null ? ["--root", "-r", "-p", "--no-commit-id", to!] : [from, to!];
                var patch = await ReadPatchAsync(repository, token, [from is null ? "diff-tree" : "diff", "--binary",
                    "--no-ext-diff", "--no-textconv", "--no-color", "--no-relative", "--src-prefix=a/", "--dst-prefix=b/",
                    "-M", .. endpoints, "--", .. tracked]);
                await output.WriteAsync(patch.GetBytes(), token);
            }
            var untracked = group.Where(file => file.Area == ChangeArea.Untracked).ToArray();
            if (untracked.Length > 0)
                await ExportGitFilePatchAsync(repository, untracked, output, token);
        }
        if (output.Length == 0)
            throw new InvalidDataException(UiText.Get("所选文件没有可导出的补丁。"));
    }

    internal static async Task ExportGitStashPatchAsync(VcsRepository repository, GitChoice stash, Stream output,
        CancellationToken token)
    {
        await RequireGitRootAsync(repository, token);
        var current = await GitRepositoryAsync(repository, token);
        if (!current.Stashes.Any(item => item.Value == stash.Value && item.ObjectId == stash.ObjectId))
            throw new InvalidDataException(UiText.Get("所选贮藏已变化，请刷新后重试。"));
        var result = await RepositoryCommand.RunAsync(repository, token,
            ["stash", "show", "--include-untracked", "--patch", "--binary", "--no-color", "--no-ext-diff", "--no-textconv", stash.ObjectId!],
            null, binary: true);
        if (result.ExitCode != 0)
            throw new IOException(result.Error.Trim());
        if (result.Output.Length == 0)
            throw new InvalidDataException(UiText.Get("所选文件没有可导出的补丁。"));
        await output.WriteAsync(Encoding.Latin1.GetBytes(result.Output), token);
    }

    private static string[] GitFilePaths(IEnumerable<VcsChange> files) => files
        .SelectMany(file => file.OldPath is { } old ? new[] { old, file.Path } : [file.Path])
        .Distinct(StringComparer.Ordinal).ToArray();

    private static string EscapeGitFilePattern(string path) =>
        string.Concat(path.Select(character => character is '[' or ']' or '?' or '*' or '\\' or ' ' ? $"\\{character}" : character.ToString()));

}
