using System.Text;
using DiffPlex;
using DiffPlex.Chunkers;
using DiffPlex.Model;

namespace DevWorkbench.Desktop;

// This projection is for display only. It never supplies bytes to git apply.
internal static class DecodedTextComparison
{
    internal const int Limit = 2 * 1024 * 1024;
    private static readonly Encoding Utf16Le = new UnicodeEncoding(false, false, true);
    private static readonly Encoding Utf16Be = new UnicodeEncoding(true, false, true);
    private static readonly Encoding Utf32Le = new UTF32Encoding(false, false, true);
    private static readonly Encoding Utf32Be = new UTF32Encoding(true, false, true);
    private static readonly Encoding Gb18030 = CodePagesEncodingProvider.Instance.GetEncoding(54936,
        EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;

    internal static VcsPatch? Compare(FileComparisonSide before, FileComparisonSide after,
        DiffEncoding encoding, DiffOptions options, CancellationToken token)
    {
        if (before.Length > Limit || after.Length > Limit) return null;
        var left = Decode(before.Bytes, encoding);
        var right = Decode(after.Bytes, encoding);
        if (left is null || right is null)
        {
            if (encoding == DiffEncoding.Auto) return null;
            // Keep the encoding picker available when a forced encoding fails.
            var fallback = Compare(before, after, DiffEncoding.Auto, options, token);
            return fallback is null ? null : fallback with { EncodingFallback = true };
        }
        token.ThrowIfCancellationRequested();
        var display = BuildDiff(left, right, options, token);
        return new(display, IsRaw: false) { IsTextPreview = true };
    }

    internal static string? Decode(ReadOnlySpan<byte> bytes, DiffEncoding choice)
    {
        if (bytes.IsEmpty) return "";
        try
        {
            string text;
            if (bytes.StartsWith("\uFEFF"u8)) text = RepositoryCommand.StrictUtf8.GetString(bytes[3..]);
            else if (bytes.StartsWith((ReadOnlySpan<byte>)[0xff, 0xfe, 0, 0])) text = Utf32Le.GetString(bytes[4..]);
            else if (bytes.StartsWith((ReadOnlySpan<byte>)[0, 0, 0xfe, 0xff])) text = Utf32Be.GetString(bytes[4..]);
            else if (bytes.StartsWith((ReadOnlySpan<byte>)[0xff, 0xfe])) text = Utf16Le.GetString(bytes[2..]);
            else if (bytes.StartsWith((ReadOnlySpan<byte>)[0xfe, 0xff])) text = Utf16Be.GetString(bytes[2..]);
            else if (bytes.Contains((byte)0))
            {
                var sample = bytes[..Math.Min(8192, bytes.Length)];
                int odd = 0, even = 0;
                for (int i = 0; i + 1 < sample.Length; i += 2)
                {
                    if (sample[i] == 0) even++;
                    if (sample[i + 1] == 0) odd++;
                }
                if (Math.Max(odd, even) < Math.Max(2, sample.Length / 16) || Math.Min(odd, even) * 4 > Math.Max(odd, even))
                    return null;
                text = (odd > even ? Utf16Le : Utf16Be).GetString(bytes);
            }
            else if (choice == DiffEncoding.Gbk) text = Gb18030.GetString(bytes);
            else
            {
                try { text = RepositoryCommand.StrictUtf8.GetString(bytes); }
                catch (DecoderFallbackException) when (choice == DiffEncoding.Auto) { text = Gb18030.GetString(bytes); }
            }
            foreach (var ch in text)
                if (char.IsControl(ch) && ch is not ('\t' or '\r' or '\n' or '\f')) return null;
            return text;
        }
        catch (DecoderFallbackException) { return null; }
    }

    private static string BuildDiff(string left, string right, DiffOptions options, CancellationToken token)
    {
        left = left.ReplaceLineEndings("\n");
        right = right.ReplaceLineEndings("\n");
        if (left == right)
            return UiText.Get("文件字节有变化，当前视图中的内容相同。");

        var chunker = new LineEndingsPreservingChunker();
        var a = chunker.Chunk(left);
        var b = chunker.Chunk(right);
        var changes = FindChanges(left, right, a, b, options.IgnoreWhitespace, chunker, token);
        if (changes.Length == 0)
            return UiText.Get("忽略空白后没有差异。");
        var output = new StringBuilder();
        void Append(char prefix, string line)
        {
            output.Append(prefix).Append(line);
            if (!line.EndsWith('\n'))
                output.AppendLine().AppendLine(@"\ No newline at end of file");
        }
        var context = options.Context;
        for (var i = 0; i < changes.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var first = changes[i];
            int startA = Math.Max(0, first.DeleteStartA - context), startB = Math.Max(0, first.InsertStartB - context);
            var end = i;
            while (end + 1 < changes.Length && changes[end + 1].DeleteStartA <=
                changes[end].DeleteStartA + changes[end].DeleteCountA + 2 * context)
                end++;
            var last = changes[end];
            int endA = Math.Min(a.Count, last.DeleteStartA + last.DeleteCountA + context);
            int endB = Math.Min(b.Count, last.InsertStartB + last.InsertCountB + context);
            var oldLine = startA == endA ? startA : startA + 1;
            var newLine = startB == endB ? startB : startB + 1;
            output.AppendLine(FormattableString.Invariant($"@@ -{oldLine},{endA - startA} +{newLine},{endB - startB} @@"));
            var line = startA;
            for (; i <= end; i++)
            {
                var block = changes[i];
                while (line < block.DeleteStartA) Append(' ', a[line++]);
                while (line < block.DeleteStartA + block.DeleteCountA) Append('-', a[line++]);
                for (int j = block.InsertStartB; j < block.InsertStartB + block.InsertCountB; j++)
                    Append('+', b[j]);
            }
            i = end;
            while (line < endA) Append(' ', a[line++]);
        }
        return output.ToString();
    }

    private static DiffBlock[] FindChanges(string left, string right, IReadOnlyList<string> a, IReadOnlyList<string> b,
        bool ignoreWhitespace, IChunker chunker, CancellationToken token)
    {
        // Bound worst-case edit distance on unrelated generated files. Preserve the
        // matching prefix/suffix and show the whole changed region in that case.
        bool Same(string x, string y) => x == y || ignoreWhitespace && RemoveSpaces(x) == RemoveSpaces(y);
        int start = 0, endA = a.Count, endB = b.Count;
        while (start < Math.Min(endA, endB) && Same(a[start], b[start])) start++;
        while (endA > start && endB > start && Same(a[endA - 1], b[endB - 1]))
        {
            endA--;
            endB--;
        }
        token.ThrowIfCancellationRequested();
        if (start == endA && start == endB) return [];
        if (start == endA || start == endB || (endA - start) + (endB - start) > 12_000)
            return [new DiffBlock(start, endA - start, start, endB - start)];

        static string RemoveSpaces(string text) =>
            string.Concat(text.Where(ch => ch == '\n' || !char.IsWhiteSpace(ch)));
        return Differ.Instance.CreateDiffs(ignoreWhitespace ? RemoveSpaces(left) : left,
            ignoreWhitespace ? RemoveSpaces(right) : right, false, false, chunker).DiffBlocks.ToArray();
    }
}
