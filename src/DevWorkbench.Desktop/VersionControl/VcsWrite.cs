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
        var changes = (await WorkingAsync(repository, token)).Changes.ToHashSet();
        var git = repository.Kind == RepositoryKind.Git;
        if (files.Length == 0 || files.Any(file => file.Area != ChangeArea.Untracked || file.IsSubmodule
            || (!changes.Contains(file) && !(git && file.IsDirectory && IsUntrackedGitFolder(changes, file.Path)))))
            throw new InvalidDataException(UiText.Get("所选文件的变更已变化，请刷新后重试。"));

        // Git folder rows group individual files. Clean tracked children are absent from status.
        var folders = files.Where(file => file.IsDirectory).Select(file => file.Path).ToArray();
        if (git && folders.Length > 0 && (await RepositoryCommand.CheckedAsync(repository, token,
                ["ls-files", "--cached", "-z", "--", .. folders])).Length != 0)
            throw new InvalidDataException(UiText.Get("文件夹包含已跟踪或已忽略的文件，无法整目录删除。"));

        // Inspect the entire selection before deleting anything. Only remove inspected entries,
        // children first, so newly created children cannot be swept up by a recursive delete.
        var pending = new Stack<(string Path, bool Directory)>(files.OrderByDescending(file => file.Path.Length)
            .Select(file => (file.Path, file.IsDirectory)));
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var plan = new Stack<(string Path, bool Directory)>();
        while (pending.TryPop(out var item))
        {
            token.ThrowIfCancellationRequested();
            var path = RequireLocalWorkingFile(repository, item.Path, item.Directory);
            if (!visited.Add(path)) continue;
            var name = Path.GetFileName(path);
            if (name.Equals(".git", StringComparison.OrdinalIgnoreCase) || name.Equals(".svn", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(UiText.Get("文件夹包含嵌套仓库，无法删除。"));
            plan.Push((path, item.Directory));
            if (item.Directory)
            {
                foreach (var child in new DirectoryInfo(path).EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    pending.Push((child.FullName, child.Attributes.HasFlag(FileAttributes.Directory)));
                }
            }
            else if (git && folders.Length > 0 && !changes.Contains(new VcsChange(
                Path.GetRelativePath(repository.Path, path).Replace('\\', '/'), "?", ChangeArea.Untracked)))
                throw new InvalidDataException(UiText.Get("文件夹包含已跟踪或已忽略的文件，无法整目录删除。"));
        }
        foreach (var item in plan)
        {
            token.ThrowIfCancellationRequested();
            var path = RequireLocalWorkingFile(repository, item.Path, item.Directory);
            if (item.Directory)
                Directory.Delete(path);
            else
                File.Delete(path);
        }
    }

    internal static bool IsUntrackedGitFolder(IEnumerable<VcsChange> changes, string folder)
    {
        var prefix = folder.TrimEnd('/') + "/";
        var found = false;
        foreach (var file in changes.Where(file => file.Path.StartsWith(prefix, StringComparison.Ordinal)))
        {
            if (file.Area != ChangeArea.Untracked || file.IsSubmodule || file.IsDirectory) return false;
            found = true;
        }
        return found;
    }

    internal static bool IsWithinGitFolder(string path, string folder) =>
        path.Length > folder.Length && path[folder.Length] == '/'
        && path.StartsWith(folder, StringComparison.Ordinal);

    internal static async Task DeleteUntrackedGitFolderFilesAsync(VcsRepository repository, string[] folders,
        VcsChange[] files, CancellationToken token)
    {
        if (repository.Kind != RepositoryKind.Git || files.Length == 0 || files.Any(file => file.IsDirectory
            || !folders.Any(folder => IsWithinGitFolder(file.Path, folder))))
            throw new InvalidDataException(UiText.Get("所选文件的变更已变化，请刷新后重试。"));

        var affectedFolders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var slash = file.Path.LastIndexOf('/');
            while (slash > 0)
            {
                var parent = file.Path[..slash];
                if (!folders.Any(folder => parent == folder || IsWithinGitFolder(parent, folder)))
                    break;
                affectedFolders.Add(parent);
                slash = file.Path.LastIndexOf('/', slash - 1);
            }
        }

        await DeleteUntrackedFilesAsync(repository, files, token);
        foreach (var folder in affectedFolders.OrderByDescending(path => path.Length))
        {
            token.ThrowIfCancellationRequested();
            var path = RequireLocalWorkingFile(repository, folder, directory: true);
            if (!Directory.EnumerateFileSystemEntries(path).Any())
                Directory.Delete(path);
        }
    }

    private static string RequireLocalWorkingFile(VcsRepository repository, string name, bool directory = false)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository.Path));
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(name, root));
        var relative = Path.GetRelativePath(root, path);
        if (relative is "." or ".." || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            || Path.IsPathRooted(relative) || !(directory ? Directory.Exists(path) : File.Exists(path)))
            throw new InvalidDataException(UiText.Get("所选文件的变更已变化，请刷新后重试。"));
        for (var entry = path; !entry.Equals(root, StringComparison.OrdinalIgnoreCase); entry = Path.GetDirectoryName(entry)!)
            if (File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException(UiText.Get("此路径包含链接，无法处理文件。"));
        return path;
    }

    internal static async Task<string> UpdateSvnAsync(VcsRepository repository, CancellationToken token, string? revision = null)
    {
        await RepositoryCommand.CheckedAsync(repository, token, "update", "--ignore-externals", "--accept", "postpone", "--quiet",
            "--revision", revision ?? "HEAD", "--", ".");
        return await CheckSvnResultAsync(repository, "", token);
    }

    internal static Task<string> CheckoutSvnRepositoryAsync(string destination, string source,
        RepositoryAuthentication? authentication, CancellationToken token) =>
        RepositoryCommand.CheckedAsync(new VcsRepository(Path.GetDirectoryName(destination)!, RepositoryKind.Svn), token,
            ["checkout", "--ignore-externals", "--quiet", "--", source, destination], null, authentication);

    internal static async Task TestSvnConnectionAsync(string parentFolder, string source,
        RepositoryAuthentication? authentication, CancellationToken token)
    {
        var kind = await RepositoryCommand.CheckedAsync(new VcsRepository(parentFolder, RepositoryKind.Svn), token,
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
            await RepositoryCommand.CheckedAsync(repository, token, ["add", "--parents", "--depth", "empty", "--", .. targets]);
            return;
        }

        await RequireGitRootAsync(repository, token);
        var paths = files.SelectMany(file => file.OldPath is { } old ? new[] { old, file.Path } : [file.Path])
            .Distinct(StringComparer.Ordinal).ToArray();
        if (!unstage)
        {
            await RepositoryCommand.CheckedAsync(repository, token, ["add", "-A", "--", .. paths]);
            return;
        }

        var head = await RepositoryCommand.RunAsync(repository, token, "rev-parse", "--verify", "--quiet", "HEAD");
        if (head.ExitCode is not (0 or 1))
            throw new IOException(head.Error.Trim());
        string[] command = head.ExitCode == 0 ? ["restore", "--staged"]
            : ["rm", "--cached", "--force", "--ignore-unmatch"];
        await RepositoryCommand.CheckedAsync(repository, token, [.. command, "--", .. paths]);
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
            var output = await RepositoryCommand.CheckedAsync(repository, token, ["commit", .. options, "--file", messageFile, "--", .. targets]);
            return output.Trim();
        }
        finally
        {
            DeleteTemporaryFile(messageFile);
        }
    }

    internal static async Task<string> GitCommitMessageAsync(VcsRepository repository, string id, CancellationToken token) =>
        (await RepositoryCommand.CheckedAsync(repository, token, "log", "-1", "--format=%B", id, "--")).TrimEnd('\r', '\n');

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
        var root = await RepositoryCommand.CheckedAsync(repository, token, "rev-parse", "--show-toplevel");
        if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root.TrimEnd('\r', '\n'))),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository.Path)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(UiText.Get("当前目录已不再是选中的 Git 仓库。"));
    }
}
