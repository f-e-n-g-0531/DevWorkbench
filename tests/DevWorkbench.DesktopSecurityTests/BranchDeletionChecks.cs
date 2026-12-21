using System.IO;
using DevWorkbench.Core;
using DevWorkbench.Desktop;

internal static class BranchDeletionChecks
{
    internal static async Task TestAsync(string path)
    {
        Directory.CreateDirectory(path);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var repository = new VcsRepository(path, RepositoryKind.Git);
        Task<string> Git(params string[] args) => RepositoryCommand.CheckedAsync(repository, token, args);
        async Task<GitBranchDeletion[]> Choices() =>
            VcsReader.GitBranchDeletionChoices(await VcsReader.GitRepositoryAsync(repository, token), null);
        Task<string> Delete(GitBranchDeletion choice, bool force = false, bool upstream = false) =>
            VcsReader.DeleteLocalGitBranchAsync(repository, choice, upstream, force, token);

        await Git("init", "-q", "-b", "main");
        await Git("config", "user.name", "Branch Test");
        await Git("config", "user.email", "test@example.invalid");
        await Git("config", "commit.gpgsign", "false");
        await Git("commit", "-qm", "base", "--allow-empty");
        await Git("branch", "merged");
        var merged = (await Choices()).Single();
        Check(merged.Label == "merged" && await VcsReader.UnmergedCommitCountAsync(repository, merged, token) == 0,
            "Expected only the merged branch, excluding the current branch.");
        await Delete(merged);
        Check((await Choices()).Length == 0, "Normal deletion failed for a merged branch.");

        await Git("switch", "-qc", "feat/local");
        await Git("commit", "-qm", "unique", "--allow-empty");
        await Git("switch", "-q", "main");
        var local = (await Choices()).Single();
        Check(local.ComparisonRef?.Label == "main" && await VcsReader.UnmergedCommitCountAsync(repository, local, token) == 1,
            "Missing unmerged commit warning against HEAD.");
        await Refuse<IOException>(() => Delete(local));
        Check((await Choices()).Single() == local, "Normal deletion changed an unmerged branch.");
        await Git("worktree", "add", "-q", path + "-linked", "feat/local");
        await Refuse<InvalidDataException>(() => Delete(local, force: true));
        await Git("worktree", "remove", path + "-linked");
        await Git("branch", "-f", "feat/local", "main");
        await Refuse<InvalidDataException>(() => Delete(local, force: true));
        await Git("branch", "-f", "feat/local", local.Branch.Target!);
        await Delete(local, force: true);
        Check((await Choices()).Length == 0, "Force deletion failed for an unmerged branch.");

        var remote = path + "-remote";
        await Git("init", "-q", "--bare", remote);
        await Git("remote", "add", "origin", remote);
        await Git("push", "-q", "origin", "main:published");
        await Git("switch", "-qc", "tracked", "--track", "origin/published");
        await Git("commit", "-qm", "unpushed", "--allow-empty");
        await Git("switch", "-q", "main");
        await Git("merge", "--ff-only", "tracked");
        var tracked = (await Choices()).Single();
        Check(tracked.ComparisonRef?.Label == "origin/published" &&
            await VcsReader.UnmergedCommitCountAsync(repository, tracked, token) == 1, "Expected comparison against upstream.");
        await Refuse<IOException>(() => Delete(tracked, upstream: true));
        await Delete(tracked, force: true);
        Check((await Git("ls-remote", "--heads", "origin", "published")).Length > 0, "Local deletion removed the upstream.");
        await Git("branch", "--track", "again", "origin/published");
        await Delete((await Choices()).Single(), upstream: true);
        Check((await Git("ls-remote", "--heads", "origin", "published")).Length == 0, "Explicit upstream deletion failed.");
        Console.WriteLine("PASS: branch merge status, safe and forced deletion, worktree, changed tip and upstream protection");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static async Task Refuse<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
