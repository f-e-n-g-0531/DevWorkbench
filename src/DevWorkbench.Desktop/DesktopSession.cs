using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DevWorkbench.Client;
using DevWorkbench.Core;

[assembly: InternalsVisibleTo("DevWorkbench.DesktopSecurityTests")]

namespace DevWorkbench.Desktop;

internal sealed class DesktopSession(HostProfile profile)
{
    internal const int DefaultRepositoryScanDepth = 1;
    internal TaskHostClient Client { get; } = new(profile);
    internal Dictionary<VcsRepository, CommitDraft> CommitDrafts { get; } = new();

    private string SelectionPath { get; } = Path.Combine(profile.DataRoot, "desktop-workspace-id.txt");
    private string WindowLayoutPath { get; } = Path.Combine(profile.DataRoot, "desktop-window-layout.json");
    private string UpdateChannelPath { get; } = Path.Combine(profile.DataRoot, "desktop-update-channel.txt");
    private string DiffLayoutPath { get; } = Path.Combine(profile.DataRoot, "desktop-diff-layout.txt");
    private string DiffEncodingPath { get; } = Path.Combine(profile.DataRoot, "desktop-diff-encoding.txt");
    private string RepositoryScanDepthPath { get; } = Path.Combine(profile.DataRoot, "desktop-repository-scan-depth.txt");
    private string ThemePath { get; } = Path.Combine(profile.DataRoot, "desktop-theme.txt");
    private string LanguagePath { get; } = Path.Combine(profile.DataRoot, "desktop-language.txt");
    private string AiReviewPath { get; } = Path.Combine(profile.DataRoot, "desktop-ai-review.dat");
    private string CodeReportHistoryPath(Guid workspaceId) => Path.Combine(profile.DataRoot, "code-reports", workspaceId.ToString("N"));

    internal void SaveCodeReport(Guid workspaceId, string markdown)
    {
        var directory = CodeReportHistoryPath(workspaceId);
        Directory.CreateDirectory(directory);
        WritePreference(Path.Combine(directory, $"release-report-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.md"), markdown);
    }

