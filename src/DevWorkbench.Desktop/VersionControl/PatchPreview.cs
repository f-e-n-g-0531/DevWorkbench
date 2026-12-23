using System.IO;
using System.Text;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal static class PatchPreview
{
    internal static async Task<VcsPatch> PatchAsync(VcsRepository repository, VcsChange file, VcsCommit? commit,
        CancellationToken token, string? gitParent = null, DiffOptions? options = null)
    {
        if (file.SourceCommit is { } source)
        {
            commit = source;
            gitParent = source.FirstParent;
        }
        var display = options ?? DiffOptions.Default;
        if (file.Area == ChangeArea.Untracked)
            return await NewFileAsync(repository.Path, file.Path, token);
        if (repository.Kind == RepositoryKind.Svn)
            return await SvnPatchAsync(repository, file, commit, token, display);

        var parent = gitParent ?? commit?.FirstParent;
        string[] sides = commit switch
        {
            { } when parent is not null => [parent, commit.Id],
            { } => ["--root", commit.Id],
            _ when file.Area == ChangeArea.Staged => ["--cached"],
            _ when file.Area == ChangeArea.Conflict => ["--ours"],
            _ => []
        };
        return await GitFilePatchAsync(repository, file, sides, commit is not null && parent is null, display, token);
    }

    internal static async Task<VcsPatch> ComparePatchAsync(VcsRepository repository, RevisionPair pair, VcsChange file,
        CancellationToken token, DiffOptions? options = null)
    {
        if (repository.Kind == RepositoryKind.Git)
        {
            if (pair.ToWorkingTree)
                return file.Area == ChangeArea.Untracked ? await NewFileAsync(repository.Path, file.Path, token)
                    : await GitFilePatchAsync(repository, file, [pair.From], rootCommit: false, options ?? DiffOptions.Default, token);
            return await PatchAsync(repository, file, VcsCompare.AsCommit(pair.To), token, pair.From, options);
        }

        var target = VcsHistoryFiles.SvnChild(pair.SvnToUrl!, file.Path);
        // An empty old tree uses the repository root for the summary. Use the target's real path
        // at revision zero for file diffs so SVN can find the path on one side of the comparison.
        var baseline = pair.EmptyBase ? target : VcsHistoryFiles.SvnChild(pair.SvnFromUrl!, file.Path);
        var patch = await ReadPatchAsync(repository, token, "diff", "--internal-diff", (options ?? DiffOptions.Default).SvnExtensions, "--depth", "empty",
            $"--old={baseline}@{pair.From}", $"--new={target}@{pair.To}");
        return patch with { SvnBase = ($"{baseline}@{pair.From}", null) };
    }

    private static Task<VcsPatch> GitFilePatchAsync(VcsRepository repository, VcsChange file, string[] sides,
        bool rootCommit, DiffOptions display, CancellationToken token)
    {
        string[] arguments = ["--no-ext-diff", "--no-textconv", "--no-color", "--no-relative", $"--unified={display.Context}",
            "--src-prefix=a/", "--dst-prefix=b/", "-M", .. display.IgnoreWhitespace ? new[] { "--ignore-all-space" } : []];
        string[] paths = file.OldPath is { } old ? [old, file.Path] : [file.Path];
        return rootCommit
            ? ReadPatchAsync(repository, token, ["diff-tree", "-r", "-p", "--no-commit-id", .. arguments, .. sides, "--", .. paths])
            : ReadPatchAsync(repository, token, ["diff", .. arguments, .. sides, "--", .. paths]);
    }

    private static async Task<VcsPatch> SvnPatchAsync(VcsRepository repository, VcsChange file, VcsCommit? commit,
        CancellationToken token, DiffOptions options)
    {
        if (commit is null)
        {
            var baseline = $"{file.OldPath ?? file.Path}@BASE";
            var patch = await ReadPatchAsync(repository, token, "diff", "--internal-diff", options.SvnExtensions, "--depth", "empty",
                $"--old={file.Path}@BASE", $"--new={file.Path}@");
            return patch with { SvnBase = (baseline, null) };
        }

        var (target, peg, before) = await VcsHistoryFiles.SvnHistoryTargetAsync(repository, file, commit, token);
        var historyPatch = await ReadPatchAsync(repository, token, "diff", "--internal-diff", options.SvnExtensions, "--depth", "empty",
            "-c", commit.Id, "--", $"{target}@{peg}");
        return historyPatch with { SvnBase = ($"{target}@{peg}", before) };
    }

    private static async Task<VcsPatch> NewFileAsync(string root, string name, CancellationToken token)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var path = Path.GetFullPath(name, root);
        var relative = Path.GetRelativePath(root, path);
        if (relative == "." || relative == ".." || Path.IsPathRooted(relative)
            || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            return new(UiText.Get("路径不在当前工作目录内。"), IsRaw: false);
        for (var candidate = path; !candidate.Equals(root, StringComparison.OrdinalIgnoreCase);
             candidate = Path.GetDirectoryName(candidate)!)
        {
            if (File.GetAttributes(candidate).HasFlag(FileAttributes.ReparsePoint))
                return new(UiText.Get("此路径包含链接，无法预览正文。"), IsRaw: false);
        }
        if (Directory.Exists(path))
            return new(UiText.Get("这是一个未跟踪目录。"), IsRaw: false);

        const int limit = 256 * 1024;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096, useAsync: true);
        if (file.Length > limit)
            return VcsPatch.ContentPreview;
        var bytes = new byte[limit + 1];
        var size = await file.ReadAtLeastAsync(bytes, bytes.Length, false, token);
        if (size > limit || bytes.AsSpan(0, size).Contains((byte)0)
            || bytes.AsSpan(0, size).StartsWith((ReadOnlySpan<byte>)[0xff, 0xfe])
            || bytes.AsSpan(0, size).StartsWith((ReadOnlySpan<byte>)[0xfe, 0xff]))
            return VcsPatch.ContentPreview;
        var content = Encoding.Latin1.GetString(bytes, 0, size);

        var result = new StringBuilder(Encoding.Latin1.GetString(Encoding.UTF8.GetBytes($"--- /dev/null\n+++ {name}\n")));
        using var lines = new StringReader(content);
        var count = 0;
        var added = new StringBuilder();
        while (lines.ReadLine() is { } line)
        {
            added.Append('+').Append(line).Append('\n');
            count++;
        }
        if (count > 0)
        {
            result.Append($"@@ -0,0 +1,{count} @@\n").Append(added);
            if (content[^1] is not ('\r' or '\n'))
                result.AppendLine(@"\ No newline at end of file");
        }
        return new(result.ToString());
    }

    internal static string DisplayPatch(VcsPatch patch, DiffEncoding encoding, RepositoryKind kind, out bool hasDecodingErrors) =>
        patch.Display(encoding, kind == RepositoryKind.Svn ? RepositoryCommand.StrictNativeEncoding : null, out hasDecodingErrors);

    private static async Task<VcsPatch> ReadPatchAsync(VcsRepository repository, CancellationToken token, params string[] arguments)
    {
        var result = await RepositoryCommand.RunAsync(repository, token, arguments, null, patchBytes: true);
        if (result.ExitCode != 0)
            throw new IOException(UiText.Format("{0} 返回错误（{1}）。{2}",
                repository.Kind == RepositoryKind.Git ? "Git" : "SVN", result.ExitCode, result.Error.Trim()));
        return new(result.Output);
    }
}
