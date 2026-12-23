using System.Security.Cryptography;
using System.Text.Json;
using DevWorkbench.Core;

namespace DevWorkbench.TaskHost;

internal sealed class FileStore
{
    private readonly StateStore state;
    private readonly string directory;

    internal FileStore(StateStore state, string root)
    {
        this.state = state;
        directory = Path.Combine(root, "files");
        Directory.CreateDirectory(directory);
        var referenced = state.ReferencedFileIds();
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id))
                continue;
            if (Path.GetExtension(path) == ".partial" || (Path.GetExtension(path) == ".blob" && !referenced.Contains(id)))
                DeleteTemporaryFile(path);
        }
    }

    internal async Task<DiffSnapshotRecord> AddSnapshotAsync(Wire.CreateSnapshot request, Stream source, CancellationToken token)
    {
        var definition = JsonSerializer.Serialize(request.Definition, Wire.Json);
        var (fileId, length, hash) = await WriteAsync(source, request.Length, token).ConfigureAwait(false);
        var record = new DiffSnapshotRecord(request.Id, request.Definition, hash, length, DateTimeOffset.UtcNow);
        try
        {
            if (state.TryAddSnapshot(record, fileId, definition))
                return record;
        }
        catch
        {
            RemoveUnreferenced(fileId);
            throw;
        }

        DeleteTemporaryFile(BlobPath(fileId));
        var existing = state.GetSnapshot(request.Id)!;
        if (existing.DefinitionJson == definition && existing.Record.BodySha256 == hash && existing.Record.BodyLength == length)
            return existing.Record;

        throw new HostRequestException("snapshot_conflict", "The snapshot ID is already bound to another definition or body.");
    }

    internal async Task<EvidenceRecord> AddEvidenceAsync(
        Guid taskId, string kind, string name, Stream source, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(kind) || kind.Length > 64 || string.IsNullOrWhiteSpace(name) || name.Length > 512)
            throw new ArgumentException("Evidence kind and display name are required.");

        var (id, length, hash) = await WriteAsync(source, null, token).ConfigureAwait(false);
        var record = new EvidenceRecord(id, taskId, kind, name, hash, length, DateTimeOffset.UtcNow);
        try { state.AddEvidence(record); }
        catch
        {
            RemoveUnreferenced(id);
            throw;
        }
        return record;
    }

    private void RemoveUnreferenced(Guid id)
    {
        // If the transaction outcome is unknown, defer cleanup to startup reconciliation.
        try
        {
            if (!state.ReferencedFileIds().Contains(id)) DeleteTemporaryFile(BlobPath(id));
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { }
    }

    internal async Task<(FileIntegrity Integrity, FileStream? Body)> OpenVerifiedAsync(
        Guid fileId, long length, string hash, CancellationToken token)
    {
        FileStream? file = null;
        try
        {
            file = OpenBlob(BlobPath(fileId), FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length != length || await ComputeHashAsync(file, token).ConfigureAwait(false) != hash)
                return (FileIntegrity.HashMismatch, null);
            file.Position = 0;
            var verified = file;
            file = null;
            return (FileIntegrity.Verified, verified);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return (FileIntegrity.Missing, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (FileIntegrity.Unavailable, null);
        }
        finally
        {
            file?.Dispose();
        }
    }

    private async Task<(Guid Id, long Length, string Hash)> WriteAsync(
        Stream source, long? expectedLength, CancellationToken token)
    {
        var id = Guid.NewGuid();
        var partial = Path.Combine(directory, $"{id:N}.partial");
        try
        {
            long length;
            string hash;
            await using (var file = OpenBlob(partial, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                if (expectedLength is long count)
                    await Wire.CopyExactlyAsync(source, file, count, token, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                else
                    await source.CopyToAsync(file, token).ConfigureAwait(false);

                length = file.Length;
                file.Position = 0;
                hash = await ComputeHashAsync(file, token).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(partial, BlobPath(id));
            return (id, length, hash);
        }
        finally
        {
            DeleteTemporaryFile(partial);
        }
    }

    private static FileStream OpenBlob(string path, FileMode mode, FileAccess access, FileShare share) =>
        new(path, mode, access, share, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async Task<string> ComputeHashAsync(Stream source, CancellationToken token) =>
        Convert.ToHexString(await SHA256.HashDataAsync(source, token).ConfigureAwait(false)).ToLowerInvariant();

    private string BlobPath(Guid id) => Path.Combine(directory, $"{id:N}.blob");

    private static void DeleteTemporaryFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Unable to clean up '{path}': {error.Message}");
        }
    }
}
