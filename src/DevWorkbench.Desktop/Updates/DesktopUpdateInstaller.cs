using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Windows;
using System.Security.Cryptography;
using System.Text;
using DevWorkbench.Client;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed class DesktopUpdateInstaller(string installDirectory, Guid id)
{
    private const string ManifestVariable = "DEVWORKBENCH_UPDATE_MANIFEST";
    private const string ReadyVariable = "DEVWORKBENCH_UPDATE_READY";
    private string? _manifest;
    private const string Launcher = "DevWorkbench.exe";
    private const string WorkerVariable = "DEVWORKBENCH_UPDATE_WORKER";
    private static readonly string HostExecutable = Path.Combine("host", "DevWorkbench.TaskHost.exe");
    private static readonly string[] WorkerFiles =
    [
        Launcher, "DevWorkbench.dll", "DevWorkbench.deps.json", "DevWorkbench.runtimeconfig.json",
        "DevWorkbench.Client.dll", "DevWorkbench.Core.dll"
    ];

    private readonly string _install = Path.GetFullPath(installDirectory);
    private string Stage => Path.Combine(_install, $".DevWorkbench-update-{id:N}");
    private string Payload => Path.Combine(Stage, "package");
    private string Backup => Path.Combine(Stage, "backup");
    private static string WorkerDirectory(Guid updateId) => Path.Combine(Path.GetTempPath(), $"DevWorkbench-update-{updateId:N}");

    internal static async Task<DesktopUpdateInstaller> PrepareAsync(DesktopRelease release, CancellationToken token)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, Launcher);
        if (!string.Equals(Environment.ProcessPath, executable, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(UiText.Format("请从安装目录启动 {0} 后更新。", Launcher));

        var update = new DesktopUpdateInstaller(AppContext.BaseDirectory, Guid.NewGuid());
        try
        {
            Directory.CreateDirectory(update.Stage);
            var zip = Path.Combine(update.Stage, release.PackageName);
            await DesktopUpdates.DownloadAsync(release, zip, token);
            await Task.Run(() => ZipFile.ExtractToDirectory(zip, update.Payload), token);
            foreach (var file in WorkerFiles.Append(HostExecutable))
            {
                if (!File.Exists(Path.Combine(update.Payload, file)))
                    throw new InvalidDataException(UiText.Format("更新包缺少 {0}。", file));
            }
            update.VerifyPackageArchitecture();
            if (ReadVersion(Path.Combine(update.Payload, Launcher)) != release.Version)
                throw new InvalidDataException(UiText.Get("更新包中的程序版本与发行版本不一致。"));
            update._manifest = await Task.Run(() => PackageDigest(update.Payload, token), token);
            File.Delete(zip);
            token.ThrowIfCancellationRequested();
            return update;
        }
        catch
        {
            update.Discard();
            throw;
        }
    }

    internal void Discard() => RemoveDirectory(Stage);

    internal void StartWorker(string dataRoot)
    {
        using var reservation = TryLockInstallation()
            ?? throw new IOException(UiText.Get("其他窗口正在更新此安装目录。"));
        var workerDirectory = WorkerDirectory(id);
        try
        {
            Directory.CreateDirectory(workerDirectory);
            foreach (var file in WorkerFiles)
                File.Copy(Path.Combine(_install, file), Path.Combine(workerDirectory, file));

            var start = new ProcessStartInfo(Path.Combine(workerDirectory, Launcher))
            {
                UseShellExecute = false,
                WorkingDirectory = workerDirectory
            };
            start.Environment[ManifestVariable] = _manifest ?? throw new InvalidOperationException();
            start.ArgumentList.Add("--apply-update");
            start.ArgumentList.Add(_install);
            start.ArgumentList.Add(id.ToString("N"));
            start.ArgumentList.Add(Environment.ProcessId.ToString());
            start.ArgumentList.Add(dataRoot);
            using var worker = Process.Start(start) ?? throw new InvalidOperationException(UiText.Get("无法启动更新程序。"));
        }
        catch
        {
            RemoveDirectory(workerDirectory);
            throw;
        }
    }

    internal async Task<int> ApplyAsync(int desktopId, string dataRoot)
    {
        var desktopExited = false;
        var rollbackFailed = false;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using (var desktop = FindProcess(desktopId))
            {
                if (desktop is not null)
                    await desktop.WaitForExitAsync(timeout.Token);
            }
            desktopExited = true;

            using var installationLock = await WaitForLockAsync(timeout.Token);
            var digest = Environment.GetEnvironmentVariable(ManifestVariable);
            Environment.SetEnvironmentVariable(ManifestVariable, null);
            if (digest is null || !string.Equals(digest, PackageDigest(Payload, timeout.Token), StringComparison.Ordinal))
                throw new InvalidDataException(UiText.Get("更新包文件已变化，请重新下载。"));

            var installedVersion = ReadVersion(Path.Combine(_install, Launcher));
            var targetVersion = ReadVersion(Path.Combine(Payload, Launcher));
            if (targetVersion is null || installedVersion is null || targetVersion.CompareTo(installedVersion) <= 0)
                throw new InvalidDataException(UiText.Get("当前安装已变更，此更新包无法应用。"));

            VerifyPackageArchitecture();
            EnsureDesktopIsClosed();
            var client = new TaskHostClient(new HostProfile(dataRoot));
            await client.ShutdownInstalledHostAsync(Path.Combine(_install, HostExecutable), timeout.Token);

            var replaced = new List<(string Destination, string? Backup)>();
            try
            {
                var files = Directory.GetFiles(Payload, "*", SearchOption.AllDirectories);
                // Replace the launcher last, once its assemblies and the host are in place.
                foreach (var source in files.OrderBy(file => Path.GetRelativePath(Payload, file) == Launcher))
                {
                    var relative = Path.GetRelativePath(Payload, source);
                    var destination = Path.Combine(_install, relative);
                    CheckUpdatePath(destination);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    string? backup = null;
                    if (File.Exists(destination))
                    {
                        backup = Path.Combine(Backup, relative);
                        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                        File.Copy(destination, backup);
                    }
                    File.Move(source, destination, overwrite: backup is not null);
                    replaced.Add((destination, backup));
                }

                await RestartAndVerifyAsync(dataRoot);
            }
            catch
            {
                for (var index = replaced.Count - 1; index >= 0; index--)
                {
                    var (destination, backup) = replaced[index];
                    try
                    {
                        if (backup is null)
                            File.Delete(destination);
                        else
                            File.Move(backup, destination, overwrite: true);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        rollbackFailed = true;
                        Trace.TraceWarning("Could not restore update file {0}: {1}", destination, error.Message);
                    }
                }
                throw;
            }

            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or BadImageFormatException
            or ArgumentException or InvalidOperationException or Win32Exception or OperationCanceledException or TaskHostException)
        {
            var detail = error is OperationCanceledException ? UiText.Get("等待程序退出超时。") : error.Message;
            if (rollbackFailed)
                detail += UiText.Format("\n部分文件未能恢复。备份位置：{0}", Backup);
            WorkbenchMessage.Show(detail, UiText.Get("DevWorkbench 更新失败"), MessageBoxButton.OK, MessageBoxImage.Error);
            if (desktopExited && !rollbackFailed)
            {
                try
                {
                    using var recoveryTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    using var recoveryLock = await WaitForLockAsync(recoveryTimeout.Token);
                    using var restarted = Restart(dataRoot);
                }
                catch (Exception restartError) when (restartError is Win32Exception or InvalidOperationException
                    or IOException or UnauthorizedAccessException or OperationCanceledException)
                {
                    WorkbenchMessage.Show(restartError is OperationCanceledException
                        ? UiText.Get("等待安装目录解锁超时。") : restartError.Message, UiText.Get("DevWorkbench 无法重启"), MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            return 1;
        }
        finally
        {
            if (!rollbackFailed)
                Discard();
        }
    }

    internal static string PackageDigest(string root, CancellationToken token)
    {
        using var manifest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetRelativePath(root, file);
            manifest.AppendData(Encoding.UTF8.GetBytes(name + "\0"));
            using var content = File.OpenRead(file);
            manifest.AppendData(SHA256.HashData(content));
        }
        return Convert.ToHexString(manifest.GetHashAndReset());
    }

    private async Task<FileStream> WaitForLockAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (TryLockInstallation() is { } handle) return handle;
            await Task.Delay(250, token);
        }
    }

    private FileStream? TryLockInstallation()
    {
        try
        {
            return new FileStream(Path.Combine(_install, ".DevWorkbench-update.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        {
            return null;
        }
    }

    private void EnsureDesktopIsClosed()
    {
        var launcherPath = Path.Combine(_install, Launcher);
        var running = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Launcher));
        try
        {
            if (running.Any(process => !process.HasExited
                && string.Equals(WindowsProcess.ReadExecutablePath(process), launcherPath, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(UiText.Get("此安装目录中还有 DevWorkbench 窗口在运行。关闭后即可重试更新。"));
        }
        finally
        {
            foreach (var process in running)
                process.Dispose();
        }
    }

    private void CheckUpdatePath(string destination)
    {
        for (var path = destination; !string.Equals(path, Path.TrimEndingDirectorySeparator(_install), StringComparison.OrdinalIgnoreCase);
            path = Path.GetDirectoryName(path)!)
        {
            if (Path.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException(UiText.Format("更新路径包含符号链接或目录联接：{0}", path));
        }
    }

    private static DesktopVersion? ReadVersion(string launcher) =>
        DesktopVersion.Parse(FileVersionInfo.GetVersionInfo(launcher).ProductVersion?.Split('+', 2)[0] ?? "");

    private void VerifyPackageArchitecture()
    {
        var expected = DesktopUpdates.PackageRuntimeIdentifier switch
        {
            "win-x86" => Machine.I386,
            "win-x64" => Machine.Amd64,
            _ => Machine.Unknown
        };
        foreach (var executable in new[] { Launcher, HostExecutable })
        {
            using var stream = File.OpenRead(Path.Combine(Payload, executable));
            using var image = new PEReader(stream);
            if (image.PEHeaders.PEHeader is null || expected == Machine.Unknown || image.PEHeaders.CoffHeader.Machine != expected)
                throw new InvalidDataException(UiText.Get("更新包的架构与当前安装不一致。"));
        }
    }

    private Process Restart(string dataRoot, string? ready = null)
    {
        var start = new ProcessStartInfo(Path.Combine(_install, Launcher)) { WorkingDirectory = _install, UseShellExecute = false };
        start.ArgumentList.Add("--data-root");
        start.ArgumentList.Add(dataRoot);
        start.Environment[WorkerVariable] = $"{id:N}:{Environment.ProcessId}";
        start.Environment[ReadyVariable] = ready;
        return Process.Start(start) ?? throw new InvalidOperationException(UiText.Get("无法重新打开 DevWorkbench。"));
    }

    private async Task RestartAndVerifyAsync(string dataRoot)
    {
        var name = $"Local\\DevWorkbench-Ready-{Guid.NewGuid():N}";
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, name);
        using var desktop = Restart(dataRoot, name);
        var timer = Stopwatch.StartNew();
        while (!desktop.HasExited && timer.Elapsed < TimeSpan.FromSeconds(45))
        {
            if (ready.WaitOne(0)) return;
            await Task.Delay(100);
        }
        if (!desktop.HasExited)
        {
            desktop.Kill(entireProcessTree: true);
            await desktop.WaitForExitAsync();
        }
        throw new IOException(UiText.Get("新版本未能完成启动，正在恢复原版本。"));
    }

    internal static void SignalReady()
    {
        var name = Environment.GetEnvironmentVariable(ReadyVariable);
        Environment.SetEnvironmentVariable(ReadyVariable, null);
        if (name is not null && name.StartsWith("Local\\DevWorkbench-Ready-", StringComparison.Ordinal)
            && EventWaitHandle.TryOpenExisting(name, out var ready))
        {
            using (ready) ready.Set();
        }
    }

    internal static void CleanWorkerAfterRestart()
    {
        var worker = Environment.GetEnvironmentVariable(WorkerVariable)?.Split(':');
        Environment.SetEnvironmentVariable(WorkerVariable, null);
        if (worker is not [var update, var processId]
            || !Guid.TryParseExact(update, "N", out var updateId) || !int.TryParse(processId, out var pid))
            return;

        _ = Task.Run(async () =>
        {
            using var process = FindProcess(pid);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            try
            {
                if (process is not null)
                    await process.WaitForExitAsync(deadline.Token);
                RemoveDirectory(WorkerDirectory(updateId));
            }
            catch (Exception error) when (error is OperationCanceledException or InvalidOperationException or Win32Exception)
            {
                Trace.TraceWarning("Could not remove update worker: {0}", error.Message);
            }
        });
    }

    private static Process? FindProcess(int pid)
    {
        try { return Process.GetProcessById(pid); }
        catch (ArgumentException) { return null; }
    }

    private static void RemoveDirectory(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not remove update directory: {0}", error.Message);
        }
    }
}
