using System.IO;
using DevWorkbench.Core;
using DevWorkbench.Desktop;

internal static class DiscardChangesChecks
{
    internal static async Task TestAsync(string path)
    {
        Directory.CreateDirectory(path);
        var repository = new VcsRepository(path, RepositoryKind.Git);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        Task<string> Git(params string[] arguments) => RepositoryCommand.CheckedAsync(repository, token, arguments);

        await Git("init", "-q", "-b", "main");
        await Git("config", "user.name", "Discard Test");
        await Git("config", "user.email", "discard@example.invalid");
        await Git("config", "commit.gpgsign", "false");
        const int count = 3000;
        for (var index = 0; index < count; index++)
            File.WriteAllText(Path.Combine(path, $"file-{index:D4}.txt"), "base\n");
        await Git("add", ".");
        await Git("commit", "-qm", "base");
        for (var index = 0; index < count; index++)
            File.WriteAllText(Path.Combine(path, $"file-{index:D4}.txt"), "changed\n");

        var state = await VcsReader.WorkingAsync(repository, token);
        var selected = state.Changes.Where(file => file.Area == ChangeArea.Working).ToArray();
        if (selected.Length != count)
            throw new InvalidOperationException($"Expected {count} working changes, found {selected.Length}.");

        await RepositoryCommit.StageAsync(repository, selected, false, token);
        var staged = (await VcsReader.WorkingAsync(repository, token)).Changes;
        if (staged.Length != count || staged.Any(file => file.Area != ChangeArea.Staged))
            throw new InvalidOperationException("Large selection was not staged.");
        await RepositoryCommit.StageAsync(repository, staged, true, token);
        await VcsGitFiles.DiscardGitFilesAsync(repository, selected, token);
        var expected = (await Git("config", "--default=false", "--get", "core.autocrlf")).Trim() == "true" ? "base\r\n" : "base\n";
        if ((await Git("status", "--porcelain")).Length != 0
            || Enumerable.Range(0, count).Any(index => File.ReadAllText(Path.Combine(path, $"file-{index:D4}.txt")) != expected))
            throw new InvalidOperationException("Discarding a large selection did not restore every file.");
        var replaced = Path.Combine(path, selected[0].Path);
        File.Delete(replaced);
        Directory.CreateDirectory(replaced);
        File.WriteAllText(Path.Combine(replaced, "child.txt"), "unselected");
        try
        {
            await RepositoryCommit.StageAsync(repository, [selected[0]], false, token);
            throw new InvalidOperationException("Staged a directory through a stale file selection.");
        }
        catch (InvalidDataException) { }
        if ((await Git("diff", "--cached", "--name-only")).Length != 0)
            throw new InvalidOperationException("A rejected selection changed the index.");
        Console.WriteLine("PASS: stage, unstage and discard 3000 files, reject a replacement directory");
    }
}
