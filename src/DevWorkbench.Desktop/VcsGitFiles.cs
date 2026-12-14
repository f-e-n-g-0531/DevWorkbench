using System.IO;
using System.Text;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal static partial class VcsReader
{
    internal static async Task StageAllGitFilesAsync(VcsRepository repository, CancellationToken token)
    {
        await RequireGitRootAsync(repository, token);
        await CheckedAsync(repository, token, "add", "-A", "--", ".");
    }

    internal static async Task DiscardGitFilesAsync(VcsRepository repository, VcsChange[] files, CancellationToken token)
    {
        await RequireGitRootAsync(repository, token);
        var current = await WorkingAsync(repository, token);
        var changes = current.Changes.ToHashSet();
        if (files.Length == 0 || files.Any(file => file.IsSubmodule || file.Area is not (ChangeArea.Working or ChangeArea.Untracked)
            || !changes.Contains(file)))
            throw new InvalidDataException(UiText.Get("所选文件的变更已变化，请刷新后重试。"));

        var untracked = files.Where(file => file.Area == ChangeArea.Untracked)
            .Select(file => RequireLocalGitFile(repository, file.Path)).ToArray();
        var tracked = GitFilePaths(files.Where(file => file.Area == ChangeArea.Working));
        if (tracked.Length > 0)
            await CheckedAsync(repository, token, ["restore", "--worktree", "--", .. tracked]);
        foreach (var path in untracked)
        {
            token.ThrowIfCancellationRequested();
            File.Delete(path);
        }
    }

    internal static async Task DiscardGitSubmoduleAsync(VcsRepository repository, string path, CancellationToken token)
    {
        await RequireGitRootAsync(repository, token);
        var directory = FindSubmoduleDirectory(repository.Path, path);
        var entry = (await CheckedAsync(repository, token, "ls-files", "--stage", "-z", "--", path))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var header = entry is [string row] ? row.Split('\t', 2)[0].Split(' ') : [];
        if (directory is null || header is not ["160000", var revision, "0"])
            throw new InvalidDataException(UiText.Get("子模块尚未检出或存在冲突。"));

        var child = new VcsRepository(directory, RepositoryKind.Git) { Session = repository.Session };
        await RequireGitRootAsync(child, token);
        await CheckedAsync(child, token, "cat-file", "-e", $"{revision}^{{commit}}");
        await CheckedAsync(child, token, "restore", "--source=HEAD", "--staged", "--worktree", "--no-recurse-submodules", "--", ".");
        await CheckedAsync(child, token, "checkout", "--detach", "--no-recurse-submodules", "--no-overwrite-ignore", revision);
    }

    internal static Task<string> GitWorkingFileDetailsAsync(VcsRepository repository, VcsChange file, bool blame, CancellationToken token) =>
        blame ? CheckedAsync(repository, token, "blame", "--date=short", "--", file.Path)
            : CheckedAsync(repository, token, ["log", "--max-count=100", "--format=%h  %as  %an  %s", "--no-notes",
                .. file.IsSubmodule ? Array.Empty<string>() : ["--follow"], "--",
                file.Area == ChangeArea.Working && file.OldPath is { } previous ? previous : file.Path]);

    internal static async Task GitExternalDiffAsync(VcsRepository repository, VcsChange[] files, CancellationToken token)
    {
        await RequireGitRootAsync(repository, token);
        var tool = await ConfiguredGitDiffToolAsync(repository, token);
        await CheckedAsync(repository, token, ["difftool", "--no-prompt", $"--tool={tool}", "--", .. GitFilePaths(files)]);
    }

    private static async Task<string> ConfiguredGitDiffToolAsync(VcsRepository repository, CancellationToken token)
    {
        var configured = await RunAsync(repository, token, "config", "--get", "diff.tool");
        if (configured.ExitCode != 0 || string.IsNullOrWhiteSpace(configured.Output))
            throw new InvalidDataException(UiText.Get("请先在 Git 配置中设置 diff.tool。"));
        return configured.Output.Trim();
    }

    internal static async Task StashGitFilesAsync(VcsRepository repository, VcsChange[] files, string message, CancellationToken token)
    {
        await RequireGitRootAsync(repository, token);
        string[] untracked = files.Any(file => file.Area == ChangeArea.Untracked) ? ["--include-untracked"] : [];
        // Git stash generates its own pathspecs when cleaning untracked files.
        var paths = GitFilePaths(files).Select(path => $":(top,literal){path}");
        await CheckedAsync(repository, token, ["stash", "push", .. untracked, "--message", message, "--", .. paths]);
    }

    internal static async Task IgnoreGitFilesAsync(VcsRepository repository, VcsChange[] files, bool local, CancellationToken token)
    {
        await RequireGitRootAsync(repository, token);
        var ignoreFile = local
            ? Path.GetFullPath((await CheckedAsync(repository, token, "rev-parse", "--git-path", "info/exclude")).TrimEnd('\r', '\n'), repository.Path)
            : Path.Combine(repository.Path, ".gitignore");
        if (File.Exists(ignoreFile) && File.GetAttributes(ignoreFile).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException(UiText.Get("此路径包含链接，无法处理文件。"));
        Directory.CreateDirectory(Path.GetDirectoryName(ignoreFile)!);
        await File.AppendAllTextAsync(ignoreFile, "\n" + string.Join('\n', files.Select(file => "/" + EscapeGitFilePattern(file.Path))) + "\n", token);
    }

    internal static async Task TrackGitFilesWithLfsAsync(VcsRepository repository, VcsChange[] files, CancellationToken token)
    {
        await RequireGitRootAsync(repository, token);
        await CheckedAsync(repository, token, ["lfs", "track", "--filename", "--", .. files.Select(file => file.Path)]);
    }

    internal static async Task ExportGitFilePatchAsync(VcsRepository repository, VcsChange[] files, Stream output,
        CancellationToken token)
    {
        await RequireGitRootAsync(repository, token);
        string[] flags = ["--binary", "--no-ext-diff", "--no-textconv", "--no-color", "--src-prefix=a/", "--dst-prefix=b/"];
        var tracked = GitFilePaths(files.Where(file => file.Area == ChangeArea.Working));
        if (tracked.Length > 0)
            await output.WriteAsync((await ReadPatchAsync(repository, token, ["diff", .. flags, "--", .. tracked])).GetBytes(), token);
        foreach (var file in files.Where(file => file.Area == ChangeArea.Untracked))
        {
            RequireLocalGitFile(repository, file.Path);
            var result = await RunAsync(repository, token, ["diff", "--no-index", .. flags, "--", "/dev/null", file.Path], null, patchBytes: true);
            if (result.ExitCode != 1 || result.Output.Length == 0)
                throw new IOException(result.Error.Trim());
            await output.WriteAsync(new VcsPatch(result.Output).GetBytes(), token);
        }
    }

    internal static async Task ExportGitStashPatchAsync(VcsRepository repository, GitChoice stash, Stream output,
        CancellationToken token)
    {
        await RequireGitRootAsync(repository, token);
        var current = await GitRepositoryAsync(repository, token);
        if (!current.Stashes.Any(item => item.Value == stash.Value && item.ObjectId == stash.ObjectId))
            throw new InvalidDataException(UiText.Get("所选贮藏已变化，请刷新后重试。"));
        var result = await RunAsync(repository, token,
            ["stash", "show", "--include-untracked", "--patch", "--binary", "--no-color", "--no-ext-diff", "--no-textconv", stash.ObjectId!],
            null, binary: true);
        if (result.ExitCode != 0)
            throw new IOException(result.Error.Trim());
        await output.WriteAsync(Encoding.Latin1.GetBytes(result.Output), token);
    }

    private static string[] GitFilePaths(IEnumerable<VcsChange> files) => files
        .SelectMany(file => file.OldPath is { } old ? new[] { old, file.Path } : [file.Path])
        .Distinct(StringComparer.Ordinal).ToArray();

    private static string EscapeGitFilePattern(string path) =>
        string.Concat(path.Select(character => character is '[' or ']' or '?' or '*' or '\\' or ' ' ? $"\\{character}" : character.ToString()));

    private static string RequireLocalGitFile(VcsRepository repository, string name)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository.Path));
        var path = Path.GetFullPath(name, root);
        var relative = Path.GetRelativePath(root, path);
        if (relative == ".." || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            || Path.IsPathRooted(relative) || !File.Exists(path))
            throw new InvalidDataException(UiText.Get("所选文件的变更已变化，请刷新后重试。"));
        for (var entry = path; !entry.Equals(root, StringComparison.OrdinalIgnoreCase); entry = Path.GetDirectoryName(entry)!)
            if (File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException(UiText.Get("此路径包含链接，无法处理文件。"));
        return path;
    }
}
