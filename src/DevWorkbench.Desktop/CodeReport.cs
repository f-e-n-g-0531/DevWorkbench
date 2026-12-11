using System.Globalization;
using System.IO;
using System.Text;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record CodeReportRevision(string Id, string Label, string Scope, string Caption, string? SvnTarget = null);
internal sealed record CodeReportRange(VcsRepository Repository, string Path, CodeReportRevision Baseline, CodeReportRevision Target);

internal static partial class VcsReader
{
    internal static async Task<string> BuildCodeReportAsync(CodeReportRange[] ranges, CancellationToken token)
    {
        var report = new StringBuilder()
            .AppendLine("# " + UiText.Get("代码变更报告"))
            .AppendLine()
            .AppendLine(UiText.Get("范围为两个已提交版本之间的净变更。"))
            .AppendLine();

        foreach (var range in ranges)
        {
            token.ThrowIfCancellationRequested();
            var repository = range.Repository;
            try
            {
                if (repository.Kind == RepositoryKind.Git)
                    await RequireGitRootAsync(repository, token).ConfigureAwait(false);
                else if (!Directory.Exists(Path.Combine(repository.Path, ".svn")))
                    throw new InvalidDataException(UiText.Get("项目目录已不是 SVN 工作副本。"));

                var pair = repository.Kind == RepositoryKind.Git
                    ? new RevisionPair(range.Baseline.Id, range.Target.Id)
                    : await ResolveSvnComparisonAsync(repository, range.Baseline.Id, range.Target.Id, token,
                        fromTarget: range.Baseline.SvnTarget, toTarget: range.Target.SvnTarget).ConfigureAwait(false);
                var files = await CompareFilesAsync(repository, pair, token).ConfigureAwait(false);
                AppendProject(report, range, pair, files, token);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or System.ComponentModel.Win32Exception or System.Xml.XmlException)
            {
                throw new IOException(UiText.Format("无法采集项目 {0} 的差异。{1}", range.Path, error.Message), error);
            }
        }
        return report.ToString();
    }

    private static void AppendProject(StringBuilder report, CodeReportRange range, RevisionPair pair, VcsChange[] files,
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
        foreach (var file in files.OrderBy(change => change.Path, StringComparer.OrdinalIgnoreCase).ThenBy(change => change.Path, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var status = file.Status switch
            {
                "A" => UiText.Get("新增"),
                "D" => UiText.Get("删除"),
                "R" when file.OldPath is not null => UiText.Get("重命名"),
                "R" => UiText.Get("替换"),
                "C" => UiText.Get("复制"),
                "M" => UiText.Get("修改"),
                _ => file.Status
            };
            report.Append("| ").Append(MarkdownText(status)).Append(" | ").Append(MarkdownText(file.Label)).AppendLine(" |");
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

    private static string MarkdownText(string value)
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
}
