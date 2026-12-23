using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed class VcsOperationLog(HostProfile profile)
{
    private const int OperationLogCapacity = 500;
    private readonly List<VcsOperationEntry> _pendingOperations = [];
    private string OperationLogPath { get; } = Path.Combine(profile.DataRoot, "desktop-vcs-operations.json");
    private string OperationLogMutex { get; } = $@"Local\{profile.PipeName}.DesktopVcsOperations";
    private static readonly Regex UrlUserInfo = new(@"(\b[a-z][a-z\d+.-]*://)[^/\s?#]+@", RegexOptions.IgnoreCase);

    internal event Action? Changed;
    internal event Action<VcsOperationEntry>? Recorded;
    internal string? Error { get; private set; }

    internal VcsOperationEntry[] Read()
    {
        try
        {
            return ReadOperationFile().Concat(_pendingOperations)
                .OrderByDescending(entry => entry.Time).Take(OperationLogCapacity).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Error = UiText.Format("无法读取本地操作日志。{0}", error.Message);
            return _pendingOperations.AsEnumerable().Reverse().ToArray();
        }
    }

    internal void Record(VcsRepository? repository, string operation, VcsOperationResult result, string message)
    {
        var entry = new VcsOperationEntry(DateTimeOffset.Now, repository?.Label ?? "—", repository?.Path ?? "",
            operation, result, DisplayMessage(message));
        _pendingOperations.Add(entry);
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
                PreferenceFile.Write(OperationLogPath, JsonSerializer.Serialize(entries));
                _pendingOperations.Clear();
                Error = null;
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Error = UiText.Format("无法保存本地操作日志。{0}", error.Message);
        }
        Recorded?.Invoke(entry);
        Changed?.Invoke();
    }

    internal static string DisplayMessage(string message)
    {
        message = UrlUserInfo.Replace(message, "$1");
        return message.Length > 4096 ? string.Concat(message.AsSpan(0, 4096), "…") : message;
    }

    private VcsOperationEntry[] ReadOperationFile()
    {
        try
        {
            return JsonSerializer.Deserialize<VcsOperationEntry?[]>(File.ReadAllText(OperationLogPath))?.OfType<VcsOperationEntry>().ToArray() ?? [];
        }
        catch (FileNotFoundException)
        {
            return [];
        }
    }
}
