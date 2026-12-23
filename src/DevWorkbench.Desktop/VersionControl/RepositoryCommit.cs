using System.IO;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal static class RepositoryCommit
{
    internal static bool CanCommitSvnFile(VcsChange file) => file.Area == ChangeArea.Working
        && file.Status is "A" or "D" or "M" or "R";

    internal static async Task StageAsync(VcsRepository repository, VcsChange[] files, bool unstage, CancellationToken token)
    {
        if (files.Length == 0)
            return;

        if (repository.Kind == RepositoryKind.Svn)
        {
            var targets = files.Select(file => $"{file.Path}@").ToArray();
            await RunSvnTargetsAsync(repository, ["add", "--parents", "--depth", "empty"], targets, token);
            return;
        }

        await GitRepositoryState.RequireRootAsync(repository, token);
        var changes = (await VcsReader.WorkingAsync(repository, token)).Changes.ToHashSet();
        if (files.Any(file => !changes.Contains(file)))
            throw new InvalidDataException(UiText.Get("所选文件的变更已变化，请刷新后重试。"));
        if (!unstage)
        {
            await VcsGitFiles.RunGitSelectionAsync(repository, files, ["add", "-A"], token);
            return;
        }

        var head = await RepositoryCommand.RunAsync(repository, token, "rev-parse", "--verify", "--quiet", "HEAD");
        if (head.ExitCode is not (0 or 1))
            throw new IOException(head.Error.Trim());
        string[] command = head.ExitCode == 0 ? ["restore", "--staged"]
            : ["rm", "--cached", "--force", "--ignore-unmatch"];
        await VcsGitFiles.RunGitSelectionAsync(repository, files, command, token);
    }

    private static async Task<string> RunSvnTargetsAsync(VcsRepository repository, string[] command, string[] paths,
        CancellationToken token)
    {
        if (paths.Sum(path => (long)path.Length + 3) < 24000)
            return await RepositoryCommand.CheckedAsync(repository, token, [.. command, "--", .. paths]);

        var list = Path.GetTempFileName();
        try
        {
            await File.WriteAllLinesAsync(list, paths, RepositoryCommand.StrictNativeEncoding, token);
            return await RepositoryCommand.CheckedAsync(repository, token, [.. command, "--targets", list]);
        }
        catch (System.Text.EncoderFallbackException error)
        {
            throw new InvalidDataException(UiText.Get("当前系统编码无法表示所选路径。"), error);
        }
        finally { RepositoryCommand.DeleteTemporaryFile(list); }
    }

    internal static async Task<string> CommitAsync(VcsRepository repository, GitIndexState? expectedIndex,
        VcsChange[] selected, string message, CancellationToken token, bool amend = false, bool sign = false)
    {
        if (string.IsNullOrWhiteSpace(message))
            throw new InvalidDataException(UiText.Get("请输入提交说明。"));

        var git = repository.Kind == RepositoryKind.Git;
        if (git)
            await GitRepositoryState.RequireRootAsync(repository, token);
        var current = await VcsReader.WorkingAsync(repository, token);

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
            string[] command = ["commit", .. options, "--file", messageFile];
            var output = git
                ? await RepositoryCommand.CheckedAsync(repository, token, [.. command, "--"])
                : await RunSvnTargetsAsync(repository, command, targets, token);
            if (!git && string.IsNullOrWhiteSpace(output))
                throw new InvalidDataException(UiText.Get("SVN 未返回提交结果，请检查仓库状态。"));
            return output.Trim();
        }
        finally
        {
            RepositoryCommand.DeleteTemporaryFile(messageFile);
        }
    }

    internal static async Task<string> GitCommitMessageAsync(VcsRepository repository, string id, CancellationToken token) =>
        (await RepositoryCommand.CheckedAsync(repository, token, "log", "-1", "--format=%B", id, "--")).TrimEnd('\r', '\n');
}
