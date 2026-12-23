using System.ComponentModel;
using System.IO;

namespace DevWorkbench.Desktop;

internal sealed record GitSubmodule(string Path, string RecordedCommit, string CheckedOutCommit, char State, string? Directory)
{
    public string Recorded => RecordedCommit.Length > 0 ? RecordedCommit[..Math.Min(12, RecordedCommit.Length)] : "—";
    public string CheckedOut => CheckedOutCommit.Length > 0 ? CheckedOutCommit[..Math.Min(12, CheckedOutCommit.Length)] : "—";
    public string Status => State switch
    {
        '-' => UiText.Get("未初始化"),
        '+' => UiText.Get("检出版本不同"),
        'U' => UiText.Get("冲突"),
        _ => UiText.Get("已检出")
    };
}

internal static class VcsSubmodules
{
    internal static async Task<GitChoice[]> GitSubmodulesAsync(VcsRepository repository, CancellationToken token)
    {
        if (!File.Exists(Path.Combine(repository.Path, ".gitmodules")))
            return [];
        var output = await RepositoryCommand.RunAsync(repository, token, "config", "--file", ".gitmodules", "--null",
            "--get-regexp", "^submodule\\..*\\.path$");
        if (output.ExitCode == 1 && output.Error.Length == 0)
            return [];
        if (output.ExitCode != 0)
            throw new IOException(output.Error.Trim());
        return output.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(entry => entry.Split('\n', 2))
            .Where(fields => fields.Length == 2).Select(fields => new GitChoice(fields[1], fields[1])).ToArray();
    }

    internal static async Task<bool> IsGitSubmoduleAsync(VcsRepository repository, CancellationToken token)
    {
        try
        {
            var probe = await RepositoryCommand.RunAsync(repository, token, "rev-parse", "--show-superproject-working-tree");
            return probe.ExitCode == 0 && !string.IsNullOrWhiteSpace(probe.Output);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return false;
        }
    }

    internal static async Task<GitSubmodule[]> ReadSubmodulesAsync(VcsRepository repository, CancellationToken token)
    {
        var paths = (await GitSubmodulesAsync(repository, token)).Select(module => module.Value)
            .ToHashSet(StringComparer.Ordinal);
        if (paths.Count == 0)
            return [];

        var status = ReadStatus("submodule", "status", "--");
        var cached = ReadStatus("submodule", "status", "--cached", "--");
        await Task.WhenAll(status, cached);
        var recorded = (await cached).ToDictionary(row => row.Path, row => row.Revision, StringComparer.Ordinal);
        return (await status).Select(row => new GitSubmodule(row.Path, recorded.GetValueOrDefault(row.Path, ""),
            row.State is '-' or 'U' ? "" : row.Revision, row.State, FindSubmoduleDirectory(repository.Path, row.Path)))
            .OrderBy(row => row.Path, StringComparer.OrdinalIgnoreCase).ToArray();

        async Task<List<(string Path, string Revision, char State)>> ReadStatus(params string[] args)
        {
            var rows = new List<(string Path, string Revision, char State)>();
            var output = await RepositoryCommand.CheckedAsync(repository, token, args);
            foreach (var entry in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = entry.TrimEnd('\r');
                if (line.Length < 2)
                    continue;
                var separator = line.IndexOf(' ', 1);
                if (separator <= 1)
                    continue;
                var path = line[(separator + 1)..];
                if (!paths.Contains(path) && path.EndsWith(')') && path.LastIndexOf(" (", StringComparison.Ordinal) is >= 0 and var description)
                    path = path[..description];
                if (paths.Contains(path))
                    rows.Add((path, line[0] == 'U' ? "" : line[1..separator], line[0]));
            }
            return rows;
        }
    }

    internal static string? SubmoduleDirectory(string root, string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Split('/', '\\').Any(segment =>
                segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' ')
                || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            return null;
        return Path.GetFullPath(relative, root);
    }

    internal static string? FindSubmoduleDirectory(string root, string relative)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var path = SubmoduleDirectory(root, relative);
        if (path is null)
            return null;
        var marker = Path.Combine(path, ".git");
        if (!File.Exists(marker) && !Directory.Exists(marker))
            return null;
        try
        {
            for (var directory = path; !directory.Equals(root, StringComparison.OrdinalIgnoreCase);
                 directory = Path.GetDirectoryName(directory)!)
            {
                if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                    return null;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        return path;
    }
}
