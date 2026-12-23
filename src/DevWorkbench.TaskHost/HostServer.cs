using System.IO.Pipes;
using System.Text.Json;
using DevWorkbench.Core;

namespace DevWorkbench.TaskHost;

internal sealed class HostServer(HostProfile profile, StateStore state, WorkspaceService workspaces, FileStore files,
    TaskQueue queue, HostInfo info, CancellationTokenSource stop)
{
    private readonly SemaphoreSlim _uploads = new(12, 12);

    internal async Task ServeAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            using var pipe = LocalPipe.Listen(profile);
            await pipe.WaitForConnectionAsync(stop.Token).ConfigureAwait(false);
            await HandleAsync(pipe).ConfigureAwait(false);
        }
    }

    private async Task HandleAsync(Stream pipe)
    {
        var shutdown = false;
        try
        {
            // A client that connects without sending a request cannot exhaust listeners indefinitely.
            using var header = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            header.CancelAfter(TimeSpan.FromSeconds(10));
            var request = await Wire.ReadAsync<Wire.Request>(pipe, header.Token).ConfigureAwait(false);
            if (request.Version != Wire.Version)
                throw new HostRequestException("protocol_mismatch", $"Use task host protocol {Wire.Version}.");
            var token = stop.Token;

            switch (request.Operation)
            {
                case Wire.Operation.SnapshotCreate:
                    var create = Wire.Unpack<Wire.CreateSnapshot>(request.Data);
                    SnapshotValidation.Validate(create);
                    if (JsonSerializer.SerializeToUtf8Bytes(create.Definition, Wire.Json).Length > 512 * 1024)
                        throw new ArgumentException("Snapshot metadata exceeds 512 KiB.");
                    if (!_uploads.Wait(0))
                        throw new HostRequestException("host_busy", "Too many concurrent uploads. Retry later.");
                    try
                    {
                        await ReplyAsync(pipe, true, token).ConfigureAwait(false);
                        var snapshot = await files.AddSnapshotAsync(create, pipe, token).ConfigureAwait(false);
                        await ReplyAsync(pipe, snapshot, token).ConfigureAwait(false);
                    }
                    finally { _uploads.Release(); }
                    return;
                case Wire.Operation.SnapshotRead:
                    await ReadSnapshotAsync(pipe, Wire.Unpack<Wire.ReadFile>(request.Data), token).ConfigureAwait(false);
                    return;
                case Wire.Operation.EvidenceRead:
                    await ReadEvidenceAsync(pipe, Wire.Unpack<Wire.ReadFile>(request.Data), token).ConfigureAwait(false);
                    return;
                case Wire.Operation.Shutdown:
                    queue.BeginShutdown();
                    shutdown = true;
                    await ReplyAsync(pipe, true, token).ConfigureAwait(false);
                    return;
                default:
                    await ReplyAsync(pipe, Dispatch(request), token).ConfigureAwait(false);
                    return;
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException)
        {
            // An abandoned connection does not roll back a committed operation.
        }
        catch (Exception error)
        {
            var (code, message) = error switch
            {
                HostRequestException response => (response.Code, response.Message),
                ArgumentException or JsonException => ("invalid_request", error.Message),
                _ => ("host_error", "The task host could not complete the request.")
            };
            if (code == "host_error")
                Console.Error.WriteLine(error);
            try
            {
                await Wire.WriteAsync(pipe, new Wire.Response(Wire.Version, Wire.Pack<object?>(null), code, message),
                    stop.Token).ConfigureAwait(false);
            }
            catch (Exception disconnected) when (disconnected is IOException or OperationCanceledException)
            {
            }
        }
        finally
        {
            if (shutdown)
            {
                // Closing the listener set must follow the acknowledgement. Windows can discard unread data
                // when a server closes; the caller can also infer completion by probing the endpoint again.
                stop.Cancel();
            }
        }
    }

    private object? Dispatch(Wire.Request request) => request.Operation switch
    {
        Wire.Operation.Ping => info,
        Wire.Operation.WorkspaceOpen => workspaces.Open(Wire.Unpack<Wire.OpenWorkspace>(request.Data).Path),
        Wire.Operation.WorkspaceReopen => workspaces.Reopen(ReadId(request)),
        Wire.Operation.WorkspaceInspect => workspaces.Inspect(ReadId(request)),
        Wire.Operation.WorkspaceRecent => workspaces.Recent(),
        Wire.Operation.TaskSubmit => queue.Submit(Wire.Unpack<SubmitTaskRequest>(request.Data)),
        Wire.Operation.TaskGet => state.GetTask(ReadId(request)),
        Wire.Operation.TaskList => ListTasks(Wire.Unpack<Wire.TaskPage>(request.Data)),
        Wire.Operation.TaskCancel => queue.Cancel(ReadId(request)),
        Wire.Operation.EvidenceList => ListEvidence(Wire.Unpack<Wire.EvidencePage>(request.Data)),
        Wire.Operation.SnapshotGet => state.GetSnapshot(ReadId(request))?.Record,
        _ => throw new HostRequestException("unknown_operation", "Unsupported task host operation.")
    };

    private WorkTaskRecord[] ListTasks(Wire.TaskPage page)
    {
        ValidateLimit(page.Limit);
        return state.ListTasks(page);
    }

    private EvidenceRecord[] ListEvidence(Wire.EvidencePage page)
    {
        ValidateLimit(page.Limit);
        return state.ListEvidence(page);
    }

    private static void ValidateLimit(int limit)
    {
        if (limit is < 1 or > 50)
            throw new ArgumentException("Page size must be between 1 and 50.");
    }

    private Task ReadSnapshotAsync(Stream pipe, Wire.ReadFile request, CancellationToken token)
    {
        var row = state.GetSnapshot(request.Id);
        if (row is null)
            return ReplyAsync<SnapshotReadResult?>(pipe, null, token);
        var record = row.Record;
        return SendFileAsync(pipe, request.IncludeBody, row.FileId, record.BodyLength, record.BodySha256,
            integrity => new SnapshotReadResult(record, integrity), token);
    }

    private Task ReadEvidenceAsync(Stream pipe, Wire.ReadFile request, CancellationToken token)
    {
        var record = state.GetEvidence(request.Id);
        if (record is null)
            return ReplyAsync<EvidenceReadResult?>(pipe, null, token);
        return SendFileAsync(pipe, request.IncludeBody, record.Id, record.Length, record.Sha256,
            integrity => new EvidenceReadResult(record, integrity), token);
    }

    private async Task SendFileAsync<T>(Stream pipe, bool includeBody, Guid id, long length, string hash,
        Func<FileIntegrity, T> result, CancellationToken token)
    {
        var (integrity, body) = await files.OpenVerifiedAsync(id, length, hash, token).ConfigureAwait(false);
        using (body)
        {
            await ReplyAsync(pipe, result(integrity), token).ConfigureAwait(false);
            if (includeBody && body is not null)
                await Wire.CopyExactlyAsync(body, pipe, length, token).ConfigureAwait(false);
        }
    }

    private static Guid ReadId(Wire.Request request) => Wire.Unpack<Wire.IdRequest>(request.Data).Id;
    private static Task ReplyAsync<T>(Stream pipe, T data, CancellationToken token) =>
        Wire.WriteAsync(pipe, new Wire.Response(Wire.Version, Wire.Pack(data)), token);
}
