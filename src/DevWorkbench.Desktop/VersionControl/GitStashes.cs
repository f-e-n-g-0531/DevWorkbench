using System.ComponentModel;
using System.IO;

namespace DevWorkbench.Desktop;

internal static class GitStashes
{
    internal static async Task<FileStream> LockStashesAsync(VcsRepository repository, CancellationToken token)
    {
        var common = await RepositoryCommand.CheckedAsync(repository, token, "rev-parse", "--path-format=absolute", "--git-common-dir");
        return new FileStream(Path.Combine(common.TrimEnd(), "devworkbench-stash.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    internal static async Task<string> ExecuteAsync(VcsRepository repository, GitAction action, GitChoice? choice,
        string message, bool option, CancellationToken token)
    {
        if (action == GitAction.SaveStash)
            return await PushStashAsync(repository, ["stash", "push", .. option ? new[] { "--include-untracked" } : [],
                .. message.Length > 0 ? new[] { "--message", message } : []], token);

        if (choice?.ObjectId is null)
            throw new InvalidDataException(UiText.Get("所选贮藏已变化，请刷新后重试。"));
        if (action == GitAction.DropStash)
            return await DropVerifiedStashAsync(repository, choice, token);
        if (action == GitAction.RenameStash)
            return await RenameGitStashAsync(repository, choice, message, token);
        if (action is not (GitAction.ApplyStash or GitAction.PopStash))
            throw new InvalidDataException(UiText.Get("当前仓库状态不支持此操作。"));

        var output = await RepositoryCommand.CheckedAsync(repository, token,
            ["stash", "apply", .. option ? new[] { "--index" } : [], "--", choice.ObjectId]);
        if (action == GitAction.ApplyStash)
            return output;
        var stashes = await ReadGitStashesAsync(repository, token);
        if (!stashes.Any(item => item.Value == choice.Value && item.ObjectId == choice.ObjectId))
            throw new IOException(UiText.Get("贮藏已应用，但列表发生变化，未删除条目。"));
        return await DropVerifiedStashAsync(repository, choice, token);
    }

    private static async Task<string> DropVerifiedStashAsync(VcsRepository repository, GitChoice choice, CancellationToken token)
    {
        var before = await ReadGitStashesAsync(repository, token);
        var index = Array.IndexOf(before, choice);
        if (index < 0 || choice.ObjectId is null)
            throw new InvalidDataException(UiText.Get("所选贮藏已变化，请刷新后重试。"));

        // Other Git clients do not honor our worktree lock. Preserve every entry that could
        // move under the selected index and verify both sides of the destructive command.
        var prefix = $"refs/devworkbench/stash-recovery/{Guid.NewGuid():N}";
        var backups = before.Select(entry => entry.ObjectId!).Distinct(StringComparer.Ordinal)
            .Select((id, i) => $"{prefix}/{i} {id}").ToArray();
        async Task UpdateBackupsAsync(string operation)
        {
            var input = string.Join("\n", backups.Select(reference => $"{operation} {reference}"));
            var result = await RepositoryCommand.RunAsync(repository, token, ["update-ref", "--stdin"], null, gitInput: input);
            if (result.ExitCode != 0) throw new IOException(result.Error.Trim());
        }

        await UpdateBackupsAsync("create");
        var verified = false;
        try
        {
            if (!before.SequenceEqual(await ReadGitStashesAsync(repository, token)))
                throw new InvalidDataException(UiText.Get("贮藏列表已变化。"));
            var output = await RepositoryCommand.CheckedAsync(repository, token, "stash", "drop", "--", choice.Value);
            var after = await ReadGitStashesAsync(repository, token);
            var expected = before.Where((_, i) => i != index).Select(item => (item.ObjectId, StashSubject(item)));
            if (!after.Select(item => (item.ObjectId, StashSubject(item))).SequenceEqual(expected))
                throw new IOException(UiText.Get("贮藏列表已变化。"));
            verified = true;
            return output;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException)
        {
            throw new IOException($"{error.Message}\n{prefix}", error);
        }
        finally
        {
            if (verified)
            {
                try { await UpdateBackupsAsync("delete"); }
                catch (Exception error) when (error is IOException or OperationCanceledException or Win32Exception)
                {
                    System.Diagnostics.Trace.TraceWarning("Stash recovery refs retained at {0}: {1}", prefix, error.Message);
                }
            }
        }
    }

    private static async Task<string> RenameGitStashAsync(VcsRepository repository, GitChoice choice,
        string message, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(message))
            throw new InvalidDataException(UiText.Get("请输入新的贮藏说明。"));

        var before = await ReadGitStashesAsync(repository, token);
        var index = Array.FindIndex(before, item => item.Value == choice.Value && item.ObjectId == choice.ObjectId);
        if (index < 0)
            throw new InvalidDataException(UiText.Get("所选贮藏已变化，请刷新后重试。"));

        await RepositoryCommand.CheckedAsync(repository, token, "stash", "store", "--message", message, "--", choice.ObjectId!);
        var stored = await ReadGitStashesAsync(repository, token);
        var insertedAtFront = stored.Length == before.Length + 1
            && stored[0].ObjectId == choice.ObjectId
            && before.Select((stash, position) => StashMatches(stored[position + 1], stash)).All(matches => matches);
        if (!insertedAtFront)
            throw new IOException(UiText.Get("新贮藏已创建，但贮藏列表同时发生变化；原贮藏已保留，请刷新后检查重复项。"));

        try
        {
            await DropVerifiedStashAsync(repository, stored[index + 1], token);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or OperationCanceledException)
        {
            var reason = error is OperationCanceledException ? UiText.Get("操作超时。") : error.Message;
            throw new IOException(UiText.Get("新贮藏已创建，但旧条目未能移除；原内容仍保留，请刷新后检查重复项。") + reason, error);
        }

        var after = await ReadGitStashesAsync(repository, token);
        var expectedAfter = stored.Where((_, position) => position != index + 1).ToArray();
        if (after.Length != expectedAfter.Length
            || !after.Zip(expectedAfter).All(pair => StashMatches(pair.First, pair.Second)))
            throw new IOException(UiText.Get("贮藏已重命名，但列表随后发生变化；请刷新检查贮藏列表。"));

        return UiText.Format("已重命名贮藏 · {0}", message);

        static bool StashMatches(GitChoice left, GitChoice right) =>
            left.ObjectId == right.ObjectId && StashSubject(left) == StashSubject(right);
    }

    private static async Task<GitChoice[]> ReadGitStashesAsync(VcsRepository repository, CancellationToken token) =>
        GitRepositoryState.ParseReflog(await RepositoryCommand.CheckedAsync(repository, token, "stash", "list", "--format=%gd%x00%H%x00%gs"));

    private static string StashSubject(GitChoice stash)
    {
        var first = stash.Label.IndexOf(" · ", StringComparison.Ordinal);
        var second = first < 0 ? -1 : stash.Label.IndexOf(" · ", first + 3, StringComparison.Ordinal);
        return second < 0 ? stash.Label : stash.Label[(second + 3)..];
    }

    private static async Task<string> PushStashAsync(VcsRepository repository, string[] arguments, CancellationToken token)
    {
        var output = await RepositoryCommand.CheckedAsync(repository, token, arguments,
            new Dictionary<string, string> { ["LC_ALL"] = "C" });
        return output.Trim() == "No local changes to save" ? UiText.Get("没有可贮藏的本地变更。") : output.TrimEnd();
    }

    internal static async Task<string> StashGitFilesAsync(VcsRepository repository, VcsChange[] files, string message, CancellationToken token)
    {
        await GitRepositoryState.RequireRootAsync(repository, token);
        using var stashLock = await LockStashesAsync(repository, token);
        string[] untracked = files.Any(file => file.Area == ChangeArea.Untracked) ? ["--include-untracked"] : [];
        // Git stash generates its own pathspecs when cleaning untracked files.
        var paths = VcsGitFiles.GitFilePaths(files).Select(path => $":(top,literal){path}");
        return await PushStashAsync(repository, ["stash", "push", .. untracked, "--message", message, "--", .. paths], token);
    }

    internal static async Task<string> CheckoutWithStashAsync(VcsRepository repository, GitRepositoryState original,
        string[] arguments, string destination, string? target, CancellationToken token)
    {
        var changes = await RepositoryCommand.CheckedAsync(repository, token,
            "status", "--porcelain=v1", "--untracked-files=no", "--ignore-submodules=all");
        if (changes.Length == 0)
            return await RepositoryCommand.CheckedAsync(repository, token, arguments);

        using var stashLock = await LockStashesAsync(repository, token);
        // Stash indices are shared by all worktrees. Identify our entry by its unique subject, then apply by object ID.
        var marker = $"DevWorkbench checkout {Guid.NewGuid():N}";
        string id;
        try
        {
            await RepositoryCommand.CheckedAsync(repository, token, "stash", "push", "--message", marker);
            var entry = await LatestStashAsync(token);
            if (entry?.ObjectId is null || !entry.Label.EndsWith(marker, StringComparison.Ordinal))
                throw new IOException(UiText.Get("无法确认临时贮藏，已停止切换。"));
            id = entry.ObjectId;
        }
        catch (Exception error) when (IsCheckoutError(error))
        {
            throw new IOException(UiText.Format("未执行切换。请检查工作区和贮藏列表中的「{0}」。", marker)
                + "\n" + error.Message, error);
        }

        Exception? failure = null;
        var output = "";
        try
        {
            output = await RepositoryCommand.CheckedAsync(repository, token, arguments);
        }
        catch (Exception error) when (IsCheckoutError(error))
        {
            failure = error;
        }

        // Even when checkout timed out, allow recovery on the original branch with a separate, bounded token.
        using var recovery = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var restore = recovery.Token;
        var applied = false;
        var location = UiText.Get("请检查当前分支。");
        try
        {
            var head = (await RepositoryCommand.CheckedAsync(repository, restore,
                "rev-parse", "HEAD", "--symbolic-full-name", "HEAD")).Split('\n', StringSplitOptions.TrimEntries);
            var branch = failure is null ? destination : original.Branch;
            if (head.Length < 2 || head[0] != (failure is null ? target : original.Head)
                || head[1] != (branch.Length == 0 ? "HEAD" : $"refs/heads/{branch}"))
                throw new IOException(UiText.Get("当前检出位置与预期不符，未自动应用贮藏。"));
            location = UiText.Format("当前检出位置为「{0}」。", branch.Length > 0 ? branch : head[0]);
            var result = await RepositoryCommand.RunAsync(repository, restore, "stash", "apply", "--index", "--", id);
            if (result.ExitCode != 0)
                throw new IOException((result.Error + "\n" + result.Output).Trim());
            applied = true;
            var latest = await LatestStashAsync(restore);
            if (latest?.ObjectId != id || !latest.Label.EndsWith(marker, StringComparison.Ordinal))
                throw new IOException(UiText.Get("贮藏列表已变化。"));
            await DropVerifiedStashAsync(repository, latest, restore);
        }
        catch (Exception error) when (IsCheckoutError(error))
        {
            var message = applied
                ? UiText.Format("本地变更已恢复。请检查临时贮藏「{0}」，无需重复应用。", marker)
                : UiText.Format("本地变更未能完整恢复。请检查工作区冲突和临时贮藏「{0}」。", marker);
            throw new IOException(location + "\n" + message + "\n" + error.Message
                + (failure is null ? "" : "\n" + failure.Message), error);
        }

        if (failure is not null)
            throw new IOException(UiText.Get("切换失败，本地变更已恢复到原检出位置。") + "\n" + failure.Message, failure);
        return output;

        async Task<GitChoice?> LatestStashAsync(CancellationToken ct) =>
            GitRepositoryState.ParseReflog(await RepositoryCommand.CheckedAsync(repository, ct, "stash", "list", "-1",
                "--format=%gd%x00%H%x00%gs")).FirstOrDefault();

        static bool IsCheckoutError(Exception error) =>
            error is IOException or UnauthorizedAccessException or Win32Exception or OperationCanceledException or InvalidDataException;
    }
}
