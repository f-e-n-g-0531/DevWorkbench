using System.IO;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal static partial class VcsReader
{
    internal static async Task CompleteHunkTitlesAsync(VcsRepository repository, VcsPatch patch, DiffLine[] lines,
        DiffEncoding encoding, CancellationToken token)
    {
        if (lines.Length == 0)
            return;

        // Git and Subversion cap the context after the second @@ at different byte lengths.
        var limit = repository.Kind == RepositoryKind.Git ? 80 : 50;
        var clipped = new Dictionary<int, string>();
        string? gitBlob = null;
        using var rawPatch = new StringReader(patch.Content);
        var index = -1;
        while (rawPatch.ReadLine() is { } rawLine)
        {
            token.ThrowIfCancellationRequested();
            if (index < 0 && rawLine.StartsWith("index ", StringComparison.Ordinal))
            {
                var separator = rawLine.IndexOf("..", 6, StringComparison.Ordinal);
                if (separator > 6)
                    gitBlob = rawLine[6..separator];
            }
            if (!rawLine.StartsWith("@@ ", StringComparison.Ordinal))
                continue;

            index++;
            var end = rawLine.IndexOf(" @@", 3, StringComparison.Ordinal);
            if (end < 0)
                continue;
            var suffix = rawLine[(end + 3)..].TrimStart(' ', '\t');
            if (suffix.Length >= limit)
                clipped.Add(index, suffix.TrimEnd(' ', '\t'));
        }

        if (clipped.Count > 0 && await ReadBaseAsync() is { } source)
        {
            var prefixes = clipped.Values.ToHashSet(StringComparer.Ordinal);
            var matches = new Dictionary<string, string>(StringComparer.Ordinal);
            using var baseline = new StringReader(source);
            var sourceLine = 1;
            for (var i = 0; i < lines.Length; i++)
            {
                var hunk = lines[i];
                if (!hunk.Header || !clipped.TryGetValue(hunk.HunkIndex, out var prefix))
                    continue;

                while (sourceLine < hunk.HunkStart && baseline.ReadLine() is { } line)
                {
                    token.ThrowIfCancellationRequested();
                    sourceLine++;
                    var content = line.TrimStart(' ', '\t');
                    if (content.Length < limit)
                        continue;
                    var candidate = content[..limit].TrimEnd(' ', '\t');
                    if (prefixes.Contains(candidate))
                        matches[candidate] = content.TrimEnd(' ', '\t');
                }
                if (matches.TryGetValue(prefix, out var full))
                    lines[i] = hunk with { HunkContext = VcsPatch.DecodeSourceLine(full, encoding) };
            }
        }

        var headers = Enumerable.Range(0, lines.Length).Where(index => lines[index].Header).ToArray();
        string? previousTitle = null;
        for (var i = 0; i < headers.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var header = headers[i];
            var hunk = lines[header];
            var start = i == 0 ? 0 : headers[i - 1] + 1;
            var end = i + 1 < headers.Length ? headers[i + 1] : lines.Length;
            if (hunk.HunkContext is { } title && (title == previousTitle || ShowsDeclaration(lines.AsSpan(start, end - start), title)))
                lines[header] = hunk with { HunkContext = null };
            previousTitle = hunk.HunkContext;
        }

        async Task<string?> ReadBaseAsync()
        {
            string[] arguments;
            if (repository.Kind == RepositoryKind.Git && gitBlob is not null && gitBlob.All(Uri.IsHexDigit))
                arguments = ["cat-file", "blob", gitBlob];
            else if (patch.SvnBase is { } svn)
                arguments = svn.Revision is { } revision ? ["cat", "-r", revision, "--", svn.Target] : ["cat", "--", svn.Target];
            else
                return null;

            try
            {
                var result = await RepositoryCommand.RunAsync(repository, token, arguments, null, binary: true).ConfigureAwait(false);
                return result.ExitCode == 0 ? result.Output : null;
            }
            catch (IOException)
            {
                // The patch's context is still usable when the base file can't be loaded within the preview limit.
                return null;
            }
        }
    }

    private static bool ShowsDeclaration(ReadOnlySpan<DiffLine> lines, string title)
    {
        foreach (var line in lines)
        {
            if ((line.LeftNumber.HasValue && line.Left.AsSpan().Trim().SequenceEqual(title))
                || (line.RightNumber.HasValue && line.Right.AsSpan().Trim().SequenceEqual(title)))
                return true;
        }
        return false;
    }
}
