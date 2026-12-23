using System.IO;
using System.Text.Json;
using DevWorkbench.Core;
using DevWorkbench.Desktop;

internal static class ReportChecks
{
    internal static async Task TestAsync(string path)
    {
        Directory.CreateDirectory(path);
        var workspace = new WorkspaceRecord(Guid.NewGuid(), path, DateTimeOffset.Now, WorkspaceAvailability.Available);
        var reports = new WorkspaceCodeReports(workspace, path);
        var range = new CodeReportRange(new(path, RepositoryKind.Git), ".",
            new(new string('a', 40), "A", "main", "A"), new(new string('b', 40), "B", "main", "B"));
        var change = new VcsChange("src/name.cs", "R", ChangeArea.History, "Test/old.cs");
        var evidence = new CodeReportEvidence("P1-E1", change, "@@ -1 +1 @@\n-old\n+new", new string('c', 64), "已采集");
        CodeReportProjectEvidence[] projects = [new(range, new(range.Baseline.Id, range.Target.Id), [evidence])];
        var snapshot = new CodeReportSnapshot(ReportMarkdown.Render(projects, default), projects);
        var filters = new DiffFilters();
        Check(reports.TrySave(snapshot, filters, null) is null, "Could not write fixture.");
        Check(reports.Restore([range], filters, DiffEncoding.Auto, default) is null, "Reused excluded rename.");
        filters = filters with { Enabled = false };
        Check(reports.TrySave(snapshot, filters, null) is null, "Could not save evidence.");
        var saved = reports.Restore([range], filters, DiffEncoding.Auto, default);
        Check(saved?.Snapshot?.Projects.Single().Files.Single() == evidence, "Evidence round trip failed.");

        var index = Path.Combine(path, ".devworkbench", "code-reports", "current.json");
        using (File.Open(index, FileMode.Open, FileAccess.Read, FileShare.Read))
            Check(reports.TrySave(snapshot with { Markdown = "incomplete" }, filters, "unfinished") is not null,
                "Save ignored a locked manifest.");
        Check(reports.ListHistory().Length == 0, "Failed save published a history entry.");
        Check(reports.Restore([range], filters, DiffEncoding.Auto, default)?.Evidence == snapshot.Markdown,
            "A failed manifest swap destroyed the previous report.");

        var model = new AiReviewModel("gpt-4o");
        var profile = new AiReviewProfile("test", "Test", AiReviewProtocol.OpenAiResponses,
            "https://example.invalid", "", [model], model.Id);
        var settings = new AiReviewSettings(Profiles: [profile], ActiveProfileId: profile.Id);
        var prompt = CodeReportAi.Prompt("English");
        var confirmation = AiReviewConfirmation.Create("test", settings, "diff", "English");
        Check(confirmation.PayloadBytes == AiCodeReview.CreateRequestBody(profile, model, "diff", "English").Length,
            "Review confirmation omitted the request envelope.");
        try
        {
            AiReviewConfirmation.Create("test", settings, new string('x', 2 * 1024 * 1024 + 1));
            throw new InvalidOperationException("Unbounded review.");
        }
        catch (InvalidDataException) { }
        var batch = ReportBatchPlanner.Plan(snapshot, profile, model, prompt).Single();
        Check(batch.EvidenceIds.SequenceEqual([evidence.Id]) && batch.InputTokens > 0, "Batch lost its evidence.");
        foreach (var protocol in Enum.GetValues<AiReviewProtocol>())
        {
            var bytes = AiProtocolRequest.Serialize(profile with { Protocol = protocol }, model, batch.Input, prompt);
            using var json = JsonDocument.Parse(bytes);
            var field = protocol switch
            {
                AiReviewProtocol.GeminiGenerateContent => "contents",
                AiReviewProtocol.OpenAiResponses => "input",
                _ => "messages"
            };
            Check(json.RootElement.GetProperty(field).ToString().Contains(evidence.Id), "Missing request input.");
            if (protocol == profile.Protocol) Check(batch.RequestBytes == bytes.Length, "Incorrect request size.");
        }

        var key = new CodeReportRunKey(profile.Id, profile.RequestAddress!, profile.Protocol, model, prompt);
        var run = new CodeReportRun(key, [batch, batch]);
        var attempts = 0;
        Task<CodeReportAnalysis> Send(CodeReportBatch part, CancellationToken token)
        {
            attempts++;
            var id = attempts == 2 ? "unknown" : part.EvidenceIds.Single();
            return Task.FromResult(new CodeReportAnalysis([new("Files", [new("Rename", [id])], [])]));
        }
        var progress = new Progress<int>();
        try
        {
            await run.AnalyzeAsync(Send, progress, default);
            throw new InvalidOperationException("Accepted an unknown evidence ID.");
        }
        catch (InvalidDataException) { }
        Check(run.Completed == 1 && run.Confirmation(snapshot, settings).PayloadBytes == batch.RequestBytes,
            "Resume confirmation included completed batches.");
        var analysis = await run.AnalyzeAsync(Send, progress, default);
        Check(attempts == 3 && analysis.Modules.Single().Changes.Length == 1
            && ReportMarkdown.RenderRelease(snapshot, analysis).Contains("Rename"), "Resume or merge failed.");
        var canceled = new CodeReportRun(key, [batch]);
        using var stop = new CancellationTokenSource();
        try
        {
            await canceled.AnalyzeAsync((part, token) =>
            {
                stop.Cancel();
                return Send(part, token);
            }, progress, stop.Token);
            throw new InvalidOperationException("Missed cancellation after the final response.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Check(canceled.Completed == canceled.Total && !canceled.Remaining.Any(), "Lost completed batch.");
        await canceled.AnalyzeAsync(Send, progress, default);
        Check(attempts == 4, "Resuming sent a completed request again.");
        Console.WriteLine("PASS: final batch cancellation, report restoration, request formats, evidence validation, resume and merge");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
