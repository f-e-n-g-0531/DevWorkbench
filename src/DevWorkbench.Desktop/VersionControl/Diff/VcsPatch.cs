using System.Text;

namespace DevWorkbench.Desktop;

internal enum DiffEncoding { Auto, Utf8, Gbk }

internal sealed record VcsPatch(string Content, bool IsRaw = true, (string Target, string? Revision)? SvnBase = null)
{
    internal static readonly VcsPatch ContentPreview = new("", IsRaw: false) { RequiresContentRead = true };
    private bool RequiresContentRead { get; init; }
    internal bool IsTextPreview { get; init; }
    internal bool EncodingFallback { get; init; }
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Encoding Gbk = LegacyEncoding(936);
    private static readonly Encoding Gb18030 = LegacyEncoding(54936);

    // Latin-1 maps command stdout one to one. The original bytes are used for Git apply and patch export.
    public byte[] GetBytes() => Encoding.Latin1.GetBytes(Content);

    // Only the four metadata lines may be replaced by the path summary. Keep mode changes
    // and multi-file patches visible, even if one of their files is a complete rename.
    internal bool IsPureRename
    {
        get
        {
            if (!IsRaw || !Content.StartsWith("diff --git ", StringComparison.Ordinal))
                return false;
            var lines = Content.AsSpan().TrimEnd("\r\n").EnumerateLines();
            return lines.MoveNext()
                && lines.MoveNext() && lines.Current is "similarity index 100%"
                && lines.MoveNext() && lines.Current.StartsWith("rename from ", StringComparison.Ordinal)
                && lines.MoveNext() && lines.Current.StartsWith("rename to ", StringComparison.Ordinal)
                && !lines.MoveNext();
        }
    }

    internal bool IsBinary
    {
        get
        {
            if (!IsRaw)
                return RequiresContentRead;
            foreach (var line in Content.AsSpan().EnumerateLines())
            {
                if (line is "GIT binary patch" or "Cannot display: file marked as a binary type."
                    || line.StartsWith("svn:mime-type = ", StringComparison.Ordinal) || line.StartsWith("(svn:mime-type = ", StringComparison.Ordinal)
                    || line.StartsWith("Binary files ", StringComparison.Ordinal)
                    && line.EndsWith(" differ", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
    }

    internal static string DecodeSourceLine(string line, DiffEncoding encoding)
    {
        var bytes = Encoding.Latin1.GetBytes(line);
        return Decode(bytes, encoding, metadataEncoding: null) ?? Encoding.UTF8.GetString(bytes);
    }

    public string Display(DiffEncoding encoding, Encoding? metadataEncoding, out bool hasDecodingErrors)
    {
        hasDecodingErrors = false;
        if (!IsRaw)
            return Content;

        var inHunk = false;
        var lines = Content.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var hunkHeader = line.StartsWith("@@ ", StringComparison.Ordinal);
            if (hunkHeader)
                inHunk = true;
            else if (line.StartsWith("diff --git ", StringComparison.Ordinal) || line.StartsWith("Index: ", StringComparison.Ordinal))
                inHunk = false;
            var body = inHunk && line.Length > 0 && line[0] is '+' or '-' or ' ';
            var bytes = Encoding.Latin1.GetBytes(line);
            var decoded = Decode(bytes, body || hunkHeader ? encoding : DiffEncoding.Auto, body ? null : metadataEncoding);
            hasDecodingErrors |= decoded is null;
            lines[i] = decoded ?? Encoding.UTF8.GetString(bytes);
        }
        return string.Join('\n', lines);
    }

    private static string? Decode(byte[] bytes, DiffEncoding encoding, Encoding? metadataEncoding)
    {
        // A patch line puts a +/-/space marker before the original BOM.
        var bom = bytes.Length > 0 && bytes[0] is (byte)'+' or (byte)'-' or (byte)' ' ? 1 : 0;
        if (bytes.AsSpan(bom).StartsWith("\uFEFF"u8))
            return TryDecode(Utf8, bytes);

        return encoding switch
        {
            DiffEncoding.Utf8 => TryDecode(Utf8, bytes),
            DiffEncoding.Gbk => TryDecode(Gbk, bytes) ?? TryDecode(Gb18030, bytes),
            _ => TryDecode(Utf8, bytes) ?? (metadataEncoding is null ? null : TryDecode(metadataEncoding, bytes))
                ?? TryDecode(Gbk, bytes) ?? TryDecode(Gb18030, bytes)
        };
    }

    private static Encoding LegacyEncoding(int codePage) =>
        CodePagesEncodingProvider.Instance.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;

    private static string? TryDecode(Encoding encoding, byte[] bytes)
    {
        try { return encoding.GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
    }
}
