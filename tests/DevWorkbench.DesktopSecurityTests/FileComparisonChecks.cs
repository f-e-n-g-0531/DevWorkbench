using System.Text;
using DevWorkbench.Desktop;

internal static class FileComparisonChecks
{
    internal static void Verify()
    {
        var gbk = CodePagesEncodingProvider.Instance.GetEncoding(936)!;
        const string old = "echo 开始\r\necho 旧版本\r\n";
        const string current = "echo 开始\r\necho 新版本\r\n";
        foreach (var encoding in new[] { gbk, Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF32 })
        {
            var before = Side(encoding, old);
            var after = Side(encoding, current);
            var patch = DecodedTextComparison.Compare(before, after, DiffEncoding.Auto, DiffOptions.Default, default);
            if (patch is not { IsRaw: false, IsTextPreview: true }
                || DiffLine.Parse(patch.Content) is not [_, _, { LeftNumber: 2, RightNumber: 2, Left: "echo 旧版本", Right: "echo 新版本" }])
                throw new InvalidOperationException($"Bad script comparison for {encoding.WebName}.");
        }

        var missing = new FileComparisonSide(0, null, []);
        var script = Side(Encoding.Unicode, current);
        var added = DecodedTextComparison.Compare(missing, script, DiffEncoding.Auto, DiffOptions.Default, default)!;
        var deleted = DecodedTextComparison.Compare(script, missing, DiffEncoding.Auto, DiffOptions.Default, default)!;
        if (DiffLine.Parse(added.Content).Count(row => row.Added) != 2
            || DiffLine.Parse(deleted.Content).Count(row => row.Removed) != 2)
            throw new InvalidOperationException("A terminal newline must not add an empty line.");

        var spaces = DecodedTextComparison.Compare(script, Side(Encoding.Unicode, current.Replace("echo ", "echo   ")),
            DiffEncoding.Auto, new DiffOptions(3, true), default)!;
        if (DiffLine.Parse(spaces.Content).Length != 0)
            throw new InvalidOperationException("Ignoring whitespace must include internal spaces.");

        if (DecodedTextComparison.Decode(Encoding.BigEndianUnicode.GetBytes(current), DiffEncoding.Auto) != current
            || DecodedTextComparison.Decode([0, 0, 0, 1, 0, 0, 2, 3], DiffEncoding.Auto) is not null
            || !new VcsPatch("Cannot display: file marked as a binary type.\n").IsBinary)
            throw new InvalidOperationException("Binary and BOM-less script detection failed.");

        static FileComparisonSide Side(Encoding encoding, string text)
        {
            byte[] bytes = [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];
            return new(bytes.Length, "present", bytes);
        }
    }
}
