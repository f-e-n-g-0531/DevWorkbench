using System.IO;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal static partial class VcsReader
{
    internal static bool CanCommitSvnFile(VcsChange file) => file.Area == ChangeArea.Working
        && file.Status is "A" or "D" or "M" or "R";

    internal static async Task DeleteUntrackedFilesAsync(VcsRepository repository, VcsChange[] files, CancellationToken token)
    {
        if (repository.Kind == RepositoryKind.Git)
            await RequireGitRootAsync(repository, token);
        var current = await WorkingAsync(repository, token);
        var changes = current.Changes.ToHashSet();
        if (files.Length == 0 || files.Any(file => file.Area != ChangeArea.Untracked || file.IsSubmodule
            || file.IsDirectory || !changes.Contains(file)))
            throw new InvalidDataException(UiText.Get("所选文件的变更已变化，请刷新后重试。"));

        // Validate the entire selection before removing the first file.
        var paths = files.Select(file => RequireLocalWorkingFile(repository, file.Path)).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            File.Delete(RequireLocalWorkingFile(repository, path));
        }
    }

    private static string RequireLocalWorkingFile(VcsRepository repository, string name)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository.Path));
        var path = Path.GetFullPath(name, root);
        var relative = Path.GetRelativePath(root, path);
        if (relative is "." or ".." || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            || Path.IsPathRooted(relative) || !File.Exists(path))
            throw new InvalidDataException(UiText.Get("所选文件的变更已变化，请刷新后重试。"));
        for (var entry = path; !entry.Equals(root, StringComparison.OrdinalIgnoreCase); entry = Path.GetDirectoryName(entry)!)
            if (File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException(UiText.Get("此路径包含链接，无法处理文件。"));
        return path;
    }

    internal static Task<string> UpdateSvnAsync(VcsRepository repository, CancellationToken token, string? revision = null) =>
        CheckedAsync(repository, token, "update", "--ignore-externals", "--accept", "postpone", "--quiet",
            "--revision", revision ?? "HEAD", "--", ".");

    internal static Task<string> CheckoutSvnRepositoryAsync(string destination, string source,
        RepositoryAuthentication? authentication, CancellationToken token) =>
        CheckedAsync(new VcsRepository(Path.GetDirectoryName(destination)!, RepositoryKind.Svn), token,
            ["checkout", "--ignore-externals", "--quiet", "--", source, destination], null, authentication);

    internal static async Task TestSvnConnectionAsync(string parentFolder, string source,
        RepositoryAuthentication? authentication, CancellationToken token)
    {
        var kind = await CheckedAsync(new VcsRepository(parentFolder, RepositoryKind.Svn), token,
            ["info", "--show-item", "kind", "--", source], null, authentication);
        if (kind.Trim() != "dir")
            throw new InvalidDataException(UiText.Get("请选择 SVN 仓库中的目录。"));
    }

    internal static async Task StageAsync(VcsRepository repository, VcsChange[] files, bool unstage, CancellationToken token)
    {
        if (files.Length == 0)
            return;

        if (repository.Kind == RepositoryKind.Svn)
        {
            var targets = files.Select(file => $"{file.Path}@").ToArray();
            await CheckedAsync(repository, token, ["add", "--parents", "--depth", "empty", "--", .. targets]);
            return;
        }

        await RequireGitRootAsync(repository, token);
        var paths = files.SelectMany(file => file.OldPath is { } old ? new[] { old, file.Path } : [file.Path])
            .Distinct(StringComparer.Ordinal).ToArray();
        if (!unstage)
        {
            await CheckedAsync(repository, token, ["add", "-A", "--", .. paths]);
            return;
        }

        var head = await RunAsync(repository, token, "rev-parse", "--verify", "--quiet", "HEAD");
        if (head.ExitCode is not (0 or 1))
            throw new IOException(head.Error.Trim());
        string[] command = head.ExitCode == 0 ? ["restore", "--staged"]
            : ["rm", "--cached", "--force", "--ignore-unmatch"];
        await CheckedAsync(repository, token, [.. command, "--", .. paths]);
    }

    internal static async Task<string> CommitAsync(VcsRepository repository, GitIndexState? expectedIndex,
        VcsChange[] selected, string message, CancellationToken token, bool amend = false, bool sign = false)
    {
        if (string.IsNullOrWhiteSpace(message))
            throw new InvalidDataException(UiText.Get("请输入提交说明。"));

        var git = repository.Kind == RepositoryKind.Git;
        if (git)
            await RequireGitRootAsync(repository, token);
        var current = await WorkingAsync(repository, token);

        string[] options;
        string[] targets = [];
        if (git)
        {
            if (expectedIndex is null || current.Index != expectedIndex)
                throw new InvalidDataException(UiText.Get("分支或暂存区已变化，请检查刷新后的变更再提交。"));
            if (current.Changes.Any(file => file.Area == ChangeArea.Conflict))
                throw new InvalidDataException(UiText.Get("仓库中还有未解决的合并冲突。"));
            if (amend && current.Index.Head == "(initial)")
                throw new InvalidDataException(UiText.Get("当前分支暂无可修订的提交。"));
            if (!amend && string.IsNullOrEmpty(current.Index.Entries))
                throw new InvalidDataException(UiText.Get("暂存区没有可提交的变更。"));
            options = amend ? ["--amend", "--cleanup=verbatim"] : ["--cleanup=verbatim"];
            if (sign)
                options = [.. options, "--gpg-sign"];
        }
        else
        {
            if (selected.Length == 0 || selected.Any(file => !CanCommitSvnFile(file) || !current.Changes.Contains(file)))
                throw new InvalidDataException(UiText.Get("选中的 SVN 变更已变化，请重新检查文件列表。"));
            targets = selected.Select(file => $"{file.Path}@").ToArray();
            options = ["--depth", "empty", "--encoding", "UTF-8"];
        }

        var messageFile = Path.Combine(Path.GetTempPath(), $"DevWorkbench-commit-{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(messageFile, message.ReplaceLineEndings("\n"), token);
            var output = await CheckedAsync(repository, token, ["commit", .. options, "--file", messageFile, "--", .. targets]);
            return output.Trim();
        }
        finally
        {
            DeleteTemporaryFile(messageFile);
        }
    }

    internal static async Task<string> GitCommitMessageAsync(VcsRepository repository, string id, CancellationToken token) =>
        (await CheckedAsync(repository, token, "log", "-1", "--format=%B", id, "--")).TrimEnd('\r', '\n');

    private static void DeleteTemporaryFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The command outcome is independent of temporary file cleanup.
        }
    }

    private static async Task RequireGitRootAsync(VcsRepository repository, CancellationToken token)
    {
        var root = await CheckedAsync(repository, token, "rev-parse", "--show-toplevel");
        if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root.TrimEnd('\r', '\n'))),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository.Path)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(UiText.Get("当前目录已不再是选中的 Git 仓库。"));
    }
}
