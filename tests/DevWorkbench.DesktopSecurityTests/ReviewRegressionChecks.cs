using System.IO;
using System.Net.Http;
using System.Text;
using DevWorkbench.Core;
using DevWorkbench.Desktop;

internal static class ReviewRegressionChecks
{
    internal static async Task TestAsync(string path)
    {
        Directory.CreateDirectory(path);
        var repo = new VcsRepository(path, RepositoryKind.Git);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        Task<string> Git(params string[] args) => RepositoryCommand.CheckedAsync(repo, token, args);
        await Git("init", "-q", "-b", "main");
        await Git("config", "user.email", "review@example.invalid");
        await Git("config", "user.name", "review");
        await Git("config", "commit.gpgsign", "false");
        await Git("config", "core.autocrlf", "false");
        // The shell child inherits both pipes. It must not outlive cancellation.
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var child = RepositoryCommand.RunAsync(repo, cancel.Token, "-c",
                "alias.wait-test=!echo $$ > child.pid && sleep 2 && echo leaked > child.leaked", "wait-test");
            while (!File.Exists(Path.Combine(path, "child.pid")) && !child.IsCompleted)
                await Task.Delay(20, token);
            Require(!child.IsCompleted, "Git child did not start.");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            cancel.Cancel();
            try { await child; throw new InvalidOperationException("Expected cancellation."); }
            catch (OperationCanceledException) { }
            Require(watch.Elapsed < TimeSpan.FromSeconds(5), "Cancellation blocked on inherited pipes.");
            await Task.Delay(2500, token);
            File.Delete(Path.Combine(path, "child.pid"));
        }
        var file = Path.Combine(path, "a");
        File.WriteAllText(file, "base\n");
        await Git("add", "a");
        await Git("commit", "-qm", "base");
        var first = (await Git("rev-parse", "HEAD")).Trim();
        await Git("checkout", "-qb", "server");
        File.WriteAllText(Path.Combine(path, "remote.txt"), "remote\n");
        await Git("add", ".");
        await Git("commit", "-qm", "server");
        await Git("checkout", "-q", "main");
        File.WriteAllText(Path.Combine(path, "local.txt"), "local\n");
        await Git("add", ".");
        await Git("commit", "-qm", "local");
        await Git("remote", "add", "origin", path);
        await Git("config", "remote.origin.fetch", "+refs/heads/server:refs/remotes/origin/alias");
        await Git("fetch", "origin");
        var state = await GitRepositoryState.ReadAsync(repo, token);
        Require(!state.UsesDefaultFetch("origin"), "Remapped remote allowed an implicit new branch.");
        var target = state.RemoteBranches("origin").Single();
        Require(target.Ref == "refs/heads/server", "Custom fetch mapping was lost.");
        try
        {
            await GitRemotes.ExecuteAsync(repo, state, new GitPullRequest(target, GitPullStrategy.FastForwardOnly, true), token);
            throw new InvalidOperationException("Divergent pull must not merge or rebase by default.");
        }
        catch (IOException) { }
        Require((await Git("rev-parse", "HEAD")).Trim() == state.Head, "Pull rewrote HEAD.");

        await Git("rm", "--cached", "a");
        File.WriteAllText(file, "kept\n");
        var files = await VcsCompare.CompareFilesAsync(repo, new(first, "", ToWorkingTree: true), token);
        Require(files.Any(f => f.Path == "a" && f.Area == ChangeArea.Untracked)
            && files.Any(f => f.Path == "a" && f.Status == "D"), "Worktree comparison omitted a side.");
        await Git("reset", "--hard", "HEAD");
        var bytes = new byte[2100000];
        new Random(1).NextBytes(bytes);
        File.WriteAllBytes(file, bytes);
        using var stream = new MemoryStream();
        await PatchExport.ExportGitFilePatchAsync(repo, [new("a", "M", ChangeArea.Working)], stream, token);
        Require(stream.Length > 2 * 1024 * 1024, "Binary patch was truncated.");
        File.WriteAllText(file, new string('a', 2200000) + "\n");
        await Git("add", "a");
        await Git("commit", "--allow-empty-message", "-qm", "");
        var plan = await GitRebase.PlanRebaseAsync(repo, first, token);
        Require(plan.Commits.Length == 2 && plan.Commits[^1].Id == plan.Head, "Incomplete plan.");
        var partial = plan with { Commits = [plan.Commits[0]] };
        try
        {
            await GitRebase.ExecuteRebaseAsync(repo, partial, [new(partial.Commits[0].Id, "pick")], token);
            throw new InvalidOperationException("Incomplete plan was accepted.");
        }
        catch (InvalidDataException) { }
        try
        {
            await Git("cat-file", "blob", "HEAD:a");
            throw new InvalidOperationException("Expected preview limit.");
        }
        catch (PreviewLimitException) { }
        await Git("checkout", "-qb", "other", first);
        File.WriteAllText(file, "other\n");
        await Git("add", "a");
        await Git("commit", "-qm", "other");
        Require((await RepositoryCommand.RunAsync(repo, token, "merge", "main")).ExitCode != 0, "Missing conflict.");
        var conflict = await VcsConflicts.GitConflictAsync(repo, new("a", "U", ChangeArea.Conflict), token);
        Require(conflict.Sides.Single(side => side.Stage == 3).ObjectId is not null, "Large side is unavailable.");
        await Git("merge", "--abort");

