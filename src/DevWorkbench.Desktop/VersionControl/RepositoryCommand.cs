using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal static class RepositoryCommand
{
    internal static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    internal static readonly Encoding NativeEncoding = CodePagesEncodingProvider.Instance.GetEncoding(0) ?? Encoding.UTF8;
    internal static readonly Encoding StrictNativeEncoding = CodePagesEncodingProvider.Instance.GetEncoding(NativeEncoding.CodePage,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback) ?? StrictUtf8;

    internal static Task<string> CheckedAsync(VcsRepository repository, CancellationToken token, params string[] arguments)
        => CheckedAsync(repository, token, arguments, null);

    internal static Task<string> CheckedAsync(VcsRepository repository, CancellationToken token, string[] arguments,
        ReadOnlyMemory<byte> standardInput)
        => CheckedAsync(repository, token, arguments, null, null, standardInput);

    internal static async Task<string> CheckedAsync(VcsRepository repository, CancellationToken token, string[] arguments,
        IReadOnlyDictionary<string, string>? environment, RepositoryAuthentication? authenticationOverride = null,
        ReadOnlyMemory<byte>? standardInput = null)
    {
        var result = await RunAsync(repository, token, arguments, environment, authenticationOverride: authenticationOverride,
            standardInput: standardInput);
        if (result.ExitCode != 0)
            throw new IOException(UiText.Format("{0} 返回错误（{1}）。{2}",
                repository.Kind == RepositoryKind.Git ? "Git" : "SVN", result.ExitCode,
                string.IsNullOrWhiteSpace(result.Error) ? result.Output.Trim() : result.Error.Trim()));
        return result.Output;
    }

    internal static Task<(int ExitCode, string Output, string Error)> RunAsync(VcsRepository repository,
        CancellationToken token, params string[] arguments)
        => RunAsync(repository, token, arguments, null);

    internal static async Task<(int ExitCode, string Output, string Error)> RunAsync(VcsRepository repository,
        CancellationToken token, string[] arguments, IReadOnlyDictionary<string, string>? environment,
        bool binary = false, bool patchBytes = false, RepositoryAuthentication? authenticationOverride = null,
        Stream? outputStream = null, int? outputLimit = null, ReadOnlyMemory<byte>? standardInput = null)
    {
        token.ThrowIfCancellationRequested();
        var git = repository.Kind == RepositoryKind.Git;
        var localOnly = !git && (arguments[0] == "add" || arguments[0] == "status" && !arguments.Contains("--show-updates"));
        var authentication = authenticationOverride ?? (localOnly ? null : repository.Credentials?.ResolveAuthentication(repository));
        var svnPassword = git ? null : authentication?.Password;
        var executable = git ? "git.exe" : "svn.exe";
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = repository.Path,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = svnPassword is not null || standardInput is not null,
            StandardInputEncoding = svnPassword is not null ? StrictUtf8 : null,
            StandardOutputEncoding = patchBytes || binary ? Encoding.Latin1
                : !git && !arguments.Contains("--xml") && arguments[0] is "info" or "proplist" or "merge" or "switch"
                    or "lock" or "unlock" or "cleanup" or "update" or "status" ? NativeEncoding : Encoding.UTF8,
            StandardErrorEncoding = git ? Encoding.UTF8 : NativeEncoding
        };
        string[] defaults = git
            ? ["--no-optional-locks", "--no-pager", "-c", "core.fsmonitor=false"]
            : ["--non-interactive", "--no-auth-cache"];
        if (git)
        {
            start.Environment["GIT_TERMINAL_PROMPT"] = "0";
            if (authentication?.PrivateKey is { } privateKey)
            {
                start.Environment["GIT_SSH_COMMAND"] = GitSshCommand(privateKey);
                start.Environment["GIT_SSH_VARIANT"] = "ssh";
            }
            if (arguments[0] is "merge" or "pull" or "rebase" or "cherry-pick" or "revert" or "flow")
                start.Environment["GIT_EDITOR"] = "true";
        }
        else if (svnPassword is not null && authentication?.Username is { } username)
        {
            defaults = [.. defaults, "--username", username, "--password-from-stdin"];
        }
        if (environment is not null)
            foreach (var variable in environment)
                start.Environment[variable.Key] = variable.Value;
        foreach (var argument in defaults.Concat(arguments))
        {
            if (git && start.ArgumentList.Count == defaults.Length
                && argument is "add" or "restore" or "rm" or "diff" or "difftool" or "diff-tree" or "blame" or "log" or "ls-files" or "checkout")
                start.ArgumentList.Add("--literal-pathspecs");
            start.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 2)
        {
            throw new IOException(UiText.Format("找不到 {0}。请安装对应的命令行工具并将其加入 PATH。", executable), error);
        }
        using var cancellation = token.Register(Stop);
        var output = outputStream is null ? ReadOutputAsync(process.StandardOutput, (binary ? 12 : 2) * 1024 * 1024)
            : CopyOutputAsync(outputStream);
        var errors = ReadOutputAsync(process.StandardError, 32 * 1024);
        var exit = process.WaitForExitAsync(token);
        var input = svnPassword is not null ? SendSvnPasswordAsync(svnPassword)
            : standardInput is { } bytes ? SendStandardInputAsync(bytes) : Task.CompletedTask;
        await Task.WhenAll(output, errors, exit, input);
        return (process.ExitCode, await output, await errors);

        async Task<string> CopyOutputAsync(Stream destination)
        {
            try
            {
                var stdout = process.StandardOutput.BaseStream;
                if (outputLimit is not { } limit)
                    await stdout.CopyToAsync(destination, token);
                else
                {
                    var buffer = new byte[8192];
                    var remaining = limit;
                    while (await stdout.ReadAsync(buffer.AsMemory(), token) is var count && count > 0)
                    {
                        if (count > remaining)
                            throw new IOException(UiText.Get("命令输出超过预览上限。"));
                        await destination.WriteAsync(buffer.AsMemory(0, count), token);
                        remaining -= count;
                    }
                }
                return "";
            }
            catch
            {
                Stop();
                throw;
            }
        }

        async Task SendSvnPasswordAsync(string password)
        {
            try
            {
                await using var stdin = process.StandardInput;
                await stdin.WriteLineAsync(password.AsMemory(), token);
                await stdin.FlushAsync(token);
            }
            catch (IOException)
            {
                await exit;
                if (process.ExitCode == 0)
                    throw;
            }
        }

        async Task SendStandardInputAsync(ReadOnlyMemory<byte> bytes)
        {
            try
            {
                await using var stdin = process.StandardInput;
                await stdin.BaseStream.WriteAsync(bytes, token);
                await stdin.BaseStream.FlushAsync(token);
            }
            catch (IOException)
            {
                await exit;
                if (process.ExitCode == 0)
                    throw;
            }
        }

        void Stop()
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception)
            {
            }
        }

        async Task<string> ReadOutputAsync(StreamReader reader, int limit)
        {
            var result = new StringBuilder();
            var buffer = new char[4096];
            while (await reader.ReadAsync(buffer.AsMemory(), token) is var read && read > 0)
            {
                if (result.Length + read > limit)
                {
                    Stop();
                    throw new IOException(UiText.Get("命令输出超过预览上限。"));
                }
                result.Append(buffer, 0, read);
            }
            return result.ToString();
        }
    }

    internal static string GitSshCommand(string privateKey)
    {
        // Git runs this setting through its shell. Quote the entire path as one argument.
        var path = privateKey.Replace('\\', '/').Replace("'", "'\\''");
        return $"ssh -F none -o BatchMode=yes -o IdentitiesOnly=yes -i '{path}'";
    }
}
