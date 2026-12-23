using System.IO;
using DevWorkbench.Core;
using DevWorkbench.Desktop;

internal static class RevisionChecks
{
    internal static async Task TestAsync(string path)
    {
        Directory.CreateDirectory(path);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var repository = new VcsRepository(path, RepositoryKind.Git);
        Task<string> Git(params string[] args) => RepositoryCommand.CheckedAsync(repository, token, args);

        await Git("init", "-q", "-b", "main");
        await Git("config", "user.name", "Revision Test");
        await Git("config", "user.email", "test@example.invalid");
        await Git("config", "commit.gpgsign", "false");
        await File.WriteAllTextAsync(Path.Combine(path, "before.txt"), "old", token);
        await Git("add", "before.txt");
        await Git("commit", "--allow-empty-message", "-qm", "");
        var first = (await Git("rev-parse", "HEAD")).Trim();
        await Git("mv", "before.txt", "after.txt");
        await Git("commit", "-qm", "rename");
        var last = (await Git("rev-parse", "HEAD")).Trim();

        var plan = await GitRebase.PlanRebaseAsync(repository, null, token);
        Check(plan.Commits.Select(entry => entry.Id).SequenceEqual([first, last]), "Unexpected rebase order.");
        var history = await RepositoryHistory.HistoryAsync(repository, token, limit: 1);
        Check(history.HasMore && history.Commits.Single().Id == last, "Unexpected history page.");
        var catalog = await CodeReportVersions.ReadCatalogAsync(repository, token);
        var versions = await CodeReportVersions.ReadPageAsync(repository, catalog,
            catalog.Scopes.Single(scope => scope.Current), 0, null, token);
        Check(versions.Versions.Select(entry => entry.Id).SequenceEqual([last, first]), "Unexpected report revisions.");
        var range = new CodeReportRange(repository, ".", versions.Versions[1], versions.Versions[0]);
        var snapshot = await CodeReportCollector.CollectAsync([range], DiffEncoding.Auto, new(), token);
        var evidence = snapshot.Projects.Single().Files.Single();
        Check(evidence.File is { Path: "after.txt", OldPath: "before.txt" } && evidence.Id == "P1-E1",
            "Expected one rename in the report.");
        Check(snapshot.Markdown.Contains("P1-E1") && ReportMarkdown.MarkdownFence("a```b").Length == 4,
            "Invalid evidence markup.");
        var restored = new CodeReportEvidenceReader(snapshot.Markdown).Read([range], DiffEncoding.Auto, token);
        Check(restored.Projects.Single().Files.Single().File == evidence.File, "Rename did not survive restoration.");
        var filters = DiffFilters.Parse(true, "txt", "Test");
        var moved = new VcsChange("src/file.cs", "R", ChangeArea.History, "Test/file.cs");
        Check(filters.Excludes(moved) && filters.Excludes(moved with { Path = "Test/file.cs", OldPath = "src/file.cs" })
            && !(filters with { Enabled = false }).Excludes(moved), "Inconsistent rename filters.");
        var excluded = await CodeReportCollector.CollectAsync([range], DiffEncoding.Auto, filters, token);
        Check(excluded.Projects.Single().Files.Single().Status == "按报告范围排除", "Report included excluded content.");

        await File.WriteAllTextAsync(Path.Combine(path, "last.txt"), "retained", token);
        await Git("add", "last.txt");
        await Git("commit", "--allow-empty-message", "-qm", "");
        var head = (await Git("rev-parse", "HEAD")).Trim();
        plan = await GitRebase.PlanRebaseAsync(repository, null, token);
        Check(plan.Commits.Select(entry => entry.Id).SequenceEqual([first, last, head])
            && plan.Commits[^1].Subject == "", "Rebase lost an empty subject at HEAD.");
        history = await RepositoryHistory.HistoryAsync(repository, token, search: head);
        Check(history.Commits.Single().Id == head, "History lookup lost an empty subject.");
        catalog = await CodeReportVersions.ReadCatalogAsync(repository, token);
        versions = await CodeReportVersions.ReadPageAsync(repository, catalog,
            catalog.Scopes.Single(scope => scope.Current), 2, null, token);
        Check(versions.Versions.Single().Id == first, "Unexpected offset in report revisions.");
        await GitRebase.ExecuteRebaseAsync(repository, plan,
            plan.Commits.Select(commit => new RebaseStep(commit.Id, "pick")).ToArray(), token);
        Check((await Git("rev-parse", "HEAD")).Trim() == head && (await Git("rev-list", "--count", "HEAD")).Trim() == "3"
            && File.ReadAllText(Path.Combine(path, "last.txt")) == "retained", "All-pick rebase lost HEAD or the last file.");
        Console.WriteLine("PASS: history, rebase ordering, report revisions, rename filters and evidence restoration");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
