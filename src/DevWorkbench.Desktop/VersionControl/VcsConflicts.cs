using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace DevWorkbench.Desktop;

internal sealed record ConflictSide(int Stage, string Label, string? ObjectId, string Text);
internal sealed record GitConflict(string Index, string Working, ConflictSide[] Sides, string? EditableText, bool HasBom);

internal static partial class ConflictMarkers
{
    [GeneratedRegex(@"(?m)^<{7,}[^\r\n]*\r?\n(?<ours>.*?)(?:^\|{7,}[^\r\n]*\r?\n.*?)?^={7,}[ \t]*\r?\n(?<theirs>.*?)^>{7,}[^\r\n]*(?:\r?\n|\z)",
        RegexOptions.Singleline | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex BlockPattern();

    internal static (int Start, int Length, string Replacement)? AtOrAfter(string text, int caret, string action)
    {
        Match? first = null;
        foreach (Match match in BlockPattern().Matches(text))
        {
            first ??= match;
            if (match.Index + match.Length > caret)
                return Replacement(match, action);
        }
        return first is null ? null : Replacement(first, action);
    }

    private static (int, int, string) Replacement(Match match, string action)
    {
        var ours = match.Groups["ours"].Value;
        var theirs = match.Groups["theirs"].Value;
        return (match.Index, match.Length, action == "ours" ? ours : action == "theirs" ? theirs : ours + theirs);
    }
}

internal static class VcsConflicts
{
    internal static async Task<GitConflict> GitConflictAsync(VcsRepository repository, VcsChange file, CancellationToken token)
    {
        await GitRepositoryState.RequireRootAsync(repository, token);
        var index = await RepositoryCommand.CheckedAsync(repository, token, "ls-files", "--unmerged", "-z", "--", file.Path);
        if (index.Length == 0)
            throw new InvalidDataException(UiText.Get("文件已不处于冲突状态。"));
        var entries = index.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(entry => entry.Split('\t', 2)[0].Split(' '))
            .ToDictionary(fields => int.Parse(fields[2], System.Globalization.CultureInfo.InvariantCulture));
        var sides = new List<ConflictSide>();
        foreach (var (stage, label) in new[] { (1, UiText.Get("共同基准")), (2, UiText.Get("Ours（第 2 阶段）")), (3, UiText.Get("Theirs（第 3 阶段）")) })
        {
            if (!entries.TryGetValue(stage, out var entry))
            {
                sides.Add(new(stage, label, null, UiText.Get("此版本中没有该文件。")));
                continue;
            }
            if (entry[0] is "100644" or "100755")
            {
                var size = await RepositoryCommand.CheckedAsync(repository, token, "cat-file", "-s", entry[1]);
                if (!long.TryParse(size.Trim(), out var bytes) || bytes > 2 * 1024 * 1024)
                {
                    sides.Add(new(stage, label, entry[1], UiText.Get("命令输出超过预览上限。")));
                    continue;
                }
            }
            var text = entry[0] is "100644" or "100755"
                ? await RepositoryCommand.CheckedAsync(repository, token, "cat-file", "blob", entry[1])
                : UiText.Format("对象 {0} · 模式 {1}", entry[1], entry[0]);
            if (text.Contains('\0') || text.Contains('\uFFFD'))
                text = UiText.Get("此版本包含非 UTF-8 文本或二进制内容。");
            sides.Add(new(stage, label, entry[1], text));
        }
        var working = await GitWorkingFingerprintAsync(repository, file, token);
        sides.Add(new(0, UiText.Get("保留工作文件"), null, UiText.Get("将当前工作文件标记为已解决。")));
        var (editableText, hasBom) = await ReadEditableConflictAsync(repository, file, token);
        return new(index, working, sides.ToArray(), editableText, hasBom);
    }

    private static async Task<string> GitWorkingFingerprintAsync(VcsRepository repository, VcsChange file,
        CancellationToken token)
    {
        var path = Path.Combine(repository.Path, file.Path);
        if (Directory.Exists(path))
            throw new InvalidDataException(UiText.Get("工作路径是目录，请在确认路径后处理冲突。"));
        if (!File.Exists(path))
            return "absent";
        return await RepositoryCommand.CheckedAsync(repository, token, "hash-object", "--no-filters", "--", file.Path);
    }

    internal static async Task ResolveGitConflictAsync(VcsRepository repository, VcsChange file,
        GitConflict expected, ConflictSide side, CancellationToken token, string? edited = null)
    {
        await GitRepositoryState.RequireRootAsync(repository, token);
        var index = await RepositoryCommand.CheckedAsync(repository, token, "ls-files", "--unmerged", "-z", "--", file.Path);
        var working = await GitWorkingFingerprintAsync(repository, file, token);
        if (index != expected.Index || working != expected.Working)
            throw new InvalidDataException(UiText.Get("冲突版本或工作文件已变化，请重新打开冲突视图。"));
        if (edited is not null)
        {
            if (expected.EditableText is null)
                throw new InvalidDataException(UiText.Get("此文件无法在冲突窗口中编辑。"));
            var path = EditableConflictPath(repository, file)
                ?? throw new InvalidDataException(UiText.Get("当前工作文件无法替换。"));
            var temp = Path.Combine(Path.GetDirectoryName(path)!, $".devworkbench-{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllTextAsync(temp, edited, new UTF8Encoding(expected.HasBom, throwOnInvalidBytes: true), token);
                token.ThrowIfCancellationRequested();
                File.Replace(temp, path, null);
            }
            finally
            {
                RepositoryCommand.DeleteTemporaryFile(temp);
            }
        }
        else if (side.Stage != 0)
        {
            if (side.ObjectId is null)
            {
                await RepositoryCommand.CheckedAsync(repository, token, "rm", "--force", "--", file.Path);
                return;
            }
            await RepositoryCommand.CheckedAsync(repository, token, "checkout", side.Stage == 2 ? "--ours" : "--theirs", "--", file.Path);
        }
        await RepositoryCommand.CheckedAsync(repository, token, "add", "-A", "--", file.Path);
    }

    private static async Task<(string? Text, bool HasBom)> ReadEditableConflictAsync(VcsRepository repository,
        VcsChange file, CancellationToken token)
    {
        var path = EditableConflictPath(repository, file);
        if (path is null)
            return (null, false);
        await using var stream = File.OpenRead(path);
        const int limit = 2 * 1024 * 1024;
        if (stream.Length > limit)
            return (null, false);
        var bytes = new byte[(int)stream.Length + 1];
        var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, token);
        if (count == bytes.Length)
            return (null, false);
        var hasBom = bytes.AsSpan(0, count).StartsWith(Encoding.UTF8.Preamble);
        var offset = hasBom ? Encoding.UTF8.Preamble.Length : 0;
        try
        {
            var text = RepositoryCommand.StrictUtf8.GetString(bytes, offset, count - offset);
            return text.Contains('\0') ? (null, false) : (text, hasBom);
        }
        catch (DecoderFallbackException) { return (null, false); }
    }

    private static string? EditableConflictPath(VcsRepository repository, VcsChange file)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository.Path));
        var path = Path.GetFullPath(file.Path, root);
        var relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relative) || relative is "." or ".." || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            || !File.Exists(path))
            return null;
        for (var candidate = path; !candidate.Equals(root, StringComparison.OrdinalIgnoreCase); candidate = Path.GetDirectoryName(candidate)!)
            if (File.GetAttributes(candidate).HasFlag(FileAttributes.ReparsePoint))
                return null;
        return path;
    }
}