        var before = Encoding.Unicode.GetBytes(string.Concat(Enumerable.Repeat("a b\n", 6001)));
        var after = Encoding.Unicode.GetBytes(string.Concat(Enumerable.Repeat("a  b\n", 6001)));
        var patch = DecodedTextComparison.Compare(new(before.Length, "a", before), new(after.Length, "b", after),
            DiffEncoding.Auto, new(3, true), token);
        Require(patch is not null && DiffLine.Parse(patch.Content).Length == 0, "Whitespace-only change escaped normalization.");
        foreach (var protocol in Enum.GetValues<AiReviewProtocol>())
        {
            try
            {
                AiProtocolResponse.Parse("[]"u8.ToArray(), protocol, text => text);
                throw new InvalidOperationException("Malformed AI response was accepted.");
            }
            catch (InvalidDataException) { }
        }
        await CheckModelResponsesAsync(token);
        var profile = new HostProfile(Path.Combine(path, "profile"));
        var log = new VcsOperationLog(profile);
        File.WriteAllText(Path.Combine(profile.DataRoot, "desktop-vcs-operations.json"), "[null]");
        log.Record(repo, "check", VcsOperationResult.Succeeded, "ok");
        Require(log.Read().Single().Message == "ok", "Log did not recover.");
        var old = File.ReadAllText(file);
        try
        {
            await AtomicExport.WriteAsync(file, temp =>
            {
                File.WriteAllText(temp, "partial");
                throw new IOException();
            });
        }
        catch (IOException) { }
        Require(File.ReadAllText(file) == old, "Failed export damaged destination.");
        var digest = DesktopUpdateInstaller.PackageDigest(profile.DataRoot, token);
        File.WriteAllText(Path.Combine(profile.DataRoot, "new.dll"), "changed");
        Require(digest != DesktopUpdateInstaller.PackageDigest(profile.DataRoot, token), "Changed package was accepted.");
        Require(!File.Exists(Path.Combine(path, "child.leaked")), "Git child survived cancellation.");
        Console.WriteLine("PASS: Git child cancellation, divergent pull, mapping, rebase validation, large output, conflicts, comparison, AI, logs, export, update manifest");
    }

    private static async Task CheckModelResponsesAsync(CancellationToken token)
    {
        var service = new AiReviewProfile("test", "test", AiReviewProtocol.OpenAiResponses,
            "https://example.invalid/v1/responses", "fake", [new("sample")], "sample");
        async Task<AiReviewModel[]> Fetch(HttpContent content)
        {
            using var client = new HttpClient(new ModelHandler(content));
            return await AiServiceClient.FetchModelsAsync(service, token, client, TimeSpan.FromMilliseconds(250));
        }
        foreach (var invalid in new[]
        {
            """{"data":[null]}""", """{"data":[1]}""", """{"data":[],"has_more":true}""",
            """{"models":[],"nextPageToken":"next"}""", """{"data":[],"next_cursor":"next"}"""
        })
        {
            try
            {
                await Fetch(new StringContent(invalid));
                throw new InvalidOperationException("Malformed or partial list was accepted.");
            }
            catch (InvalidDataException) { }
        }
        var models = await Fetch(new StringContent("""{"data":[{"id":"sample","context_length":"unknown"}]}"""));
        Require(models.Single().Id == "sample", "Invalid optional metadata lost the model.");
        try
        {
            await Fetch(new StreamContent(new DelayedBody()));
            throw new InvalidOperationException("Body timeout was ignored.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        Console.WriteLine("PASS: model response structure, optional numeric fields, pagination and body timeout");
    }

    private sealed class ModelHandler(HttpContent content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Require(request.RequestUri?.AbsolutePath == "/v1/models", "Incorrect model route.");
            return Task.FromResult(new HttpResponseMessage { Content = content });
        }
    }

    private sealed class DelayedBody : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), token);
            return 0;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
