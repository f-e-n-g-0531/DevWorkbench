using System.IO;

namespace DevWorkbench.Desktop;

internal static class WorkingFileAccess
{
    internal static string RequireLocalWorkingFile(VcsRepository repository, string name, bool directory = false)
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

    internal static FileStream OpenWorkingPreview(VcsRepository repository, string name) =>
        OpenPreviewFile(repository.Path, name);

    internal static FileStream OpenPreviewFile(string directory, string name)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var path = Path.GetFullPath(name, root);
        var relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relative) || relative is "." or ".."
            || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            throw new InvalidDataException(UiText.Get("路径不在当前工作目录内。"));
        for (var candidate = path; !candidate.Equals(root, StringComparison.OrdinalIgnoreCase); candidate = Path.GetDirectoryName(candidate)!)
            if (File.GetAttributes(candidate).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException(UiText.Get("此路径包含链接，无法预览正文。"));
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 8192, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }
}
