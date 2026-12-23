using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using DevWorkbench.Client;
using DevWorkbench.Core;

if (args.Length != 3)
{
    Console.Error.WriteLine("Usage: DevWorkbench.Acceptance <production host exe> <test host exe> <test output parent>");
    return 1;
}

var productionHost = Path.GetFullPath(args[0]);
var testHost = Path.GetFullPath(args[1]);
Require(File.Exists(productionHost) && File.Exists(testHost), "Build both host projects first.");
var root = Path.GetFullPath(Path.Combine(args[2], $"run-{Guid.NewGuid():N}"));
Directory.CreateDirectory(root);
Console.WriteLine($"Acceptance data: {root}");
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
var token = deadline.Token;

var workspacePath = Directory.CreateDirectory(Path.Combine(root, "workspace")).FullName;
var production = new TaskHostClient(new HostProfile(Path.Combine(root, "production")));
var connected = await Task.WhenAll(
    production.ConnectOrStartAsync(productionHost, TimeSpan.FromSeconds(10), token),
    production.ConnectOrStartAsync(productionHost, TimeSpan.FromSeconds(10), token));
try
{
    var hosted = connected[0];
    Require(hosted.InstanceId == connected[1].InstanceId, "Concurrent client launchers did not converge on one host.");
    Require(hosted.ProtocolVersion == 1 && hosted.TaskKinds.Count == 0, "Production exposed a test handler.");
    var productionWorkspace = await production.OpenWorkspaceAsync(workspacePath, token);
    await ExpectError("task_kind_unavailable", () => production.SubmitTaskAsync(
        new(Guid.NewGuid(), productionWorkspace.Id, "test.controlled"), token));
    for (var i = 0; i < 21; i++)
        await production.OpenWorkspaceAsync(Directory.CreateDirectory(Path.Combine(root, $"extra-{i}")).FullName, token);
    Require(!(await production.ListRecentWorkspacesAsync(token)).Any(item => item.Id == productionWorkspace.Id),
        "Workspace remained in recents.");
    Directory.Move(workspacePath, workspacePath + "-original");
    Directory.CreateDirectory(workspacePath);
    Require((await production.InspectWorkspaceAsync(productionWorkspace.Id, token))?.Availability == WorkspaceAvailability.Replaced,
        "Replaced workspace outside recent list was not detected.");
    Directory.Delete(workspacePath);
    Directory.Move(workspacePath + "-original", workspacePath);
    await production.ShutdownAsync(token);
    Passed("production executable, client-managed startup, test handler isolation and shutdown");
}
finally
{
    if (await TryPing(production, token))
        await production.ShutdownAsync(token);
}

