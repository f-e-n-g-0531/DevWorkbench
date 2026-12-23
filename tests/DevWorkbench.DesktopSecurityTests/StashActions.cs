using System.Diagnostics;
using System.IO;
using DevWorkbench.Core;
using DevWorkbench.Desktop;

internal static class StashActions
{
    internal static async Task TestAsync(string path)
    {
        Directory.CreateDirectory(path);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var repository = new VcsRepository(path, RepositoryKind.Git);
        var tracked = Path.Combine(path, "tracked.txt");
        var binary = Path.Combine(path, "untracked.bin");
        byte[] binaryContent = [0, 13, 10, 255];
        await Git("init", "-q");
        await Git("config", "user.name", "Stash Test");
        await Git("config", "user.email", "stash@example.invalid");
        await Git("config", "core.autocrlf", "false");
        await Git("config", "commit.gpgsign", "false");
        File.WriteAllText(tracked, "base\n");
        await Git("add", "tracked.txt");
        await Git("commit", "-qm", "base");
        File.WriteAllText(tracked, "older\n");
        File.WriteAllBytes(binary, binaryContent);
        await Git("add", "tracked.txt");
        await Git("stash", "push", "-qum", "older");
        File.WriteAllText(tracked, "newer\n");
        await Git("stash", "push", "-qm", "newer");

        var state = await Read();
        var older = state.Stashes[1];
        var newer = state.Stashes[0];
        var linked = new VcsRepository(path + "-linked", RepositoryKind.Git);
        await Git("worktree", "add", "--detach", linked.Path, "HEAD");
        var linkedState = await GitRepositoryState.ReadAsync(linked, token);
        using (File.Open(Path.Combine(path, ".git", "devworkbench-stash.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            await ExpectFailure<IOException>(() => VcsGitActions.ExecuteAsync(linked, GitAction.DropStash,
                linkedState, older, "", null, false, token));
            await ExpectFailure<IOException>(() => GitStashes.StashGitFilesAsync(linked,
                [new("tracked.txt", "M", ChangeArea.Working)], "blocked", token));
        }
        Check((await Read()).Stashes.SequenceEqual(state.Stashes), "Linked worktree bypassed the stash lock.");
        await Git("worktree", "remove", linked.Path);
        await using var patch = new MemoryStream();
        await PatchExport.ExportGitStashPatchAsync(repository, older, patch, token);
        var patchPath = Path.Combine(path, ".git", "older.patch");
        File.WriteAllBytes(patchPath, patch.ToArray());
        await Git("apply", "--check", patchPath);
        await Git("apply", patchPath);
        Check(File.ReadAllBytes(binary).SequenceEqual(binaryContent), "Export omitted or changed untracked binary content.");
        await Restore();

        await Action(GitAction.ApplyStash, state, older, restoreIndex: true);
        Check((await Read()).Stashes.SequenceEqual(state.Stashes), "Apply changed the stash list.");
        Check(await Git("diff", "--cached", "--name-only") == "tracked.txt", "Apply did not restore the index.");
        await Restore();

        File.WriteAllText(tracked, "conflict\n");
        await Git("add", "tracked.txt");
        await Git("commit", "-qm", "conflict");
        var conflicting = await Read();
        await ExpectFailure<IOException>(() => Action(GitAction.PopStash, conflicting, older));
        Check((await Read()).Stashes.SequenceEqual(state.Stashes), "Conflicting pop changed the stash list.");
        await Git("reset", "--hard", "HEAD^");
        File.Delete(binary);

        await Action(GitAction.RenameStash, state, older, "renamed");
        var renamed = await Read();
        Check(renamed.Stashes.Select(item => item.ObjectId).SequenceEqual([older.ObjectId, newer.ObjectId])
            && renamed.Stashes[0].Label.EndsWith("renamed", StringComparison.Ordinal), "Rename changed stash contents or lost another entry.");
        var history = await RepositoryHistory.HistoryAsync(repository, token, older.Value, stashId: older.ObjectId);
        Check(history.Scope is { } scope && scope.Target == older.ObjectId && scope.Name == renamed.Stashes[0].Value,
            "History moved to the wrong stash after renumbering.");
        await ExpectFailure<InvalidDataException>(() => Action(GitAction.DropStash, renamed, older));
        await Action(GitAction.PopStash, renamed, renamed.Stashes[1]);
        Check(File.ReadAllText(tracked) == (await Git("config", "--get", "core.autocrlf") == "true" ? "newer\r\n" : "newer\n") && (await Read()).Stashes.Single().ObjectId == older.ObjectId,
            "Pop applied or removed the wrong stash.");
        var remaining = await Read();
        await Action(GitAction.DropStash, remaining, remaining.Stashes.Single());
        Check((await Read()).Stashes.Length == 0, "Drop did not remove the selected stash.");
        Console.WriteLine("PASS: cross-worktree lock, targeted stash apply, conflict-safe pop, rename, history, stale drop and binary patch export");

        Task<GitRepositoryState> Read() => GitRepositoryState.ReadAsync(repository, token);

        Task<string> Action(GitAction action, GitRepositoryState expected, GitChoice target, string input = "", bool restoreIndex = false) =>
            VcsGitActions.ExecuteAsync(repository, action, expected, target, input, null, restoreIndex, token);

        async Task Restore()
        {
            await Git("reset", "--hard", "HEAD");
            File.Delete(binary);
        }

        async Task<string> Git(params string[] arguments)
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = path, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync(token);
            var error = process.StandardError.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            Check(process.ExitCode == 0, await error);
            return (await output).Trim();
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static async Task ExpectFailure<T>(Func<Task> run) where T : Exception
    {
        try
        {
            await run();
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
