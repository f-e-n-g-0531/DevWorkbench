using System.IO;
using DevWorkbench.Core;
using DevWorkbench.Desktop;

internal static class CheckoutStashChecks
{
    internal static async Task TestAsync(string path)
    {
        Directory.CreateDirectory(path);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var repo = new VcsRepository(path, RepositoryKind.Git);
        async Task<string> Git(params string[] args) =>
            (await RepositoryCommand.CheckedAsync(repo, token, args)).TrimEnd();
        async Task Checkout(string name, GitAction action = GitAction.SwitchBranch, string input = "")
        {
            var state = await GitRepositoryState.ReadAsync(repo, token);
            var reference = state.References.Single(r => r.Name == name);
            await VcsGitActions.ExecuteAsync(repo, action, state,
                action == GitAction.CheckoutCommit ? null : new GitChoice(name, reference.Label, reference.Target),
                input, reference.Target, true, token);
        }

        await Git("init", "-qb", "main");
        await Git("config", "user.name", "Checkout Test");
        await Git("config", "user.email", "checkout@example.invalid");
        await Git("config", "commit.gpgsign", "false");
        await Git("config", "core.autocrlf", "false");
        var file = Path.Combine(path, "CHANGELOG.md");
        var extra = Path.Combine(path, "extra.txt");
        File.WriteAllText(file, "base\n");
        await Git("add", "CHANGELOG.md");
        await Git("commit", "-qm", "base");
        await Git("branch", "other");
        File.WriteAllText(file, "older stash\n");
        await Git("stash", "push", "-qm", "older");
        var previous = await Git("rev-parse", "refs/stash");
        await Checkout("refs/heads/other");
        Check(await Git("status", "--porcelain") == "" && await Git("rev-parse", "refs/stash") == previous,
            "Clean checkout should not apply an existing stash.");
        File.WriteAllText(extra, "tracked on other\n");
        await Git("add", "extra.txt");
        await Git("commit", "-qm", "extra");
        await Git("switch", "main");
        File.WriteAllText(extra, "untracked\n");
        File.WriteAllText(file, "staged\n");
        await Git("add", "CHANGELOG.md");
        File.AppendAllText(file, "unstaged\n");
        try
        {
            await Checkout("refs/heads/other");
            throw new InvalidOperationException("Checkout overwrote an untracked file.");
        }
        catch (IOException error)
        {
            Check(error.Message.Contains("extra.txt"), "Missing checkout failure details.");
        }
        Check(await Git("branch", "--show-current") == "main" && File.ReadAllText(extra) == "untracked\n",
            "Failed checkout changed the branch or overwrote an untracked file.");
        await VerifyChanges();
        File.Delete(extra);
        await Checkout("refs/heads/other");
        Check(await Git("branch", "--show-current") == "other", "Target branch was not checked out.");
        await VerifyChanges();
        await Checkout("refs/heads/main", GitAction.CheckoutCommit);
        Check(await Git("branch", "--show-current") == "", "Expected detached HEAD.");
        await VerifyChanges();
        await Git("remote", "add", "origin", path);
        await Git("update-ref", "refs/remotes/origin/topic", "main");
        await Checkout("refs/remotes/origin/topic", GitAction.TrackBranch, "topic");
        Check(await Git("branch", "--show-current") == "topic", "Tracking branch was not checked out.");
        await VerifyChanges();

        await Git("commit", "-qam", "different version");
        File.WriteAllText(file, "local edit\n");
        try
        {
            await Checkout("refs/heads/main");
            throw new InvalidOperationException("Conflicting reapply was reported as successful.");
        }
        catch (IOException error)
        {
            Check(error.Message.Contains("main") && error.Message.Contains("DevWorkbench checkout") &&
                error.Message.Contains("CHANGELOG.md"), "Missing current branch, conflicting file or stash identity.");
        }
        Check(await Git("branch", "--show-current") == "main" &&
            await Git("diff", "--name-only", "--diff-filter=U") == "CHANGELOG.md" &&
            await Git("show", "stash@{0}:CHANGELOG.md") == "local edit" &&
            await Git("rev-parse", "stash@{1}") == previous, "Conflict lost the temporary or existing stash.");
        Console.WriteLine("PASS: checkout autostash, rollback, staged edits, detached HEAD, tracking and conflicts");

        async Task VerifyChanges()
        {
            Check(await Git("show", ":CHANGELOG.md") == "staged" &&
                File.ReadAllText(file) == ((await Git("config", "--get", "core.autocrlf")) == "true"
                    ? "staged\r\nunstaged\r\n" : "staged\nunstaged\n") && await Git("rev-parse", "refs/stash") == previous,
                "Checkout changed staged or unstaged edits or left the wrong stash.");
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
