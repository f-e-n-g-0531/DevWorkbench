using System.Globalization;
using System.Text;

namespace DevWorkbench.Desktop;

internal static class ReportMarkdown
{
    internal static string Render(CodeReportProjectEvidence[] projects, CancellationToken token)
    {
        var report = new StringBuilder()
            .AppendLine("# " + UiText.Get("代码变更报告"))
            .AppendLine()
            .AppendLine(UiText.Get("范围为两个已提交版本之间的净变更。"))
            .AppendLine();

        foreach (var project in projects)
            AppendProject(report, project.Range, project.Pair, project.Files, token);

        report.AppendLine("## " + UiText.Get("差异证据")).AppendLine();
        foreach (var project in projects)
        {
            report.AppendLine("### " + MarkdownText(project.Range.Path)).AppendLine();
            foreach (var entry in project.Files)
            {
                token.ThrowIfCancellationRequested();
                report.Append(entry.Id).Append(" · ").Append(MarkdownText(entry.File.Label)).Append(" · ")
                    .AppendLine(UiText.Get(entry.Status));
                if (entry.Sha256 is { } sha)
                    report.AppendLine("SHA-256 · " + sha);
                if (entry.Diff is { } text)
                {
                    var fence = MarkdownFence(text);
                    report.AppendLine().AppendLine(fence + "diff").AppendLine(text).AppendLine(fence);
                }
                report.AppendLine();
            }
        }
        return report.ToString();
    }

    internal static string MarkdownFence(string text)
    {
        var run = 0;
        var longest = 2;
        foreach (var character in text)
        {
            run = character == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        return new('`', longest + 1);
    }

    private static void AppendProject(StringBuilder report, CodeReportRange range, RevisionPair pair, CodeReportEvidence[] files,
        CancellationToken token)
    {
        report.Append("## ").Append(MarkdownText(range.Path)).Append(" · ").AppendLine(range.Repository.KindLabel).AppendLine();
        AppendEndpoint("A", range.Baseline.Label, pair.From, pair.SvnFromUrl);
        AppendEndpoint("B", range.Target.Label, pair.To, pair.SvnToUrl);
        report.AppendLine();
        if (files.Length == 0)
        {
            report.AppendLine(UiText.Get("两个版本的比较范围内没有变更。")).AppendLine();
            return;
        }

        report.AppendLine(UiText.Format("{0} 条变更路径", files.Length)).AppendLine();
        report.Append("| ").Append(UiText.Get("状态")).Append(" | ").Append(UiText.Get("路径")).AppendLine(" |")
            .AppendLine("| --- | --- |");
        foreach (var entry in files)
        {
            token.ThrowIfCancellationRequested();
            var file = entry.File;
            report.Append("| ").Append(MarkdownText(ReportChangeName(file))).Append(" | ").Append(MarkdownText(file.Label)).AppendLine(" |");
        }
        report.AppendLine();

        void AppendEndpoint(string side, string input, string revision, string? svnUrl)
        {
            report.Append("- **").Append(side).Append("** ").Append(MarkdownText(input)).Append(" → ");
            if (svnUrl is null)
                report.AppendLine(MarkdownText(revision));
            else
            {
                report.Append('r').Append(MarkdownText(revision));
                if (Uri.TryCreate(svnUrl, UriKind.Absolute, out var uri))
                    report.Append(" · ").Append(MarkdownText(uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)));
                report.AppendLine();
            }
        }
    }

    private static string ReportChangeName(VcsChange file) => file.Status switch
    {
        "A" => UiText.Get("新增"),
        "D" => UiText.Get("删除"),
        "R" when file.OldPath is not null => UiText.Get("重命名"),
        "R" => UiText.Get("替换"),
        "C" => UiText.Get("复制"),
        "M" => UiText.Get("修改"),
        _ => file.Status
    };

    internal static string MarkdownText(string value)
    {
        var escaped = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (character is '\r' or '\n' or '\u0085' or '\u2028' or '\u2029')
                escaped.Append(' ');
            else if (char.IsControl(character) || character is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069'
                || "&<>|*_[]#`\\!(){}~+=:".Contains(character))
                escaped.Append("&#").Append(((int)character).ToString(CultureInfo.InvariantCulture)).Append(';');
            else
                escaped.Append(character);
        }
        return escaped.ToString();
    }

    internal static string RenderRelease(CodeReportSnapshot snapshot, CodeReportAnalysis analysis)
    {
        CodeReportAi.Validate(analysis, snapshot.Projects.SelectMany(project => project.Files)
            .Where(file => file.Diff is not null).Select(file => file.Id));
        var report = new StringBuilder().AppendLine("## 1. " + UiText.Get("比较范围")).AppendLine();
        foreach (var project in snapshot.Projects)
        {
            var range = project.Range;
            var name = range.Path == "." ? range.Repository.Name : range.Path;
            report.Append("- ").Append(MarkdownText(name)).Append(" · ")
                .Append(MarkdownText(range.Baseline.Label)).Append(" → ")
                .AppendLine(MarkdownText(range.Target.Label));
        }

        AppendSection("2. " + UiText.Get("改动内容"), module => module.Changes);
        AppendSection("3. " + UiText.Get("QA测试内容"), module => module.Qa);
        if (analysis.Modules.All(module => module.Qa.Length == 0))
            report.AppendLine().AppendLine(UiText.Get("尚未列出具体测试场景。"));
        return report.ToString();

        void AppendSection(string title, Func<CodeReportModule, CodeReportFinding[]> select)
        {
            report.AppendLine().Append("## ").AppendLine(title);
            foreach (var module in analysis.Modules)
            {
                var findings = select(module);
                if (findings.Length == 0) continue;
                report.AppendLine().Append("### ").AppendLine(MarkdownText(module.Name)).AppendLine();
                foreach (var finding in findings)
                    report.Append("- ").AppendLine(MarkdownText(finding.Text));
            }
        }
    }
}
