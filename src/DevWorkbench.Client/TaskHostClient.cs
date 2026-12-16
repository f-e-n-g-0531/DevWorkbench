using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using DevWorkbench.Core;
using Microsoft.Win32.SafeHandles;

namespace DevWorkbench.Client;

public sealed class TaskHostException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class TaskHostClient(HostProfile profile)
{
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
                    return await ProbeAsync(startup.Token).ConfigureAwait(false);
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

    private async Task<HostInfo> ProbeAsync(CancellationToken token)
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
        probe.CancelAfter(500);
        try
        {
            return await PingAsync(probe.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Task host did not respond to the readiness probe.");
        }
    }

    private static bool IsDisconnected(Exception error) => error is IOException or TimeoutException;

    public Task<HostInfo> PingAsync(CancellationToken token = default) => CallAsync<HostInfo>(Wire.Operation.Ping, null, token);

    public Task<WorkspaceRecord> OpenWorkspaceAsync(string path, CancellationToken token = default) =>
        CallAsync<WorkspaceRecord>(Wire.Operation.WorkspaceOpen, new Wire.OpenWorkspace(path), token);

    public Task<WorkspaceRecord?> ReopenWorkspaceAsync(Guid id, CancellationToken token = default) =>
        CallAsync<WorkspaceRecord?>(Wire.Operation.WorkspaceReopen, new Wire.IdRequest(id), token);

    public Task<WorkspaceRecord[]> ListRecentWorkspacesAsync(CancellationToken token = default) =>
        CallAsync<WorkspaceRecord[]>(Wire.Operation.WorkspaceRecent, null, token);

    public Task<WorkTaskRecord> SubmitTaskAsync(SubmitTaskRequest request, CancellationToken token = default) =>
        CallAsync<WorkTaskRecord>(Wire.Operation.TaskSubmit, request, token);

    public Task<WorkTaskRecord?> GetTaskAsync(Guid id, CancellationToken token = default) =>
        CallAsync<WorkTaskRecord?>(Wire.Operation.TaskGet, new Wire.IdRequest(id), token);

    public Task<WorkTaskRecord[]> ListTasksAsync(Guid workspaceId, long? beforeSequence = null, int limit = 50,
        CancellationToken token = default) =>
        CallAsync<WorkTaskRecord[]>(Wire.Operation.TaskList, new Wire.TaskPage(workspaceId, beforeSequence, limit), token);

    public Task<WorkTaskRecord?> CancelTaskAsync(Guid id, CancellationToken token = default) =>
        CallAsync<WorkTaskRecord?>(Wire.Operation.TaskCancel, new Wire.IdRequest(id), token);

    public Task<EvidenceRecord[]> ListEvidenceAsync(Guid taskId, Guid? afterId = null, int limit = 50,
        CancellationToken token = default) =>
        CallAsync<EvidenceRecord[]>(Wire.Operation.EvidenceList, new Wire.EvidencePage(taskId, afterId, limit), token);

    public Task<DiffSnapshotRecord?> GetSnapshotAsync(Guid id, CancellationToken token = default) =>
        CallAsync<DiffSnapshotRecord?>(Wire.Operation.SnapshotGet, new Wire.IdRequest(id), token);

    public async Task<DiffSnapshotRecord> CreateSnapshotAsync(Guid id, DiffSnapshotDefinition definition,
        Stream body, long length, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (body.CanSeek && body.Length - body.Position != length)
            throw new ArgumentException("The body length must match the remaining stream length.", nameof(length));

        using var pipe = await OpenRequestAsync(Wire.Operation.SnapshotCreate, new Wire.CreateSnapshot(id, definition, length), token)
            .ConfigureAwait(false);
        await ReadResponseAsync<bool>(pipe, token).ConfigureAwait(false);
        await Wire.CopyExactlyAsync(body, pipe, length, token).ConfigureAwait(false);
        return await ReadResponseAsync<DiffSnapshotRecord>(pipe, token).ConfigureAwait(false);
    }

    public Task<SnapshotReadResult?> ReadSnapshotAsync(Guid id, Stream? destination = null, CancellationToken token = default) =>
        ReadFileAsync<SnapshotReadResult>(Wire.Operation.SnapshotRead, id, destination,
            static result => result.Integrity == FileIntegrity.Verified ? result.Snapshot.BodyLength : null, token);

