using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("DevWorkbench.TaskHost")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("DevWorkbench.Client")]

namespace DevWorkbench.Core;

internal static class Wire
{
    internal const int Version = 1;
    internal const int MaxFrameLength = 1024 * 1024;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    internal sealed record Request(int Version, string Operation, JsonElement Data);
    internal sealed record Response(int Version, JsonElement Data, string? ErrorCode = null, string? ErrorMessage = null);
    internal sealed record IdRequest(Guid Id);
    internal sealed record OpenWorkspace(string Path);
    internal sealed record TaskPage(Guid WorkspaceId, long? BeforeSequence, int Limit);
    internal sealed record EvidencePage(Guid TaskId, Guid? AfterId, int Limit);
    internal sealed record CreateSnapshot(Guid Id, DiffSnapshotDefinition Definition, long Length);
    internal sealed record ReadFile(Guid Id, bool IncludeBody);

    internal static JsonElement Pack<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    internal static T Unpack<T>(JsonElement data) =>
        data.Deserialize<T>(Json) ?? throw new JsonException("A request or response value is required.");

    internal static async Task WriteAsync<T>(Stream stream, T value, CancellationToken token)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (payload.Length > MaxFrameLength)
            throw new InvalidDataException("IPC metadata frame exceeds 1 MiB.");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(payload, token).ConfigureAwait(false);
    }

    internal static async Task<T> ReadAsync<T>(Stream stream, CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxFrameLength)
            throw new InvalidDataException("Invalid IPC metadata frame length.");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(payload, Json) ?? throw new JsonException("Expected a JSON frame.");
    }

    internal static async Task CopyExactlyAsync(Stream source, Stream destination, long length, CancellationToken token)
    {
        if (length < 0)
            throw new InvalidDataException("Invalid IPC body length.");

        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            while (length > 0)
            {
                var count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(length, buffer.Length)), token)
                    .ConfigureAwait(false);
                if (count == 0)
                    throw new EndOfStreamException("Incomplete IPC body.");
                await destination.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                length -= count;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
