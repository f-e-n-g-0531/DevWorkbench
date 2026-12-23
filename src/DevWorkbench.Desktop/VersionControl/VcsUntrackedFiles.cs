using System.IO;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal static class VcsUntrackedFiles
{
    internal static async Task DeleteUntrackedFilesAsync(VcsRepository repository, VcsChange[] files, CancellationToken token)
    {
        if (repository.Kind == RepositoryKind.Git)
            await GitRepositoryState.RequireRootAsync(repository, token);
        var changes = (await VcsReader.WorkingAsync(repository, token)).Changes.ToHashSet();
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
            var path = WorkingFileAccess.RequireLocalWorkingFile(repository, item.Path, item.Directory);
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
            var path = WorkingFileAccess.RequireLocalWorkingFile(repository, item.Path, item.Directory);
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
            var path = WorkingFileAccess.RequireLocalWorkingFile(repository, folder, directory: true);
            if (!Directory.EnumerateFileSystemEntries(path).Any())
                Directory.Delete(path);
        }
    }
}
