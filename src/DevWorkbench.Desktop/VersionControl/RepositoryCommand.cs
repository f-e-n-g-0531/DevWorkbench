using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed class PreviewLimitException() : IOException(UiText.Get("命令输出超过预览上限。"));

internal static class RepositoryCommand
{
    internal static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    internal static readonly Encoding NativeEncoding = CodePagesEncodingProvider.Instance.GetEncoding(0) ?? Encoding.UTF8;
    internal static readonly Encoding StrictNativeEncoding = CodePagesEncodingProvider.Instance.GetEncoding(NativeEncoding.CodePage,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback) ?? StrictUtf8;

    internal static Task<string> CheckedAsync(VcsRepository repository, CancellationToken token, params string[] arguments)
        => CheckedAsync(repository, token, arguments, null);

    internal static async Task<string> CheckedAsync(VcsRepository repository, CancellationToken token, string[] arguments,
        IReadOnlyDictionary<string, string>? environment, RepositoryAuthentication? authenticationOverride = null)
    {
        var result = await RunAsync(repository, token, arguments, environment, authenticationOverride: authenticationOverride);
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
        Stream? outputStream = null, int? outputLimit = null, string? gitInput = null)
    {
        token.ThrowIfCancellationRequested();
        var git = repository.Kind == RepositoryKind.Git;
        var localOnly = !git && (arguments[0] == "add" || arguments[0] == "status" && !arguments.Contains("--show-updates"));
        var authentication = authenticationOverride ?? (localOnly ? null : repository.Credentials?.ResolveAuthentication(repository));
        var inputText = git ? gitInput : authentication?.Password;
        var command = 0;
        while (git && command + 2 < arguments.Length && arguments[command] == "-c")
            command += 2;
        var verb = arguments[command];
        var subcommand = arguments.ElementAtOrDefault(command + 1);
        var write = verb is "add" or "rm" or "restore" or "commit" or "pull" or "push" or "merge"
            or "rebase" or "checkout" or "switch" or "update" or "clone" or "fetch" or "revert" or "delete"
            or "reset" or "cherry-pick" or "clean" or "flow" or "cleanup" or "lock" or "unlock" or "changelist"
            || verb == "stash" && subcommand is "push" or "apply" or "drop" or "store"
            || verb == "submodule" && subcommand is "add" or "update" or "sync"
            || verb == "worktree" && subcommand == "add"
            || verb == "lfs" && subcommand is "pull" or "track" or "untrack";
        var executable = git ? "git.exe" : "svn.exe";
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = repository.Path,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = inputText is not null,
            StandardInputEncoding = inputText is not null ? StrictUtf8 : null,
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
            if (verb is "merge" or "pull" or "rebase" or "cherry-pick" or "revert" or "flow")
                start.Environment["GIT_EDITOR"] = "true";
        }
        else if (inputText is not null && authentication?.Username is { } username)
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
        using var job = RepositoryProcessJob.Attach(process);
        using var cancellation = token.Register(Stop);
        var truncated = false;
        var output = outputStream is null ? ReadOutputAsync(process.StandardOutput, (binary ? 12 : 2) * 1024 * 1024)
            : CopyOutputAsync(outputStream);
        var errors = ReadOutputAsync(process.StandardError, 32 * 1024, diagnostic: true);
        var exit = process.WaitForExitAsync();
        var input = inputText is null ? Task.CompletedTask : SendInputAsync(inputText);
        var completion = Task.WhenAll(output, errors, exit, input);
        try
        {
            await exit.WaitAsync(token).ConfigureAwait(false);
            // A detached process may inherit the handles. Bound only the drain after exit.
            await completion.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        }
        catch (TimeoutException error)
        {
            Stop();
            process.StandardOutput.Dispose();
            process.StandardError.Dispose();
            throw new IOException(UiText.Get("命令退出后输出管道未能关闭。"), error);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Stop();
            try { await completion.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch (Exception) { /* Preserve the original cancellation. */ }
            throw;
        }
        if (truncated && process.ExitCode == 0)
            throw new PreviewLimitException();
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
                        {
                            truncated = true;
                            remaining = 0;
                            continue;
                        }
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

        async Task SendInputAsync(string text)
        {
            try
            {
                await using var stdin = process.StandardInput;
                stdin.NewLine = "\n";
                await stdin.WriteLineAsync(text.AsMemory(), token);
                await stdin.FlushAsync(token);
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
                if (job is not null && RepositoryProcessJob.TerminateJobObject(job, 1)) return;
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception)
            {
            }
        }

        async Task<string> ReadOutputAsync(StreamReader reader, int limit, bool diagnostic = false)
        {
            var result = new StringBuilder();
            var buffer = new char[4096];
            while (await reader.ReadAsync(buffer.AsMemory(), token) is var read && read > 0)
            {
                // Keep draining both pipes until EOF, even when a preview or diagnostic is full.
                var keep = Math.Min(read, limit - result.Length);
                result.Append(buffer, 0, keep);
                if (keep == read || diagnostic) continue;
                if (write && !binary && !patchBytes) continue;
                truncated = true;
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

    internal static void DeleteTemporaryFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The command outcome is independent of temporary file cleanup.
        }
    }
}
