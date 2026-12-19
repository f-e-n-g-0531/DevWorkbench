using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using DevWorkbench.Core;
using Microsoft.Win32.SafeHandles;

namespace DevWorkbench.Client;

/// <summary>
/// Owns the wire protocol and local pipe lifecycle used by <see cref="TaskHostClient"/>.
/// Keeping transport concerns here leaves the client as a small typed API and makes the
/// composition boundary explicit.
/// </summary>
internal sealed class TaskHostTransport(HostProfile profile)
{
    public async Task<HostInfo> ProbeAsync(CancellationToken token)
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

    public Task<HostInfo> PingAsync(CancellationToken token = default) =>
        CallAsync<HostInfo>(Wire.Operation.Ping, null, token);

    public async Task<DiffSnapshotRecord> CreateSnapshotAsync(Guid id, DiffSnapshotDefinition definition,
        Stream body, long length, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (body.CanSeek && body.Length - body.Position != length)
            throw new ArgumentException("The body length must match the remaining stream length.", nameof(length));

        using var pipe = await OpenRequestAsync(Wire.Operation.SnapshotCreate,
            new Wire.CreateSnapshot(id, definition, length), token).ConfigureAwait(false);
        await ReadResponseAsync<bool>(pipe, token).ConfigureAwait(false);
        await Wire.CopyExactlyAsync(body, pipe, length, token).ConfigureAwait(false);
        return await ReadResponseAsync<DiffSnapshotRecord>(pipe, token).ConfigureAwait(false);
    }

    public Task<SnapshotReadResult?> ReadSnapshotAsync(Guid id, Stream? destination, CancellationToken token) =>
        ReadFileAsync<SnapshotReadResult>(Wire.Operation.SnapshotRead, id, destination,
            static result => result.Integrity == FileIntegrity.Verified ? result.Snapshot.BodyLength : null, token);

    public Task<EvidenceReadResult?> ReadEvidenceAsync(Guid id, Stream? destination, CancellationToken token) =>
        ReadFileAsync<EvidenceReadResult>(Wire.Operation.EvidenceRead, id, destination,
            static result => result.Integrity == FileIntegrity.Verified ? result.Evidence.Length : null, token);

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

    public async Task<T> CallAsync<T>(string operation, object? data, CancellationToken token)
    {
        using var pipe = await OpenRequestAsync(operation, data, token).ConfigureAwait(false);
        return await ReadResponseAsync<T>(pipe, token).ConfigureAwait(false);
    }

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
        var pipe = new NamedPipeClientStream(".", profile.PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous, System.Security.Principal.TokenImpersonationLevel.Identification);
        try
        {
            await pipe.ConnectAsync(2000, token).ConfigureAwait(false);
            PipeOwner.Verify(pipe, profile.UserSid);
            return pipe;
        }
        catch
        {
            pipe.Dispose();
            throw;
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