var profile = new HostProfile(Path.Combine(root, "test-host"));
var client = new TaskHostClient(profile);
var otherClient = new TaskHostClient(new HostProfile(profile.DataRoot + Path.DirectorySeparatorChar));
using var host = Start(testHost, profile.DataRoot);
try
{
    var first = await WaitForHost(client, host, token);
    Require(first.TaskKinds.SequenceEqual(["test.controlled"]), "Test executable failed to register its controlled task.");

    var duplicateProfile = Path.Combine(root, "profile-alias");
    await CreateJunction(duplicateProfile, profile.DataRoot, token);
    using (var duplicate = Start(testHost, duplicateProfile))
    {
        await duplicate.WaitForExitAsync(token);
        Require(duplicate.ExitCode == 2, "Duplicate host accepted the same physical data directory.");
    }
    Require((await otherClient.PingAsync(token)).InstanceId == first.InstanceId, "Duplicate process replaced the host.");
    Passed("single instance and profile path aliases");

    var alias = Path.Combine(root, "workspace-alias");
    await CreateJunction(alias, workspacePath, token);
    var opens = await Task.WhenAll(Enumerable.Range(0, 12)
        .Select(i => (i % 2 == 0 ? client : otherClient).OpenWorkspaceAsync(i % 2 == 0 ? workspacePath : alias, token)));
    var workspace = opens[0];
    Require(opens.All(item => item.Id == workspace.Id && item.Path == workspace.Path), "Workspace path aliases split identity.");
    var alternatePath = Directory.CreateDirectory(Path.Combine(root, "alternate")).FullName;
    var alternate = await client.OpenWorkspaceAsync(alternatePath, token);
    Require(alternate.Id != workspace.Id, "Distinct workspace directories shared an ID.");
    Require((await client.ReopenWorkspaceAsync(workspace.Id, token))?.Id == workspace.Id, "Cannot switch back by workspace ID.");
    Directory.Move(alternatePath, alternatePath + "-moved");
    Require((await client.ReopenWorkspaceAsync(alternate.Id, token))?.Availability == WorkspaceAvailability.Missing,
        "Missing old workspace was not reported.");
    Directory.CreateDirectory(alternatePath);
    Require((await client.ReopenWorkspaceAsync(alternate.Id, token))?.Availability == WorkspaceAvailability.Replaced,
        "Replaced workspace inherited the old ID.");
    Require((await client.OpenWorkspaceAsync(alternatePath + "-moved", token)).Id == alternate.Id,
        "Explicitly opening the moved directory lost its ID.");
    Passed("concurrent workspace open, junction, switch, missing, replaced and moved directory");

    var waitingRequest = NewTask(workspace.Id, "wait");
    Require((await client.SubmitTaskAsync(waitingRequest, token)).Status == WorkTaskStatus.Queued, "Submission state should be queued.");
    var incoming = await Observe(client, waitingRequest.Id, item => item.Status == WorkTaskStatus.Running && item.Progress == 37, token);
    Require(incoming.StartedUtc is not null && incoming.Message == "Working", "Persisted progress is incomplete.");
    await ExpectError("host_busy", () => client.ShutdownAsync(token));

    var queued = NewTask(workspace.Id);
    var simultaneous = await Task.WhenAll(Enumerable.Range(0, 20)
        .Select(i => (i % 2 == 0 ? client : otherClient).SubmitTaskAsync(queued, token)));
    Require(simultaneous.All(item => item.Status == WorkTaskStatus.Queued && item.Sequence == simultaneous[0].Sequence),
        "Concurrent retries created separate jobs.");
    await ExpectError("task_conflict", () => client.SubmitTaskAsync(queued with { InputJson = "\"fail\"" }, token));
    Require((await otherClient.CancelTaskAsync(queued.Id, token))?.StartedUtc is null, "Queued task began executing.");
    Require((await client.GetTaskAsync(queued.Id, token))?.Status == WorkTaskStatus.Cancelled, "Queued cancellation was not persisted.");

    Require((await otherClient.CancelTaskAsync(waitingRequest.Id, token))?.Status == WorkTaskStatus.CancellationRequested,
        "Cancellation was not acknowledged.");
    var cancelled = await Observe(client, waitingRequest.Id, item => item.IsTerminal, token);
    Require(cancelled.Status == WorkTaskStatus.Cancelled && cancelled.Progress == 37, "Running cancellation lost progress.");
    var failedRequest = NewTask(workspace.Id, "fail");
    await client.SubmitTaskAsync(failedRequest, token);
    var failed = await Observe(client, failedRequest.Id, item => item.IsTerminal, token);
    Require(failed.Status == WorkTaskStatus.Failed && failed.Error == "Controlled failure", "Failure did not persist.");
    var page = await client.ListTasksAsync(workspace.Id, limit: 2, token: token);
    var previous = await client.ListTasksAsync(workspace.Id, beforeSequence: page[^1].Sequence, token: token);
    Require(page.Length == 2 && page[0].Id == failedRequest.Id && previous.Length == 1, "Task pagination or order is invalid.");
    Passed("queueing, progress, duplicate submission, paged queries, queued and running cancellation, and failure");

    var definition = new DiffSnapshotDefinition(new(RepositoryKind.Git, "local-git-common-dir:test-repo"),
        new GitComparison(new string('b', 40), new string('a', 40), 2), ["src/old.cs", "src/new.cs"]);
    var paged = NewTask(workspace.Id, "pages");
    await client.SubmitTaskAsync(paged, token);
    var pageNames = new List<string>();
    Guid? cursor = null;
    while (pageNames.Count < 15)
    {
        var evidencePage = await client.ListEvidenceAsync(paged.Id, cursor, 3, token);
        if (evidencePage.Length == 0)
        {
            var task = await client.GetTaskAsync(paged.Id, token);
            Require(task?.Status != WorkTaskStatus.Failed, "Evidence task failed.");
            await Task.Delay(10, token);
            continue;
        }
        pageNames.AddRange(evidencePage.Select(item => item.Name));
        cursor = evidencePage[^1].Id;
    }
    Require(pageNames.SequenceEqual(Enumerable.Range(0, 15).Select(i => $"page-{i}")), "Evidence publication order changed.");
    using (var hold = CancellationTokenSource.CreateLinkedTokenSource(token))
    {
        var pending = new List<Task<DiffSnapshotRecord>>();
        try
        {
            for (var i = 0; i < 12; i++)
            {
                var blocked = new PausedUpload();
                var upload = client.CreateSnapshotAsync(Guid.NewGuid(), definition, blocked, 1, hold.Token);
                pending.Add(upload);
                if (await Task.WhenAny(upload, blocked.Started.Task) == upload) await upload;
            }
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
            probe.CancelAfter(TimeSpan.FromSeconds(5));
            await ExpectError("host_busy", () => client.CreateSnapshotAsync(Guid.NewGuid(), definition,
                new MemoryStream([1]), 1, probe.Token));
            await client.PingAsync(probe.Token);
        }
        finally
        {
            hold.Cancel();
            try { await Task.WhenAll(pending); }
            catch (OperationCanceledException) { }
        }
    }
    Console.WriteLine("PASS: evidence publication order and control capacity during 12 idle uploads");
    var body = new byte[3 * 1024 * 1024 + 7]; // Greater than the IPC metadata frame limit.
    new Random(42).NextBytes(body);
    var gitId = Guid.NewGuid();
    var svnId = Guid.NewGuid();
    var before = Files(profile);
    var (git, duplicateGit) = await CreateTwice(client, otherClient, gitId, definition, body, token);
    Require(git.CreatedUtc == duplicateGit.CreatedUtc && git.Id == gitId
        && git.BodySha256 == Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant(), "Concurrent Git upload changed snapshot identity.");
    var gitFile = Files(profile).Except(before, StringComparer.OrdinalIgnoreCase).Single();
    using (var conflict = new MemoryStream([1, 2, 3]))
        await ExpectError("snapshot_conflict", () => client.CreateSnapshotAsync(gitId, definition, conflict, 3, token));
    using (var invalid = new MemoryStream())
    {
        await ExpectError("invalid_request", () => client.CreateSnapshotAsync(Guid.NewGuid(),
            definition with { Comparison = new GitComparison("HEAD", "main", null) }, invalid, 0, token));
        await ExpectError("invalid_request", () => client.CreateSnapshotAsync(Guid.NewGuid(),
            definition with { Files = ["../outside"] }, invalid, 0, token));
    }

    var emptyGitId = Guid.NewGuid();
    using (var empty = new MemoryStream())
    {
        await client.CreateSnapshotAsync(emptyGitId,
            definition with { Comparison = new GitComparison(null, new string('a', 40), 0), Files = [] }, empty, 0, token);
    }
    Require((await client.ReadSnapshotAsync(emptyGitId, token: token))?.Integrity == FileIntegrity.Verified,
        "Empty Git root comparison did not verify.");

    before = Files(profile);
    using (var svnBody = new MemoryStream(Encoding.UTF8.GetBytes("SVN path comparison")))
    {
        var svn = new DiffSnapshotDefinition(new(RepositoryKind.Svn, "9c052b4d-ad24-405d-99c1-0d4112cca1ad"),
            new SvnComparison(new(412, "branches/base"), new(419, "trunk")), ["a.txt"]);
        await client.CreateSnapshotAsync(svnId, svn, svnBody, svnBody.Length, token);
    }
    var svnFile = Files(profile).Except(before, StringComparer.OrdinalIgnoreCase).Single();

    var review = NewTask(workspace.Id, snapshot: gitId);
    var report = NewTask(workspace.Id, snapshot: gitId);
    await Task.WhenAll(client.SubmitTaskAsync(review, token), otherClient.SubmitTaskAsync(report, token));
    var both = await Task.WhenAll(Observe(client, review.Id, item => item.IsTerminal, token),
        Observe(otherClient, report.Id, item => item.IsTerminal, token));
    Require(both.All(item => item.Status == WorkTaskStatus.Succeeded && item.SnapshotId == gitId && item.Progress == 100),
        "Two tasks could not both use the same snapshot.");
    var evidence = (await client.ListEvidenceAsync(review.Id, token: token)).Single();
    Require(evidence.Sha256 == git.BodySha256 && evidence.Length == body.Length, "Evidence index does not identify the diff body.");
    Passed("Git parent selection, SVN endpoints, zero-length and >3 MiB streamed bodies, immutable uploads, shared snapshot and evidence");

    await client.ShutdownAsync(token);
    await host.WaitForExitAsync(token);
    Require(host.ExitCode == 0, "Graceful shutdown failed.");
    using var normal = Start(testHost, profile.DataRoot);
    try
    {
        var second = await WaitForHost(client, normal, token);
        Require(first.InstanceId != second.InstanceId, "Instance ID was reused on restart.");
        Require((await client.ReopenWorkspaceAsync(workspace.Id, token))?.Availability == WorkspaceAvailability.Available,
            "Cannot reopen real workspace after normal shutdown.");
        Require((await client.ReopenWorkspaceAsync(alternate.Id, token))?.Path.EndsWith("-moved") == true,
            "Updated workspace path was not persisted.");
        Require((await client.ListRecentWorkspacesAsync(token)).Any(record => record.Id == workspace.Id), "Recent workspaces lost.");
        Require((await client.GetTaskAsync(failedRequest.Id, token)) == failed, "Original failed task was not preserved.");
        Require((await client.GetTaskAsync(waitingRequest.Id, token)) == cancelled, "Original cancelled task was not preserved.");
        Require((await client.GetTaskAsync(review.Id, token))?.SnapshotId == gitId
            && (await client.GetTaskAsync(report.Id, token))?.SnapshotId == gitId, "Shared references disappeared.");
        var metadata = await client.GetSnapshotAsync(gitId, token);
        Require(metadata?.Definition.Comparison == definition.Comparison
            && metadata.Definition.Files.SequenceEqual(definition.Files)
            && metadata.Definition.Repository == definition.Repository, "Git comparison metadata changed.");
        Require((await client.GetSnapshotAsync(svnId, token))?.Definition.Comparison is
            SvnComparison { Base.Revision: 412, Target.Revision: 419, Target.RepositoryRelativePath: "trunk" },
            "SVN endpoints did not survive restart.");

        using var restored = new MemoryStream();
        var read = await client.ReadSnapshotAsync(gitId, restored, token);
        Require(read?.Integrity == FileIntegrity.Verified && restored.ToArray().AsSpan().SequenceEqual(body), "Snapshot restore failed.");
        restored.SetLength(0);
        var readEvidence = await client.ReadEvidenceAsync(evidence.Id, restored, token);
        Require(readEvidence?.Integrity == FileIntegrity.Verified && restored.ToArray().AsSpan().SequenceEqual(body), "Evidence restore failed.");
        Passed("normal shutdown and reopen with the same client, original IDs, exact bytes and persisted index");

        var killedRequest = NewTask(workspace.Id, "wait");
        var neverStarted = NewTask(workspace.Id);
        await client.SubmitTaskAsync(killedRequest, token);
        await Observe(client, killedRequest.Id, item => item.Status == WorkTaskStatus.Running && item.Progress == 37, token);
        await client.SubmitTaskAsync(neverStarted, token);
        normal.Kill(entireProcessTree: true);
        await normal.WaitForExitAsync(token);
        Require(!await TryPing(client, token), "Client could still ping the killed host.");

        using var restarted = Start(testHost, profile.DataRoot);
        try
        {
            var third = await WaitForHost(client, restarted, token);
            Require(third.InstanceId != second.InstanceId, "Client did not reconnect to a new instance.");
            var interrupted = await client.GetTaskAsync(killedRequest.Id, token);
            Require(interrupted is { Status: WorkTaskStatus.Interrupted, ResultUnknown: true, Progress: 37, FinishedUtc: not null },
                "Killed running task did not preserve unknown result and last progress.");
            var unstarted = await client.GetTaskAsync(neverStarted.Id, token);
            Require(unstarted is { Status: WorkTaskStatus.Cancelled, StartedUtc: null, ResultUnknown: false },
                "Old queued task was replayed.");
            Require(await client.SubmitTaskAsync(killedRequest, token) == interrupted, "Same-ID retry replayed interrupted task.");
            var followup = NewTask(workspace.Id);
            await client.SubmitTaskAsync(followup, token);
            Require((await Observe(client, followup.Id, item => item.IsTerminal, token)).Status == WorkTaskStatus.Succeeded,
                "Recovered host could not run a fresh task.");
            Require(await client.GetTaskAsync(killedRequest.Id, token) == interrupted, "Interrupted result changed after a new job.");
            Require(await client.GetTaskAsync(review.Id, token) == both[0]
                && await client.GetTaskAsync(report.Id, token) == both[1], "Completed records changed during crash recovery.");
            Require((await client.ReadSnapshotAsync(gitId, token: token))?.Integrity == FileIntegrity.Verified,
                "Git snapshot failed after a forced restart.");
            Passed("forced host termination, reconnect, unknown outcome, original-ID retry and no replay");

            body[0] ^= 0xff;
            await File.WriteAllBytesAsync(gitFile, body, token); // Same length, wrong contents.
            File.Delete(svnFile);
            restored.SetLength(0);
            Require((await client.ReadSnapshotAsync(gitId, restored, token))?.Integrity == FileIntegrity.HashMismatch
                && restored.Length == 0, "Hash mismatch was not detected or supplied corrupt bytes.");
            Require((await client.ReadSnapshotAsync(svnId, token: token))?.Integrity == FileIntegrity.Missing,
                "Missing file was not detected.");
            Require((await client.GetSnapshotAsync(svnId, token))?.Id == svnId, "Missing file destroyed the index.");
            var badInput = NewTask(workspace.Id, snapshot: gitId);
            await client.SubmitTaskAsync(badInput, token);
            var rejected = await Observe(client, badInput.Id, item => item.IsTerminal, token);
            Require(rejected.Status == WorkTaskStatus.Failed && rejected.Error?.Contains("HashMismatch") == true
                && (await client.ListEvidenceAsync(badInput.Id, token: token)).Length == 0, "Corrupt input reached a task handler.");
            Passed("same-length hash mismatch, missing body, persistent metadata and corrupt-input task rejection");

            await client.ShutdownAsync(token);
            await restarted.WaitForExitAsync(token);
            Require(restarted.ExitCode == 0, "Recovered host could not shut down.");
        }
        finally
        {
            await Stop(restarted);
        }
    }
    finally
    {
        await Stop(normal);
    }
}
finally
{
    await Stop(host);
}

