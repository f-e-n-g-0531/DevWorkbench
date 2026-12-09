using System.IO.Pipes;
using System.Text.Json;
using DevWorkbench.Core;

namespace DevWorkbench.TaskHost;

internal sealed class HostServer(HostProfile profile, StateStore state, WorkspaceService workspaces, FileStore files,
    TaskQueue queue, HostInfo info, CancellationTokenSource stop)
{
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
                case "snapshot.create":
                    var create = Wire.Unpack<Wire.CreateSnapshot>(request.Data);
                    SnapshotValidation.Validate(create);
                    if (JsonSerializer.SerializeToUtf8Bytes(create.Definition, Wire.Json).Length > 512 * 1024)
                        throw new ArgumentException("Snapshot metadata exceeds 512 KiB.");
                    await ReplyAsync(pipe, true, token).ConfigureAwait(false);
                    var snapshot = await files.AddSnapshotAsync(create, pipe, token).ConfigureAwait(false);
                    await ReplyAsync(pipe, snapshot, token).ConfigureAwait(false);
                    return;
                case "snapshot.read":
                    await ReadSnapshotAsync(pipe, Wire.Unpack<Wire.ReadFile>(request.Data), token).ConfigureAwait(false);
                    return;
                case "evidence.read":
                    await ReadEvidenceAsync(pipe, Wire.Unpack<Wire.ReadFile>(request.Data), token).ConfigureAwait(false);
                    return;
                case "shutdown":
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
        "ping" => info,
        "workspace.open" => workspaces.Open(Wire.Unpack<Wire.OpenWorkspace>(request.Data).Path),
        "workspace.reopen" => workspaces.Reopen(ReadId(request)),
        "workspace.recent" => workspaces.Recent(),
        "task.submit" => queue.Submit(Wire.Unpack<SubmitTaskRequest>(request.Data)),
        "task.get" => state.GetTask(ReadId(request)),
        "task.list" => ListTasks(Wire.Unpack<Wire.TaskPage>(request.Data)),
        "task.cancel" => queue.Cancel(ReadId(request)),
        "evidence.list" => ListEvidence(Wire.Unpack<Wire.EvidencePage>(request.Data)),
        "snapshot.get" => state.GetSnapshot(ReadId(request))?.Record,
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

    private async Task ReadSnapshotAsync(Stream pipe, Wire.ReadFile request, CancellationToken token)
    {
        var row = state.GetSnapshot(request.Id);
        if (row is null)
        {
            await ReplyAsync<SnapshotReadResult?>(pipe, null, token).ConfigureAwait(false);
            return;
        }
        var record = row.Record;
        var (integrity, body) = await files.OpenVerifiedAsync(row.FileId, record.BodyLength, record.BodySha256, token)
            .ConfigureAwait(false);
        using (body)
        {
            await ReplyAsync(pipe, new SnapshotReadResult(record, integrity), token).ConfigureAwait(false);
            if (request.IncludeBody && body is not null)
                await Wire.CopyExactlyAsync(body, pipe, record.BodyLength, token).ConfigureAwait(false);
        }
    }

    private async Task ReadEvidenceAsync(Stream pipe, Wire.ReadFile request, CancellationToken token)
    {
        var record = state.GetEvidence(request.Id);
        if (record is null)
        {
            await ReplyAsync<EvidenceReadResult?>(pipe, null, token).ConfigureAwait(false);
            return;
        }
        var (integrity, body) = await files.OpenVerifiedAsync(record.Id, record.Length, record.Sha256, token)
            .ConfigureAwait(false);
        using (body)
        {
            await ReplyAsync(pipe, new EvidenceReadResult(record, integrity), token).ConfigureAwait(false);
            if (request.IncludeBody && body is not null)
                await Wire.CopyExactlyAsync(body, pipe, record.Length, token).ConfigureAwait(false);
        }
    }

    private static Guid ReadId(Wire.Request request) => Wire.Unpack<Wire.IdRequest>(request.Data).Id;
    private static Task ReplyAsync<T>(Stream pipe, T data, CancellationToken token) =>
        Wire.WriteAsync(pipe, new Wire.Response(Wire.Version, Wire.Pack(data)), token);
}
