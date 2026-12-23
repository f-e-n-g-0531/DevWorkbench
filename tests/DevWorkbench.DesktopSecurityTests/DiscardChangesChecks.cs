using System.IO;
using DevWorkbench.Core;
using DevWorkbench.Desktop;

internal static class DiscardChangesChecks
{
    internal static async Task TestAsync(string path)
    {
        Directory.CreateDirectory(path);
        var repository = new VcsRepository(path, RepositoryKind.Git);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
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

        await VcsReader.DiscardGitFilesAsync(repository, selected, token);
        if ((await Git("status", "--porcelain")).Length != 0
            || Enumerable.Range(0, count).Any(index => File.ReadAllText(Path.Combine(path, $"file-{index:D4}.txt")) != "base\n"))
            throw new InvalidOperationException("Discarding a large selection did not restore every file.");
        Console.WriteLine("PASS: discarded 3000 Git files through a pathspec file");
    }
}
