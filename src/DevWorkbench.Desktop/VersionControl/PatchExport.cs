using System.IO;

namespace DevWorkbench.Desktop;

internal static class PatchExport
{
    private static async Task StreamPatchAsync(VcsRepository repository, Stream output, CancellationToken token,
        string[] arguments, int expectedExit = 0)
    {
        var result = await RepositoryCommand.RunAsync(repository, token, arguments, null, outputStream: output);
        if (result.ExitCode != expectedExit)
            throw new IOException(result.Error.Trim());
    }

    internal static async Task ExportGitFilePatchAsync(VcsRepository repository, VcsChange[] files, Stream output,
        CancellationToken token)
    {
        await GitRepositoryState.RequireRootAsync(repository, token);
        string[] flags = ["--binary", "--no-ext-diff", "--no-textconv", "--no-color", "--src-prefix=a/", "--dst-prefix=b/"];
        var tracked = VcsGitFiles.GitFilePaths(files.Where(file => file.Area == ChangeArea.Working));
        if (tracked.Length > 0)
            await StreamPatchAsync(repository, output, token, ["diff", .. flags, "--", .. tracked]);
        var staged = VcsGitFiles.GitFilePaths(files.Where(file => file.Area == ChangeArea.Staged));
        if (staged.Length > 0)
            await StreamPatchAsync(repository, output, token, ["diff", "--cached", .. flags, "--", .. staged]);
        foreach (var file in files.Where(file => file.Area == ChangeArea.Untracked))
        {
            WorkingFileAccess.RequireLocalWorkingFile(repository, file.Path);
            await StreamPatchAsync(repository, output, token,
                ["diff", "--no-index", .. flags, "--", "/dev/null", file.Path], expectedExit: 1);
        }
        if (output.Length == 0)
            throw new InvalidDataException(UiText.Get("所选文件没有可导出的补丁。"));
    }

    internal static async Task ExportGitHistoryPatchAsync(VcsRepository repository, VcsChange[] files,
        VcsCommit? selected, string? parent, RevisionPair? comparison, Stream output, CancellationToken token)
    {
        await GitRepositoryState.RequireRootAsync(repository, token);
        foreach (var group in files.GroupBy(file => file.SourceCommit).Reverse())
        {
            var commit = group.Key ?? selected;
            var from = group.Key is not null ? group.Key.FirstParent : comparison?.From ?? parent ?? commit?.FirstParent;
            var to = comparison?.To ?? commit?.Id;
            var tracked = VcsGitFiles.GitFilePaths(group.Where(file => file.Area != ChangeArea.Untracked));
            if (tracked.Length > 0)
            {
                string[] endpoints = comparison is { ToWorkingTree: true } ? [from!]
                    : from is null ? ["--root", "-r", "-p", "--no-commit-id", to!] : [from, to!];
                await StreamPatchAsync(repository, output, token, [from is null ? "diff-tree" : "diff", "--binary",
                    "--no-ext-diff", "--no-textconv", "--no-color", "--no-relative", "--src-prefix=a/", "--dst-prefix=b/",
                    "-M", .. endpoints, "--", .. tracked]);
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
        await GitRepositoryState.RequireRootAsync(repository, token);
        var current = await GitRepositoryState.ReadAsync(repository, token);
        if (!current.Stashes.Any(item => item.Value == stash.Value && item.ObjectId == stash.ObjectId))
            throw new InvalidDataException(UiText.Get("所选贮藏已变化，请刷新后重试。"));
        await StreamPatchAsync(repository, output, token,
            ["stash", "show", "--include-untracked", "--patch", "--binary", "--no-color", "--no-ext-diff", "--no-textconv", stash.ObjectId!]);
        if (output.Length == 0)
            throw new InvalidDataException(UiText.Get("所选文件没有可导出的补丁。"));
    }

    internal static async Task ExportGitCommitPatchAsync(VcsRepository repository, VcsCommit commit, string? parent,
        Stream output, CancellationToken token)
    {
        string[] flags = ["--binary", "--no-ext-diff", "--no-textconv", "--no-color", "--no-relative", "--src-prefix=a/", "--dst-prefix=b/", "-M"];
        parent ??= commit.FirstParent;
        await StreamPatchAsync(repository, output, token, parent is null
            ? ["diff-tree", "--root", "-r", "-p", "--no-commit-id", .. flags, commit.Id, "--"]
            : ["diff", .. flags, parent, commit.Id, "--"]);
        if (output.Length == 0)
            throw new InvalidDataException(UiText.Get("此提交没有可导出的文件变更。"));
    }

    internal static async Task ExportSvnRevisionPatchAsync(VcsRepository repository, VcsCommit commit,
        Stream output, CancellationToken token)
    {
        await StreamPatchAsync(repository, output, token, ["diff", "--internal-diff", "-c", commit.Id, "--", "."]);
        if (output.Length == 0)
            throw new InvalidDataException(UiText.Get("此提交没有可导出的文件变更。"));
    }

    internal static async Task ExportSvnHistoryPatchAsync(VcsRepository repository, VcsChange file, VcsCommit? commit,
        RevisionPair? pair, Stream output, CancellationToken token)
    {
        string[] targets;
        if (pair is not null)
        {
            var target = VcsHistoryFiles.SvnChild(pair.SvnToUrl!, file.Path);
            var baseline = pair.EmptyBase ? target : VcsHistoryFiles.SvnChild(pair.SvnFromUrl!, file.Path);
            targets = [$"--old={baseline}@{pair.From}", $"--new={target}@{pair.To}"];
        }
        else if (commit is not null)
        {
            var (target, peg, _) = await VcsHistoryFiles.SvnHistoryTargetAsync(repository, file, commit, token);
            targets = ["-c", commit.Id, "--", $"{target}@{peg}"];
        }
        else throw new InvalidDataException(UiText.Get("无效的 SVN 修订号。"));
        await StreamPatchAsync(repository, output, token,
            ["diff", "--internal-diff", DiffOptions.Default.SvnExtensions, "--depth", "empty", .. targets]);
    }

    internal static async Task ExportSvnWorkingPatchAsync(VcsRepository repository, VcsChange[] files, Stream output,
        CancellationToken token)
    {
        // SVN diff parses @ in positional targets differently from --old / --new.
        var ordinary = files.Where(file => !file.Path.Contains('@')).Select(file => file.Path).ToArray();
        if (ordinary.Length > 0)
            await ExportAsync(["--", .. ordinary]);
        foreach (var file in files.Where(file => file.Path.Contains('@')))
            await ExportAsync([$"--old={file.Path}@BASE", $"--new={file.Path}@"]);

        Task ExportAsync(string[] args) => StreamPatchAsync(repository, output, token,
            ["diff", "--internal-diff", "--depth", "empty", .. args]);

        if (output.Length == 0)
            throw new InvalidDataException(UiText.Get("所选文件没有可导出的补丁。"));
    }
}