Console.WriteLine("PASS all 8 real IPC / SQLite acceptance groups.");
return 0;

static SubmitTaskRequest NewTask(Guid workspace, string? mode = null, Guid? snapshot = null) =>
    new(Guid.NewGuid(), workspace, "test.controlled", snapshot, mode is null ? null : $"\"{mode}\"");

static async Task<(DiffSnapshotRecord, DiffSnapshotRecord)> CreateTwice(TaskHostClient first, TaskHostClient second,
    Guid id, DiffSnapshotDefinition definition, byte[] body, CancellationToken token)
{
    using var left = new MemoryStream(body);
    using var right = new MemoryStream(body);
    var records = await Task.WhenAll(first.CreateSnapshotAsync(id, definition, left, body.Length, token),
        second.CreateSnapshotAsync(id, definition, right, body.Length, token));
    return (records[0], records[1]);
}

static string[] Files(HostProfile profile) => Directory.GetFiles(Path.Combine(profile.DataRoot, "files"), "*.blob");

static async Task CreateJunction(string path, string target, CancellationToken token)
{
    var executable = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
    var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
    start.ArgumentList.Add("-NoProfile");
    start.ArgumentList.Add("-NonInteractive");
    start.ArgumentList.Add("-Command");
    start.ArgumentList.Add("New-Item -ItemType Junction -Path $env:DEVWORKBENCH_TEST_LINK -Target $env:DEVWORKBENCH_TEST_TARGET -ErrorAction Stop | Out-Null");
    start.Environment["DEVWORKBENCH_TEST_LINK"] = path;
    start.Environment["DEVWORKBENCH_TEST_TARGET"] = target;
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start PowerShell.");
    await process.WaitForExitAsync(token);
    Require(process.ExitCode == 0, "Could not create junction for the directory identity test.");
}

