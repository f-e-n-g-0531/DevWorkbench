using System.ComponentModel;
using System.IO;

namespace DevWorkbench.Desktop;

internal static partial class VcsReader
{
    private static async Task<string> CheckoutWithStashAsync(VcsRepository repository, GitRepositoryState original,
        string[] arguments, string destination, string? target, CancellationToken token)
    {
        var changes = await RepositoryCommand.CheckedAsync(repository, token,
            "status", "--porcelain=v1", "--untracked-files=no", "--ignore-submodules=all");
        if (changes.Length == 0)
            return await RepositoryCommand.CheckedAsync(repository, token, arguments);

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
            await RepositoryCommand.CheckedAsync(repository, restore, "stash", "drop", "--", latest.Value);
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
            ParseReflog(await RepositoryCommand.CheckedAsync(repository, ct, "stash", "list", "-1",
                "--format=%gd%x00%H%x00%gs")).FirstOrDefault();

        static bool IsCheckoutError(Exception error) =>
            error is IOException or UnauthorizedAccessException or Win32Exception or OperationCanceledException or InvalidDataException;
    }
}