    public Task<EvidenceReadResult?> ReadEvidenceAsync(Guid id, Stream? destination = null, CancellationToken token = default) =>
        ReadFileAsync<EvidenceReadResult>(Wire.Operation.EvidenceRead, id, destination,
            static result => result.Integrity == FileIntegrity.Verified ? result.Evidence.Length : null, token);

    private async Task<T?> ReadFileAsync<T>(string operation, Guid id, Stream? destination,
        Func<T, long?> verifiedLength, CancellationToken token) where T : class
    {
        using var pipe = await OpenRequestAsync(operation, new Wire.ReadFile(id, destination is not null), token)
            .ConfigureAwait(false);
        var response = await ReadResponseAsync<T?>(pipe, token).ConfigureAwait(false);
        if (destination is not null && response is not null && verifiedLength(response) is long length)
            await Wire.CopyExactlyAsync(pipe, destination, length, token).ConfigureAwait(false);
        return response;
    }

    public async Task ShutdownAsync(CancellationToken token = default) =>
        await CallAsync<bool>(Wire.Operation.Shutdown, null, token).ConfigureAwait(false);

    public async Task ShutdownInstalledHostAsync(string executable, CancellationToken token)
    {
        NamedPipeClientStream pipe;
        try
        {
            pipe = await ConnectPipeAsync(token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return;
        }

        using (pipe)
        {
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var id))
                throw new Win32Exception();
            using var host = TryFindProcess(id);
            if (host is null || host.HasExited)
                return;
            try
            {
                if (!string.Equals(WindowsProcess.ReadExecutablePath(host), executable, StringComparison.OrdinalIgnoreCase))
                    return;
                await WriteRequestAsync(pipe, Wire.Operation.Shutdown, null, token).ConfigureAwait(false);
                await ReadResponseAsync<bool>(pipe, token).ConfigureAwait(false);
                await host.WaitForExitAsync(token).ConfigureAwait(false);
            }
            catch (Exception error) when ((error is IOException or Win32Exception or InvalidOperationException) && host.HasExited)
            {
                // The verified process completed shutdown while the pipe was closing.
            }
        }
    }

    private static Process? TryFindProcess(int id)
    {
        try { return Process.GetProcessById(id); }
        catch (ArgumentException) { return null; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int processId);

    private async Task<T> CallAsync<T>(string operation, object? data, CancellationToken token)
    {
        using var pipe = await OpenRequestAsync(operation, data, token).ConfigureAwait(false);
        return await ReadResponseAsync<T>(pipe, token).ConfigureAwait(false);
    }

    private async Task<NamedPipeClientStream> OpenRequestAsync(string operation, object? data, CancellationToken token)
    {
        var pipe = await ConnectPipeAsync(token).ConfigureAwait(false);
        try
        {
            await WriteRequestAsync(pipe, operation, data, token).ConfigureAwait(false);
            return pipe;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    private async Task<NamedPipeClientStream> ConnectPipeAsync(CancellationToken token)
    {
        var pipe = new NamedPipeClientStream(".", Profile.PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous, System.Security.Principal.TokenImpersonationLevel.Identification);
        try
        {
            await pipe.ConnectAsync(2000, token).ConfigureAwait(false);
            PipeOwner.Verify(pipe, Profile.UserSid);
            return pipe;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    private static Task WriteRequestAsync(Stream pipe, string operation, object? data, CancellationToken token) =>
        Wire.WriteAsync(pipe, new Wire.Request(Wire.Version, operation, Wire.Pack(data)), token);

    private static async Task<T> ReadResponseAsync<T>(Stream pipe, CancellationToken token)
    {
        var response = await Wire.ReadAsync<Wire.Response>(pipe, token).ConfigureAwait(false);
        if (response.Version != Wire.Version)
            throw new TaskHostException("protocol_mismatch", $"Unsupported task host protocol {response.Version}.");
        if (response.ErrorCode is not null)
            throw new TaskHostException(response.ErrorCode, response.ErrorMessage ?? response.ErrorCode);
        return response.Data.Deserialize<T>(Wire.Json)!;
    }
}
