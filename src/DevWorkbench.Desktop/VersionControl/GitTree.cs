namespace DevWorkbench.Desktop;

internal sealed record GitTreeFile(string Path, string ObjectId, bool IsSubmodule);

internal static class GitTree
{
    internal static async Task<GitTreeFile[]> GitTreeAsync(VcsRepository repository, string commit, CancellationToken token)
    {
        var text = await RepositoryCommand.CheckedAsync(repository, token, "ls-tree", "-r", "-z", commit);
        return text.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(entry =>
        {
            var fields = entry.Split('\t', 2);
            var header = fields[0].Split(' ');
            return new GitTreeFile(fields[1], header[2], header[1] != "blob");
        }).ToArray();
    }

    internal static async Task<string> GitFileInspectionAsync(VcsRepository repository, string commit,
        GitTreeFile file, int mode, CancellationToken token)
    {
        if (file.IsSubmodule)
            return UiText.Format("子模块提交 {0}", file.ObjectId);
        if (mode == 1)
            return await RepositoryCommand.CheckedAsync(repository, token, "blame", "--date=short", commit, "--", file.Path);
        if (mode == 2)
            return await RepositoryCommand.CheckedAsync(repository, token, "log", "--max-count=100", "--format=%h  %as  %an  %s",
                "--follow", "--no-notes", commit, "--", file.Path);

        var text = await RepositoryCommand.CheckedAsync(repository, token, "cat-file", "blob", file.ObjectId);
        return text.Contains('\0') || text.Contains('\uFFFD') ? UiText.Get("文件无法以 UTF-8 文本预览。") : text;
    }
}