static Process Start(string executable, string dataRoot)
{
    var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
    start.ArgumentList.Add("--data-root");
    start.ArgumentList.Add(dataRoot);
    return Process.Start(start) ?? throw new InvalidOperationException("Could not start host.");
}

static async Task Stop(Process host)
{
    if (!host.HasExited)
    {
        host.Kill(entireProcessTree: true);
        await host.WaitForExitAsync();
    }
}

static async Task<HostInfo> WaitForHost(TaskHostClient client, Process process, CancellationToken token)
{
    while (!process.HasExited)
    {
        try { return await client.PingAsync(token); }
        catch (Exception error) when (error is IOException or TimeoutException) { await Task.Delay(50, token); }
    }
    throw new InvalidOperationException($"Host startup failed with exit code {process.ExitCode}.");
}

static async Task<bool> TryPing(TaskHostClient client, CancellationToken token)
{
    try { await client.PingAsync(token); return true; }
    catch (Exception error) when (error is IOException or TimeoutException) { return false; }
}

static async Task<WorkTaskRecord> Observe(TaskHostClient client, Guid id, Func<WorkTaskRecord, bool> ready, CancellationToken token)
{
    while (true)
    {
        var record = await client.GetTaskAsync(id, token) ?? throw new InvalidOperationException($"Task {id} disappeared.");
        if (ready(record))
            return record;
        if (record.IsTerminal)
            throw new InvalidOperationException($"Unexpected state {record.Status} for {id}: {record.Error}");
        await Task.Delay(30, token);
    }
}

static async Task ExpectError(string code, Func<Task> request)
{
    try { await request(); }
    catch (TaskHostException error) when (error.Code == code) { return; }
    throw new InvalidOperationException($"Expected host error {code}.");
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static void Passed(string behavior) => Console.WriteLine($"PASS {behavior}");

sealed class PausedUpload : MemoryStream
{
    internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public override bool CanSeek => false;
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Started.TrySetResult();
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return 0;
    }
}
