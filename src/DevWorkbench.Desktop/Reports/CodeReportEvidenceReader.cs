using System.IO;
using System.Net;

namespace DevWorkbench.Desktop;

// Read the saved evidence, including workspaces created before snapshot reuse.
// The path table supplies change kinds. Only the matching fenced blocks are AI input.
internal sealed class CodeReportEvidenceReader(string markdown)
{
    private int _position;
    private readonly string _newline = markdown.StartsWith("# 代码变更报告\r\n", StringComparison.Ordinal)
        || markdown.StartsWith("# Code Change Report\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    internal CodeReportSnapshot Read(IEnumerable<CodeReportRange> ranges, DiffEncoding encoding, CancellationToken token)
    {
        var remaining = ranges.ToDictionary(range =>
            $"## {ReportMarkdown.MarkdownText(range.Path)} · {range.Repository.KindLabel}", StringComparer.Ordinal);
        var projects = new List<CodeReportProjectEvidence>();
        Require(Line() is "# 代码变更报告" or "# Code Change Report");
        SkipBlank();
        Line(); // Description
        SkipBlank();
        while (remaining.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            if (!remaining.Remove(Line(), out var range)) throw Invalid();
            SkipBlank();
            Require(Line().StartsWith("- **A** ", StringComparison.Ordinal));
            Require(Line().StartsWith("- **B** ", StringComparison.Ordinal));
            SkipBlank();
            var summary = Line();
            SkipBlank();
            var files = new List<CodeReportEvidence>();
            if (summary is not ("两个版本的比较范围内没有变更。" or "There are no changes between these revisions."))
            {
                Require(Line() is "| 状态 | 路径 |" or "| Status | Path |");
                Require(Line() == "| --- | --- |");
                while (Line() is { Length: > 0 } row)
                {
                    var columns = row.Split('|');
                    Require(columns.Length == 4 && columns[2].Length >= 2);
                    var label = WebUtility.HtmlDecode(columns[2][1..^1]);
                    var change = columns[1].Trim() switch
                    {
                        "新增" or "Added" => "A",
                        "修改" or "Modified" => "M",
                        "删除" or "Delete" => "D",
                        "重命名" or "Renamed" or "替换" or "Replaced" => "R",
                        "复制" or "Copy" => "C",
                        { Length: 1 } code => code,
                        _ => throw Invalid()
                    };
                    var split = change is "R" or "C" ? label.IndexOf(" → ", StringComparison.Ordinal) : -1;
                    var file = split < 0 ? new VcsChange(label, change, ChangeArea.History)
                        : new VcsChange(label[(split + 3)..], change, ChangeArea.History, label[..split]);
                    files.Add(new($"P{projects.Count + 1}-E{files.Count + 1}", file, null, null, ""));
                }
                Require(summary == $"{files.Count} 条变更路径" || summary == $"{files.Count} changed paths");
            }
            projects.Add(new(range, new(range.Baseline.Id, range.Target.Id), files.ToArray()));
        }

        Require(Line() is "## 差异证据" or "## Diff Evidence");
        SkipBlank();
        foreach (var project in projects)
        {
            Require(Line() == "### " + ReportMarkdown.MarkdownText(project.Range.Path));
            SkipBlank();
            for (var i = 0; i < project.Files.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var entry = project.Files[i];
                var prefix = $"{entry.Id} · {ReportMarkdown.MarkdownText(entry.File.Label)} · ";
                var header = Line();
                Require(header.StartsWith(prefix, StringComparison.Ordinal));
                var status = header[prefix.Length..] switch
                {
                    "已采集" or "Collected" => "已采集",
                    "按报告范围排除" or "Excluded from report scope" => "按报告范围排除",
                    "差异超过采集容量" or "Diff exceeded the collection limit" => "差异超过采集容量",
                    "没有文本差异" or "No text diff" => "没有文本差异",
                    "差异编码无法识别" or "Diff encoding could not be determined" => "差异编码无法识别",
                    "差异读取失败" or "Diff could not be read" => "差异读取失败",
                    _ => throw Invalid()
                };
                string? hash = null;
                var next = Line();
                if (next.StartsWith("SHA-256 · ", StringComparison.Ordinal))
                {
                    hash = next["SHA-256 · ".Length..];
                    Require(hash.Length == 64 && hash.All(char.IsAsciiHexDigit));
                    SkipBlank();
                }
                else Require(next.Length == 0);
                string? diff = null;
                if (status == "已采集")
                {
                    Require(hash is not null);
                    var opening = Line();
                    Require(opening.Length >= 7 && opening.EndsWith("diff", StringComparison.Ordinal)
                        && opening.AsSpan(..^4).IndexOfAnyExcept('`') < 0);
                    var closing = _newline + opening[..^4] + _newline;
                    var end = markdown.IndexOf(closing, _position, StringComparison.Ordinal);
                    Require(end > _position);
                    diff = markdown[_position..end];
                    _position = end + closing.Length;
                    SkipBlank();
                }
                project.Files[i] = entry with { Status = status, Diff = diff, Sha256 = hash };
            }
        }
        Require(_position == markdown.Length);
        return new(markdown, projects.ToArray(), encoding);
    }

    private string Line()
    {
        var end = markdown.IndexOf(_newline, _position, StringComparison.Ordinal);
        if (end < 0) throw Invalid();
        var line = markdown[_position..end];
        _position = end + _newline.Length;
        return line;
    }

    private void SkipBlank() => Require(Line().Length == 0);
    private static void Require(bool valid)
    {
        if (!valid) throw Invalid();
    }

    private static InvalidDataException Invalid() => new(UiText.Get("无法读取报告文件。"));
}
