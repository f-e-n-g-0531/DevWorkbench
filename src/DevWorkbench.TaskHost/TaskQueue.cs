using System.Text.Json;
using System.Threading.Channels;
using DevWorkbench.Core;

namespace DevWorkbench.TaskHost;

internal sealed class TaskQueue(
    StateStore state, WorkspaceService workspaces, FileStore files, IReadOnlyDictionary<string, IWorkTaskHandler> handlers)
{
    private readonly object gate = new();
    private readonly Channel<bool> wake = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private ActiveTask? active;
    private bool closing;

    internal WorkTaskRecord Submit(SubmitTaskRequest request)
    {
        if (request.Id == Guid.Empty || request.WorkspaceId == Guid.Empty || string.IsNullOrWhiteSpace(request.Kind)
            || request.Kind.Length > 64 || request.InputJson?.Length > 1024)
            throw new ArgumentException("Task and workspace IDs, a kind, and at most 1024 characters of JSON input are supported.");
        if (request.InputJson is not null)
            using (JsonDocument.Parse(request.InputJson)) { }

        // An identical request resolves by ID even when the workspace or handler has since become unavailable.
        lock (gate)
        {
            if (state.GetTask(request.Id) is { } existing)
                return MatchRequest(existing, request);
        }

        if (!handlers.ContainsKey(request.Kind))
            throw new HostRequestException("task_kind_unavailable", $"Task kind '{request.Kind}' is unavailable.");
        if (workspaces.Inspect(request.WorkspaceId)?.Availability != WorkspaceAvailability.Available)
            throw new HostRequestException("workspace_unavailable", "The task workspace is unavailable.");
        if (request.SnapshotId is Guid snapshotId && state.GetSnapshot(snapshotId) is null)
            throw new HostRequestException("snapshot_not_found", "The selected snapshot does not exist.");

        lock (gate)
        {
            if (state.GetTask(request.Id) is { } existing)
                return MatchRequest(existing, request);
            if (closing)
                throw new HostRequestException("host_closing", "The task host is closing.");

            var task = state.InsertTask(request);
            wake.Writer.TryWrite(true);
            return task;
        }
    }

    private static WorkTaskRecord MatchRequest(WorkTaskRecord existing, SubmitTaskRequest request)
    {
        if (existing.WorkspaceId != request.WorkspaceId || existing.Kind != request.Kind
            || existing.SnapshotId != request.SnapshotId || existing.InputJson != request.InputJson)
            throw new HostRequestException("task_conflict", "The task ID is already bound to a different request.");
        return existing;
    }

    internal WorkTaskRecord? Cancel(Guid id)
    {
        lock (gate)
        {
            var task = state.GetTask(id);
            if (task?.Status == WorkTaskStatus.Queued)
                return state.Finish(id, WorkTaskStatus.Cancelled);
            if (task?.Status == WorkTaskStatus.Running)
            {
                var running = active ?? throw new InvalidOperationException("Missing active worker.");
                task = state.MarkStopping(task);
                running.CancelCallbacks = running.Cancellation.CancelAsync();
            }
            return task;
        }
    }

    internal void BeginShutdown()
    {
        lock (gate)
        {
            if (state.HasPendingTasks())
                throw new HostRequestException("host_busy", "The task host has queued or active tasks.");
            closing = true;
        }
    }

    internal async Task RunAsync(CancellationToken stop)
    {
        while (await wake.Reader.WaitToReadAsync(stop).ConfigureAwait(false))
        {
            wake.Reader.TryRead(out _);
            while (!stop.IsCancellationRequested)
            {
                ActiveTask next;
                lock (gate)
                {
                    var task = state.StartNextTask();
                    if (task is null)
                        break;
                    next = active = new ActiveTask(task);
                }

                using (next.Cancellation)
                {
                    var (status, error) = await RunTaskAsync(next).ConfigureAwait(false);
                    lock (gate)
                    {
                        state.Finish(next.Record.Id, status, error);
                        active = null;
                    }
                    try
                    {
                        await next.CancelCallbacks.ConfigureAwait(false);
                    }
                    catch (Exception callbackError)
                    {
                        Console.Error.WriteLine(callbackError);
                    }
                }
            }
        }
    }

    private async Task<(WorkTaskStatus Status, string? Error)> RunTaskAsync(ActiveTask execution)
    {
        var task = execution.Record;
        var token = execution.Cancellation.Token;
        FileStream? body = null;
        try
        {
            token.ThrowIfCancellationRequested();
            var workspace = workspaces.Inspect(task.WorkspaceId);
            if (workspace?.Availability != WorkspaceAvailability.Available)
                throw new InvalidOperationException("The task workspace became unavailable.");

            WorkTaskSnapshot? input = null;
            if (task.SnapshotId is Guid id)
            {
                var snapshot = state.GetSnapshot(id) ?? throw new InvalidOperationException("The referenced snapshot is missing.");
                var (integrity, stream) = await files.OpenVerifiedAsync(snapshot.FileId, snapshot.Record.BodyLength,
                    snapshot.Record.BodySha256, token).ConfigureAwait(false);
                body = stream;
                if (integrity != FileIntegrity.Verified)
                    throw new InvalidOperationException($"Snapshot {id} failed verification ({integrity}).");
                input = new WorkTaskSnapshot(snapshot.Record, body!);
            }

            token.ThrowIfCancellationRequested();
            var context = new WorkTaskContext(state, files, task, workspace, input);
            await handlers[task.Kind].RunAsync(context, token).ConfigureAwait(false);
            return (WorkTaskStatus.Succeeded, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return (WorkTaskStatus.Cancelled, null);
        }
        catch (Exception error)
        {
            var message = error.Message;
            return (WorkTaskStatus.Failed, message[..Math.Min(message.Length, 512)]);
        }
        finally
        {
            body?.Dispose();
        }
    }

    private sealed class ActiveTask(WorkTaskRecord record)
    {
        internal WorkTaskRecord Record { get; } = record;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal Task CancelCallbacks { get; set; } = Task.CompletedTask;
    }
}
