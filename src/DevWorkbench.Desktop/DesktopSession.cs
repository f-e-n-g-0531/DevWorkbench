using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DevWorkbench.Client;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed class DesktopSession(HostProfile profile)
{
    internal TaskHostClient Client { get; } = new(profile);

    private string SelectionPath { get; } = Path.Combine(profile.DataRoot, "desktop-workspace-id.txt");
    private string WindowLayoutPath { get; } = Path.Combine(profile.DataRoot, "desktop-window-layout.json");
    private string UpdateChannelPath { get; } = Path.Combine(profile.DataRoot, "desktop-update-channel.txt");
    private string DiffLayoutPath { get; } = Path.Combine(profile.DataRoot, "desktop-diff-layout.txt");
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
            OperationLogError = $"无法读取本地操作日志。{error.Message}";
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
                    throw new IOException("日志文件正在使用。");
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
            OperationLogError = $"无法保存本地操作日志。{error.Message}";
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

    internal UpdateChannel ReadUpdateChannel()
    {
        try
        {
            return File.ReadAllText(UpdateChannelPath).Trim() == nameof(UpdateChannel.Preview)
                ? UpdateChannel.Preview : UpdateChannel.Release;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return UpdateChannel.Release;
        }
    }

    internal void RememberUpdateChannel(UpdateChannel channel) =>
        WritePreference(UpdateChannelPath, channel.ToString());

    internal string? ReadDiffLayout()
    {
        try
        {
            return File.ReadAllText(DiffLayoutPath).Trim();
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

    internal RepositoryAuthentication? ReadAuthentication(VcsRepository repository) =>
        ReadAuthenticationFile(AuthenticationPath(repository), "项目");

    internal RepositoryAuthentication? ReadDefaultAuthentication(RepositoryKind kind) =>
        ReadAuthenticationFile(DefaultAuthenticationPath(kind), "默认");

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
            throw new InvalidDataException($"无法读取{scope}认证配置，请重新保存。", error);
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
            throw new InvalidDataException("Windows 无法加密认证配置。", error);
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

    private string ReferenceExpansionPath(string repositoryKey)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(repositoryKey.ToUpperInvariant())));
        return Path.Combine(profile.DataRoot, $"desktop-reference-expansion-{key}.json");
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