    internal FileInfo[] ReadCodeReportHistory(Guid workspaceId)
    {
        var directory = new DirectoryInfo(CodeReportHistoryPath(workspaceId));
        return directory.Exists ? directory.EnumerateFiles("release-report-*.md")
            .Where(file => !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .OrderByDescending(file => file.Name, StringComparer.Ordinal).Take(10).ToArray() : [];
    }
    private static readonly JsonSerializerOptions LayoutJson = new() { RespectRequiredConstructorParameters = true };
    private const int OperationLogCapacity = 500;
    private readonly List<VcsOperationEntry> _pendingOperations = [];
    private string OperationLogPath { get; } = Path.Combine(profile.DataRoot, "desktop-vcs-operations.json");
    private string OperationLogMutex { get; } = $@"Local\{profile.PipeName}.DesktopVcsOperations";
    private static readonly Regex UrlUserInfo = new(@"(\b[a-z][a-z\d+.-]*://)[^/\s?#]+@", RegexOptions.IgnoreCase);

    internal event Action? VcsOperationsChanged;
    internal string? OperationLogError { get; private set; }

    internal VcsOperationEntry[] ReadVcsOperations()
    {
        try
        {
            return ReadOperationFile().Concat(_pendingOperations)
                .OrderByDescending(entry => entry.Time).Take(OperationLogCapacity).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            OperationLogError = UiText.Format("无法读取本地操作日志。{0}", error.Message);
            return _pendingOperations.AsEnumerable().Reverse().ToArray();
        }
    }

    internal void RecordVcsOperation(VcsRepository? repository, string operation, VcsOperationResult result, string message)
    {
        message = UrlUserInfo.Replace(message, "$1");
        if (message.Length > 4096)
            message = string.Concat(message.AsSpan(0, 4096), "…");
        _pendingOperations.Add(new(DateTimeOffset.Now, repository?.Label ?? "—", repository?.Path ?? "",
            operation, result, message));
        if (_pendingOperations.Count > OperationLogCapacity)
            _pendingOperations.RemoveAt(0);

        try
        {
            using var mutex = new Mutex(false, OperationLogMutex);
            try
            {
                if (!mutex.WaitOne(TimeSpan.FromSeconds(1)))
                    throw new IOException(UiText.Get("日志文件正在使用。"));
            }
            catch (AbandonedMutexException)
            {
                // The previous owner exited. The last atomic snapshot is still readable.
            }
            try
            {
                var entries = ReadOperationFile().Concat(_pendingOperations)
                    .OrderBy(entry => entry.Time).TakeLast(OperationLogCapacity).ToArray();
                WritePreference(OperationLogPath, JsonSerializer.Serialize(entries));
                _pendingOperations.Clear();
                OperationLogError = null;
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            OperationLogError = UiText.Format("无法保存本地操作日志。{0}", error.Message);
        }
        VcsOperationsChanged?.Invoke();
    }

    private VcsOperationEntry[] ReadOperationFile()
    {
        try
        {
            return JsonSerializer.Deserialize<VcsOperationEntry[]>(File.ReadAllText(OperationLogPath)) ?? [];
        }
        catch (FileNotFoundException)
        {
            return [];
        }
    }

    internal WindowLayout? ReadWindowLayout()
    {
        try
        {
            return JsonSerializer.Deserialize<WindowLayout>(File.ReadAllText(WindowLayoutPath), LayoutJson);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal void RememberWindowLayout(WindowLayout layout) =>
        WritePreference(WindowLayoutPath, JsonSerializer.Serialize(layout, LayoutJson));

    internal UpdateChannel ReadUpdateChannel() =>
        ReadPreference(UpdateChannelPath) == nameof(UpdateChannel.Preview) ? UpdateChannel.Preview : UpdateChannel.Release;

    internal void RememberUpdateChannel(UpdateChannel channel) =>
        WritePreference(UpdateChannelPath, channel.ToString());

    internal DesktopTheme ReadTheme() =>
        ReadPreference(ThemePath) == nameof(DesktopTheme.Light) ? DesktopTheme.Light : DesktopTheme.Dark;

    internal void RememberTheme(DesktopTheme theme) => WritePreference(ThemePath, theme.ToString());

    internal string ReadLanguage() => ReadPreference(LanguagePath) == UiText.English ? UiText.English : UiText.Chinese;

    internal void RememberLanguage(string language) => WritePreference(LanguagePath, language);

    internal AiReviewSettings ReadAiReviewSettings()
    {
        byte[]? encrypted = null;
        byte[]? plaintext = null;
        try
        {
            try
            {
                encrypted = Convert.FromBase64String(File.ReadAllText(AiReviewPath));
            }
            catch (FormatException error)
            {
                throw DamagedAiReviewConfiguration(error);
            }

            try
            {
                plaintext = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            }
            catch (CryptographicException error)
            {
                throw DamagedAiReviewConfiguration(error);
            }

            try
            {
                return JsonSerializer.Deserialize<AiReviewSettings>(plaintext)
                    ?? throw DamagedAiReviewConfiguration(null);
            }
            catch (JsonException error)
            {
                throw DamagedAiReviewConfiguration(error);
            }
        }
        catch (FileNotFoundException)
        {
            return new();
        }
        finally
        {
            if (encrypted is not null)
                CryptographicOperations.ZeroMemory(encrypted);
            if (plaintext is not null)
                CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static InvalidDataException DamagedAiReviewConfiguration(Exception? error) =>
        new(UiText.Get("AI 审查配置损坏或无法解密，请重新配置。"), error);

    internal void RememberAiReviewSettings(AiReviewSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(settings);
        byte[]? encrypted = null;
        try
        {
            encrypted = ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser);
            WritePreference(AiReviewPath, Convert.ToBase64String(encrypted));
        }
        finally
        {
            if (encrypted is not null)
                CryptographicOperations.ZeroMemory(encrypted);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    internal string? ReadDiffLayout() => ReadPreference(DiffLayoutPath);

    internal DiffEncoding ReadDiffEncoding() => ReadPreference(DiffEncodingPath) switch
    {
        nameof(DiffEncoding.Utf8) => DiffEncoding.Utf8,
        nameof(DiffEncoding.Gbk) => DiffEncoding.Gbk,
        _ => DiffEncoding.Auto
    };

    internal void RememberDiffEncoding(DiffEncoding encoding) => WritePreference(DiffEncodingPath, encoding.ToString());

    internal int ReadRepositoryScanDepth() =>
        int.TryParse(ReadPreference(RepositoryScanDepthPath), NumberStyles.None, CultureInfo.InvariantCulture, out var depth)
            ? depth : DefaultRepositoryScanDepth;

    internal void RememberRepositoryScanDepth(int depth) =>
        WritePreference(RepositoryScanDepthPath, depth.ToString(CultureInfo.InvariantCulture));

    private static string? ReadPreference(string path)
    {
        try
        {
            return File.ReadAllText(path).Trim();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal void RememberDiffLayout(string layout) => WritePreference(DiffLayoutPath, layout);

    private static string HostExecutable => Path.Combine(AppContext.BaseDirectory, "host", "DevWorkbench.TaskHost.exe");

    internal Task<HostInfo> ConnectAsync(CancellationToken token) =>
        Client.ConnectOrStartAsync(HostExecutable, TimeSpan.FromSeconds(10), token);

    internal Task ShutdownHostAsync(CancellationToken token) =>
        Client.ShutdownInstalledHostAsync(HostExecutable, token);

    internal Guid? ReadSelection()
    {
        try
        {
            return Guid.TryParse(File.ReadAllText(SelectionPath), out var id) ? id : null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    internal void RememberSelection(Guid id)
        => WritePreference(SelectionPath, id.ToString("D"));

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
        WritePreference(RepositoryPath(workspaceId), key);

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
                WritePreference(OpenedSubmodulesPath(workspaceId), JsonSerializer.Serialize<string[]>([.. paths, path]));
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    internal RepositoryAuthentication? ReadAuthentication(VcsRepository repository) =>
        ReadAuthenticationFile(AuthenticationPath(repository), UiText.Get("项目"));

    internal RepositoryAuthentication? ReadDefaultAuthentication(RepositoryKind kind) =>
        ReadAuthenticationFile(DefaultAuthenticationPath(kind), UiText.Get("默认"));

    internal RepositoryAuthentication? ResolveAuthentication(VcsRepository repository) =>
        ReadAuthentication(repository) ?? ReadDefaultAuthentication(repository.Kind);

    internal void RememberAuthentication(VcsRepository repository, RepositoryAuthentication? authentication) =>
        WriteAuthenticationFile(AuthenticationPath(repository), authentication);

    internal void RememberDefaultAuthentication(RepositoryKind kind, RepositoryAuthentication? authentication) =>
        WriteAuthenticationFile(DefaultAuthenticationPath(kind), authentication);

    private static RepositoryAuthentication? ReadAuthenticationFile(string path, string scope)
    {
        try
        {
            var encrypted = Convert.FromBase64String(File.ReadAllText(path));
            var plaintext = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            try
            {
                return JsonSerializer.Deserialize<RepositoryAuthentication>(plaintext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (Exception error) when (error is FormatException or CryptographicException or JsonException)
        {
            throw new InvalidDataException(UiText.Format("无法读取{0}认证配置，请重新保存。", scope), error);
        }
    }

    private void WriteAuthenticationFile(string path, RepositoryAuthentication? authentication)
    {
        if (authentication is null)
        {
            File.Delete(path);
            return;
        }

        var plaintext = JsonSerializer.SerializeToUtf8Bytes(authentication);
        try
        {
            var encrypted = ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser);
            WritePreference(path, Convert.ToBase64String(encrypted));
        }
        catch (CryptographicException error)
        {
            throw new InvalidDataException(UiText.Get("Windows 无法加密认证配置。"), error);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private string AuthenticationPath(VcsRepository repository)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository.Path));
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{repository.Kind}\n{path.ToUpperInvariant()}")));
        return Path.Combine(profile.DataRoot, $"desktop-repository-auth-{key}.dat");
    }

    private string DefaultAuthenticationPath(RepositoryKind kind) =>
        Path.Combine(profile.DataRoot, $"desktop-default-auth-{kind}.dat");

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
        WritePreference(ReferenceExpansionPath(repositoryKey), JsonSerializer.Serialize(expansion));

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
        WritePreference(RepositoryPreferencePath(repositoryKey, "branch-history"), JsonSerializer.Serialize(preferences));

    private string ReferenceExpansionPath(string repositoryKey) => RepositoryPreferencePath(repositoryKey, "reference-expansion");

    private string RepositoryPreferencePath(string repositoryKey, string setting)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(repositoryKey.ToUpperInvariant())));
        return Path.Combine(profile.DataRoot, $"desktop-{setting}-{key}.json");
    }

    private void WritePreference(string path, string value)
    {
        var temporary = Path.Combine(profile.DataRoot, $"desktop-selection-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, value);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
