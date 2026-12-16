using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;

namespace DevWorkbench.Desktop;

internal static class GitSshKeys
{
    internal static string? Create(Window owner)
    {
        var dialog = new GitSshKeyDialog { Owner = owner };
        return dialog.ShowDialog() == true ? dialog.PrivateKey : null;
    }

    internal static async Task<string> GenerateAsync(string fileName, string email)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var directory = Path.Combine(profile, ".ssh");
        var path = Path.Combine(directory, fileName);
        var publicPath = path + ".pub";
        if (Path.Exists(path) || Path.Exists(publicPath))
            throw new IOException(UiText.Get("已有同名密钥或公钥，请换一个文件名。"));

        var staging = Directory.CreateDirectory(Path.Combine(directory, $".devworkbench-key-{Guid.NewGuid():N}"));
        var stagedKey = Path.Combine(staging.FullName, "key");
        var stagedPublicKey = stagedKey + ".pub";
        try
        {
            await GenerateKeyPairAsync(stagedKey, email);
            if (!File.Exists(stagedKey) || !File.Exists(stagedPublicKey))
                throw new IOException(UiText.Format("无法生成 SSH 密钥。{0}", ""));

            File.Move(stagedKey, path, overwrite: false);
            try
            {
                File.Move(stagedPublicKey, publicPath, overwrite: false);
            }
            catch
            {
                DeletePartialFile(path);
                throw;
            }
            return path;
        }
        finally
        {
            DeletePartialFile(stagedKey);
            DeletePartialFile(stagedPublicKey);
            try { staging.Delete(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task GenerateKeyPairAsync(string path, string email)
    {
        const string executable = "ssh-keygen.exe";
        var windowsOpenSsh = Path.Combine(Environment.SystemDirectory, "OpenSSH", executable);
        var start = new ProcessStartInfo(File.Exists(windowsOpenSsh) ? windowsOpenSsh : executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        string[] arguments = ["-q", "-t", "ed25519", "-N", "", "-C", email, "-f", path];
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(start) ?? throw new IOException(UiText.Get("无法启动 ssh-keygen。"));
            var error = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync();
                throw new IOException(UiText.Get("生成 SSH 密钥超时。"));
            }

            var detail = (await error).Trim();
            if (process.ExitCode != 0)
                throw new IOException(UiText.Format("无法生成 SSH 密钥。{0}", detail));
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 2)
        {
            throw new IOException(UiText.Get("找不到 ssh-keygen。请安装 Windows OpenSSH 客户端。"), error);
        }
    }

    internal static void CopyPublicKey(string privateKey)
    {
        var path = privateKey.Trim();
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path + ".pub"))
            throw new InvalidDataException(UiText.Get("找不到对应的 .pub 公钥文件。"));

        using var file = File.OpenRead(path + ".pub");
        if (file.Length > 16 * 1024)
            throw new InvalidDataException(UiText.Get("公钥文件不是有效的 OpenSSH 公钥。"));
        using var reader = new StreamReader(file);
        var key = reader.ReadToEnd().Trim();
        if (key.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0
            || !(key.StartsWith("ssh-", StringComparison.Ordinal) || key.StartsWith("ecdsa-", StringComparison.Ordinal)
                || key.StartsWith("sk-", StringComparison.Ordinal)))
            throw new InvalidDataException(UiText.Get("公钥文件不是有效的 OpenSSH 公钥。"));
        Clipboard.SetText(key);
    }

    private static void DeletePartialFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
