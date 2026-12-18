using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record DiffToolPreferences(int Context = 3, bool IgnoreWhitespace = false,
    bool ShowWhitespace = false, bool Wrap = false, bool FullContext = false, bool Focus = false);

internal sealed class RepositoryPreferences(HostProfile profile)
{
    internal const int DefaultRepositoryScanDepth = 1;
    private string DiffLayoutPath { get; } = Path.Combine(profile.DataRoot, "desktop-diff-layout.txt");
    private string DiffEncodingPath { get; } = Path.Combine(profile.DataRoot, "desktop-diff-encoding.txt");
    private string DiffToolsPath { get; } = Path.Combine(profile.DataRoot, "desktop-diff-tools.json");
    private string RepositoryTabSortPath(Guid workspaceId) => Path.Combine(profile.DataRoot, $"desktop-repository-sort-{workspaceId:N}.txt");
    private string RepositoryTabUsagePath(Guid workspaceId) => Path.Combine(profile.DataRoot, $"desktop-repository-usage-{workspaceId:N}.json");

    internal string ReadRepositoryTabSort(Guid workspaceId) => PreferenceFile.Read(RepositoryTabSortPath(workspaceId)) ?? "discovery";

    internal void RememberRepositoryTabSort(Guid workspaceId, string sort) => PreferenceFile.Write(RepositoryTabSortPath(workspaceId), sort);

    internal Dictionary<string, RepositoryTabUsage> ReadRepositoryTabUsage(Guid workspaceId)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, RepositoryTabUsage>>(File.ReadAllText(RepositoryTabUsagePath(workspaceId))) ?? new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    internal Dictionary<string, RepositoryTabUsage> RememberRepositoryTabUse(Guid workspaceId, string key)
    {
        var usage = ReadRepositoryTabUsage(workspaceId);
        usage.TryGetValue(key, out var current);
        usage[key] = new(DateTimeOffset.UtcNow, (current?.UseCount ?? 0) + 1);
        PreferenceFile.Write(RepositoryTabUsagePath(workspaceId), JsonSerializer.Serialize(usage));
        return usage;
    }

    internal string? ReadDiffLayout() => PreferenceFile.Read(DiffLayoutPath);

    internal DiffEncoding ReadDiffEncoding() => PreferenceFile.Read(DiffEncodingPath) switch
    {
        nameof(DiffEncoding.Utf8) => DiffEncoding.Utf8,
        nameof(DiffEncoding.Gbk) => DiffEncoding.Gbk,
        _ => DiffEncoding.Auto
    };

    internal void RememberDiffEncoding(DiffEncoding encoding) => PreferenceFile.Write(DiffEncodingPath, encoding.ToString());

    internal DiffToolPreferences ReadDiffTools()
    {
        try
        {
            return JsonSerializer.Deserialize<DiffToolPreferences>(File.ReadAllText(DiffToolsPath)) ?? new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    internal void RememberDiffTools(DiffToolPreferences preferences) =>
        PreferenceFile.Write(DiffToolsPath, JsonSerializer.Serialize(preferences));

    private string RepositoryScanDepthPath(Guid workspaceId) =>
        Path.Combine(profile.DataRoot, $"desktop-repository-scan-depth-{workspaceId:N}.txt");

    internal int ReadRepositoryScanDepth(Guid workspaceId) =>
        int.TryParse(PreferenceFile.Read(RepositoryScanDepthPath(workspaceId)), NumberStyles.None, CultureInfo.InvariantCulture, out var depth)
            ? depth : DefaultRepositoryScanDepth;

    internal void RememberRepositoryScanDepth(Guid workspaceId, int depth)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(depth);
        PreferenceFile.Write(RepositoryScanDepthPath(workspaceId), depth.ToString(CultureInfo.InvariantCulture));
    }

    internal void RememberDiffLayout(string layout) => PreferenceFile.Write(DiffLayoutPath, layout);

    private string RepositoryPath(Guid workspaceId) => Path.Combine(profile.DataRoot, $"desktop-repository-{workspaceId:N}.txt");

    internal string? ReadRepository(Guid workspaceId)
    {
        try
        {
            return File.ReadAllText(RepositoryPath(workspaceId));
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    internal void RememberRepository(Guid workspaceId, string key) =>
        PreferenceFile.Write(RepositoryPath(workspaceId), key);

    private string OpenedSubmodulesPath(Guid workspaceId) =>
        Path.Combine(profile.DataRoot, $"desktop-opened-submodules-{workspaceId:N}.json");

    internal string[] ReadOpenedSubmodules(Guid workspaceId)
    {
        try
        {
            return JsonSerializer.Deserialize<string[]>(File.ReadAllText(OpenedSubmodulesPath(workspaceId))) ?? [];
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return [];
        }
    }

    internal void RememberOpenedSubmodule(Guid workspaceId, string path)
    {
        using var mutex = new Mutex(false, $@"Local\{profile.PipeName}.DesktopOpenedSubmodules.{workspaceId:N}");
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(1)))
                throw new IOException(UiText.Get("仓库标签记录正在使用。"));
        }
        catch (AbandonedMutexException)
        {
            // The previous writer exited. The last atomic snapshot is still readable.
        }
        try
        {
            var paths = ReadOpenedSubmodules(workspaceId);
            if (!paths.Contains(path, StringComparer.OrdinalIgnoreCase))
                PreferenceFile.Write(OpenedSubmodulesPath(workspaceId), JsonSerializer.Serialize<string[]>([.. paths, path]));
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    internal Dictionary<string, bool> ReadReferenceExpansion(string repositoryKey)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, bool>>(File.ReadAllText(ReferenceExpansionPath(repositoryKey))) ?? new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    internal void RememberReferenceExpansion(string repositoryKey, Dictionary<string, bool> expansion) =>
        PreferenceFile.Write(ReferenceExpansionPath(repositoryKey), JsonSerializer.Serialize(expansion));

    internal BranchHistoryPreferences ReadBranchHistory(string repositoryKey)
    {
        try
        {
            return JsonSerializer.Deserialize<BranchHistoryPreferences>(File.ReadAllText(RepositoryPreferencePath(repositoryKey, "branch-history")))
                is { Pinned: not null, Hidden: not null } preferences ? preferences : new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    internal void RememberBranchHistory(string repositoryKey, BranchHistoryPreferences preferences) =>
        PreferenceFile.Write(RepositoryPreferencePath(repositoryKey, "branch-history"), JsonSerializer.Serialize(preferences));

    private string ReferenceExpansionPath(string repositoryKey) => RepositoryPreferencePath(repositoryKey, "reference-expansion");

    private string RepositoryPreferencePath(string repositoryKey, string setting)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(repositoryKey.ToUpperInvariant())));
        return Path.Combine(profile.DataRoot, $"desktop-{setting}-{key}.json");
    }
}

internal sealed record RepositoryTabUsage(DateTimeOffset LastUsed, int UseCount);
