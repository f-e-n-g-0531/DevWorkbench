using System.IO;
using DevWorkbench.Core;
using DevWorkbench.Desktop;

internal static class OperationFeedbackChecks
{
    internal static async Task TestAsync(string path)
    {
        Directory.CreateDirectory(path);
        var repo = new VcsRepository(path, RepositoryKind.Git);
        var log = new VcsOperationLog(new HostProfile(Path.Combine(path, "profile")));
        VcsOperationEntry? feedback = null;
        log.Recorded += entry => feedback = entry;
        log.Record(repo, "fetch", VcsOperationResult.TimedOut, "https://username:secret@example.invalid/repo");
        if (feedback is not { Result: VcsOperationResult.TimedOut, Message: "https://example.invalid/repo" }
            || feedback != log.Read().Single() || log.Error is not null)
            throw new InvalidOperationException("Visible feedback and persisted log must use the same sanitized message.");

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        Task<string> Git(params string[] args) => RepositoryCommand.CheckedAsync(repo, token, args);
        await Git("init", "-q", "-b", "main");
        await Git("config", "user.name", "Feedback Test");
        await Git("config", "user.email", "feedback@example.invalid");
        await Git("config", "commit.gpgsign", "false");
        var file = Path.Combine(path, "feedback.txt");
        File.WriteAllText(file, "original\n");
        await Git("add", "feedback.txt");
        await Git("commit", "-qm", "base");
        var clean = await GitRepositoryState.ReadAsync(repo, token);
        var result = await VcsGitActions.ExecuteAsync(repo, GitAction.SaveStash, clean, null, "", null, false, token);
        if (result != "没有可贮藏的本地变更。" || (await Git("stash", "list")).Length != 0)
            throw new InvalidOperationException("Empty stash should not be reported as a new entry.");
        using var patch = new MemoryStream();
        try
        {
            await PatchExport.ExportGitFilePatchAsync(repo, [new VcsChange("feedback.txt", "M", ChangeArea.Working)], patch, token);
            throw new InvalidOperationException("An empty patch would have replaced the destination file.");
        }
        catch (InvalidDataException error) when (error.Message.Contains("没有可导出的补丁"))
        {
        }
        await Git("switch", "-qc", "upstream");
        File.WriteAllText(file, "remote edit\n");
        await Git("commit", "-qam", "upstream");
        await Git("switch", "main");
        await Git("remote", "add", "origin", path);
        File.WriteAllText(file, "local edit\n");
        var state = await GitRepositoryState.ReadAsync(repo, token);
        try
        {
            await GitRemotes.ExecuteAsync(repo, state,
                new GitPullRequest(new("origin", "refs/heads/upstream"), GitPullStrategy.Rebase, true), token);
            throw new InvalidOperationException("Pull reported success despite an autostash conflict.");
        }
        catch (VcsAttentionException error) when (error.Message.Contains("feedback.txt"))
        {
            if ((await Git("diff", "--name-only", "--diff-filter=U")).Trim() != "feedback.txt")
                throw new InvalidOperationException("Expected a real unresolved conflict.");
        }
        Console.WriteLine("PASS: sanitized timeout feedback, empty stash, empty patch and Git pull with an autostash conflict");
    }
}
