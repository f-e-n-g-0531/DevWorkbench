using System.Diagnostics;
using DevWorkbench.Core;

namespace DevWorkbench.Client;

public sealed class TaskHostException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class TaskHostClient(HostProfile profile)
{
    private readonly TaskHostTransport transport = new(profile);

    public HostProfile Profile { get; } = profile;

    public async Task<HostInfo> ConnectOrStartAsync(
        string hostExecutable, TimeSpan startupTimeout, CancellationToken token = default)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(startupTimeout);
        Process? launched = null;
        try
        {
            while (true)
            {
                try
                {
                    return await transport.ProbeAsync(startup.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (IsDisconnected(error))
                {
                    if (launched is null || launched.HasExited)
                    {
                        // A contender can exit cleanly while the previous owner is shutting down.
                        if (launched is not null && launched.ExitCode is not (0 or 2))
                            throw new InvalidOperationException($"Task host exited during startup ({launched.ExitCode}).", error);
                        launched?.Dispose();
                        launched = null;
                        startup.Token.ThrowIfCancellationRequested();
                        launched = Start(hostExecutable);
                    }
                    await Task.Delay(100, startup.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The task host did not become ready before the startup timeout.");
        }
        finally
        {
            // Closing our process handle leaves the shared task host running.
            launched?.Dispose();
        }
    }

    private Process Start(string executable)
    {
        if (!Path.IsPathFullyQualified(executable))
            throw new ArgumentException("Use an absolute path to the packaged task host executable.", nameof(executable));

        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        start.ArgumentList.Add("--data-root");
        start.ArgumentList.Add(Profile.DataRoot);
        return Process.Start(start) ?? throw new InvalidOperationException("Could not launch the task host.");
    }

    private static bool IsDisconnected(Exception error) => error is IOException or TimeoutException;

    public Task<HostInfo> PingAsync(CancellationToken token = default) => transport.PingAsync(token);

    public Task<WorkspaceRecord> OpenWorkspaceAsync(string path, CancellationToken token = default) =>
        transport.CallAsync<WorkspaceRecord>(Wire.Operation.WorkspaceOpen, new Wire.OpenWorkspace(path), token);

    public Task<WorkspaceRecord?> ReopenWorkspaceAsync(Guid id, CancellationToken token = default) =>
        transport.CallAsync<WorkspaceRecord?>(Wire.Operation.WorkspaceReopen, new Wire.IdRequest(id), token);

    public Task<WorkspaceRecord?> InspectWorkspaceAsync(Guid id, CancellationToken token = default) =>
        transport.CallAsync<WorkspaceRecord?>(Wire.Operation.WorkspaceInspect, new Wire.IdRequest(id), token);

    public Task<WorkspaceRecord[]> ListRecentWorkspacesAsync(CancellationToken token = default) =>
        transport.CallAsync<WorkspaceRecord[]>(Wire.Operation.WorkspaceRecent, null, token);

    public Task<WorkTaskRecord> SubmitTaskAsync(SubmitTaskRequest request, CancellationToken token = default) =>
        transport.CallAsync<WorkTaskRecord>(Wire.Operation.TaskSubmit, request, token);

    public Task<WorkTaskRecord?> GetTaskAsync(Guid id, CancellationToken token = default) =>
        transport.CallAsync<WorkTaskRecord?>(Wire.Operation.TaskGet, new Wire.IdRequest(id), token);

    public Task<WorkTaskRecord[]> ListTasksAsync(Guid workspaceId, long? beforeSequence = null, int limit = 50,
        CancellationToken token = default) =>
        transport.CallAsync<WorkTaskRecord[]>(Wire.Operation.TaskList, new Wire.TaskPage(workspaceId, beforeSequence, limit), token);

    public Task<WorkTaskRecord?> CancelTaskAsync(Guid id, CancellationToken token = default) =>
        transport.CallAsync<WorkTaskRecord?>(Wire.Operation.TaskCancel, new Wire.IdRequest(id), token);

    public Task<EvidenceRecord[]> ListEvidenceAsync(Guid taskId, Guid? afterId = null, int limit = 50,
        CancellationToken token = default) =>
        transport.CallAsync<EvidenceRecord[]>(Wire.Operation.EvidenceList, new Wire.EvidencePage(taskId, afterId, limit), token);

    public Task<DiffSnapshotRecord?> GetSnapshotAsync(Guid id, CancellationToken token = default) =>
        transport.CallAsync<DiffSnapshotRecord?>(Wire.Operation.SnapshotGet, new Wire.IdRequest(id), token);

    public Task<DiffSnapshotRecord> CreateSnapshotAsync(Guid id, DiffSnapshotDefinition definition,
        Stream body, long length, CancellationToken token = default)
        => transport.CreateSnapshotAsync(id, definition, body, length, token);

    public Task<SnapshotReadResult?> ReadSnapshotAsync(Guid id, Stream? destination = null, CancellationToken token = default) =>
        transport.ReadSnapshotAsync(id, destination, token);

    public Task<EvidenceReadResult?> ReadEvidenceAsync(Guid id, Stream? destination = null, CancellationToken token = default) =>
        transport.ReadEvidenceAsync(id, destination, token);

    public async Task ShutdownAsync(CancellationToken token = default) =>
        await transport.CallAsync<bool>(Wire.Operation.Shutdown, null, token).ConfigureAwait(false);

    public async Task ShutdownInstalledHostAsync(string executable, CancellationToken token)
        => await transport.ShutdownInstalledHostAsync(executable, token).ConfigureAwait(false);
}
