using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace DevWorkbench.Desktop;

internal sealed record DiffLine(int? LeftNumber, string Left, int? RightNumber, string Right,
    bool Removed = false, bool Added = false, bool Header = false, int HunkIndex = -1, string? HunkContext = null,
    int HunkStart = 0)
{
    private string HunkTitle => HunkContext ?? Left;
    public string DisplayLeft => Header ? HunkTitle : Left;
    public string DisplayRight => Right;
    public string InlineText => Header ? HunkTitle : Removed ? "- " + Left : Added ? "+ " + Right : "  " + Left;

    internal static DiffLine[] ToInline(DiffLine[] paired, CancellationToken token)
    {
        var result = new List<DiffLine>(paired.Length);
        for (var start = 0; start < paired.Length;)
        {
            token.ThrowIfCancellationRequested();
            if (!paired[start].Removed && !paired[start].Added)
            {
                result.Add(paired[start++]);
                continue;
            }
            var end = start;
            while (end < paired.Length && (paired[end].Removed || paired[end].Added))
                end++;
            for (var i = start; i < end; i++)
                if (paired[i].Removed)
                    result.Add(paired[i].Added ? paired[i] with { Right = "", RightNumber = null, Added = false } : paired[i]);
            for (var i = start; i < end; i++)
                if (paired[i].Added)
                    result.Add(paired[i].Removed ? paired[i] with { Left = "", LeftNumber = null, Removed = false } : paired[i]);
            start = end;
        }
        return result.ToArray();
    }

    private static readonly Regex Hunk = new(
        @"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@", RegexOptions.CultureInvariant);

    internal static DiffLine[] Parse(string patch, CancellationToken token = default)
    {
        const int rowLimit = 20_000;
        using var reader = new StringReader(patch);
        var rows = new List<DiffLine>();
        var removed = new List<(int Number, string Text)>();
        var added = new List<(int Number, string Text)>();
        var left = 0;
        var right = 0;
        var leftRemaining = 0;
        var rightRemaining = 0;
        var hunkIndex = -1;

        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (rows.Count + Math.Max(removed.Count, added.Count) >= rowLimit)
                return [];
            if (line.StartsWith("@@ ", StringComparison.Ordinal) && Hunk.Match(line) is { Success: true } header)
            {
                FlushChanges();
                hunkIndex++;
                left = Number(header.Groups[1]);
                leftRemaining = Number(header.Groups[2]);
                right = Number(header.Groups[3]);
                rightRemaining = Number(header.Groups[4]);
                var context = line.AsSpan(header.Length).Trim();
                rows.Add(new(null, header.Value, null, "", Header: true, HunkIndex: hunkIndex,
                    HunkContext: context.IsEmpty ? null : context.ToString(), HunkStart: left));
                continue;
            }
            if (leftRemaining == 0 && rightRemaining == 0 || line.Length == 0)
                continue;

            switch (line[0])
            {
                case '-' when leftRemaining > 0:
                    removed.Add((left++, line[1..]));
                    leftRemaining--;
                    break;
                case '+' when rightRemaining > 0:
                    added.Add((right++, line[1..]));
                    rightRemaining--;
                    break;
                case ' ' when leftRemaining > 0 && rightRemaining > 0:
                    FlushChanges();
                    var text = line[1..];
                    rows.Add(new(left++, text, right++, text, HunkIndex: hunkIndex));
                    leftRemaining--;
                    rightRemaining--;
                    break;
            }
        }
        FlushChanges();
        return rows.ToArray();

        void FlushChanges()
        {
            for (var i = 0; i < Math.Max(removed.Count, added.Count); i++)
            {
                (int Number, string Text)? before = i < removed.Count ? removed[i] : null;
                (int Number, string Text)? after = i < added.Count ? added[i] : null;
                rows.Add(new(before?.Number, before?.Text ?? "", after?.Number, after?.Text ?? "",
                    Removed: before.HasValue, Added: after.HasValue, HunkIndex: hunkIndex));
            }
            removed.Clear();
            added.Clear();
        }
    }

    private static int Number(Group group) =>
        int.TryParse(group.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 1;
}
