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
            GitBranches.GitBranchDeletionChoices(await GitRepositoryState.ReadAsync(repository, token), null);
        Task<string> Delete(GitBranchDeletion choice, bool force = false, bool upstream = false) =>
            GitBranches.DeleteLocalGitBranchAsync(repository, choice, upstream, force, token);

        await Git("init", "-q", "-b", "main");
        await Git("config", "user.name", "Branch Test");
        await Git("config", "user.email", "test@example.invalid");
        await Git("config", "commit.gpgsign", "false");
        await Git("commit", "-qm", "base", "--allow-empty");
        await Git("branch", "merged");
        var merged = (await Choices()).Single();
        Check(merged.Label == "merged" && await GitBranches.UnmergedCommitCountAsync(repository, merged, token) == 0,
            "Expected only the merged branch, excluding the current branch.");
        await Delete(merged);
        Check((await Choices()).Length == 0, "Normal deletion failed for a merged branch.");

        await Git("switch", "-qc", "feat/local");
        await Git("commit", "-qm", "unique", "--allow-empty");
        await Git("switch", "-q", "main");
        var local = (await Choices()).Single();
        Check(local.ComparisonRef?.Label == "main" && await GitBranches.UnmergedCommitCountAsync(repository, local, token) == 1,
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
            await GitBranches.UnmergedCommitCountAsync(repository, tracked, token) == 1, "Expected comparison against upstream.");
        await Refuse<IOException>(() => Delete(tracked, upstream: true));
        await Delete(tracked, force: true);
        Check((await Git("ls-remote", "--heads", "origin", "published")).Length > 0, "Local deletion removed the upstream.");
        await Git("branch", "--track", "again", "origin/published");
        await Delete((await Choices()).Single(), upstream: true);
        Check((await Git("ls-remote", "--heads", "origin", "published")).Length == 0, "Explicit upstream deletion failed.");
        Console.WriteLine("PASS: branch merge status, safe and forced deletion, worktree, changed tip and upstream protection");

        var changelog = Path.Combine(path, "CHANGELOG.md");
        await File.WriteAllTextAsync(changelog, "main version\n", token);
        await Git("add", "CHANGELOG.md");
        await Git("commit", "-qm", "start changelog");
        await Git("switch", "-qc", "feature");
        await File.WriteAllTextAsync(changelog, "feature version\n", token);
        await Git("commit", "-qam", "update changelog");
        await File.WriteAllTextAsync(changelog, "local edit\n", token);
        var state = await GitRepositoryState.ReadAsync(repository, token);
        try
        {
            await VcsGitActions.ExecuteAsync(repository, GitAction.SwitchBranch, state,
                new GitChoice("refs/heads/main", "main"), "", null, false, token);
            throw new InvalidOperationException("Checkout unexpectedly overwrote a local change.");
        }
        catch (IOException error)
        {
            Check(error.Message.Contains("CHANGELOG.md", StringComparison.Ordinal),
                "Checkout failure did not identify the conflicting file.");
            if (error.Message.Contains("would be overwritten by checkout", StringComparison.Ordinal))
                Check(error.Message.Contains("提交或贮藏", StringComparison.Ordinal), "Missing checkout recovery guidance.");
        }
        Check((await Git("branch", "--show-current")).TrimEnd() == "feature" &&
            await File.ReadAllTextAsync(changelog, token) == "local edit\n", "Failed checkout changed the branch or local edit.");
        Console.WriteLine("PASS: blocked branch switch reports the conflicting file and preserves local changes");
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
