using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record CodeReportRevision(string Id, string Label, string Scope, string Caption, string? SvnTarget = null);
internal sealed record CodeReportRange(VcsRepository Repository, string Path, CodeReportRevision Baseline, CodeReportRevision Target);
internal sealed record CodeReportEvidence(string Id, VcsChange File, string? Diff, string? Sha256, string Status);
internal sealed record CodeReportProjectEvidence(CodeReportRange Range, RevisionPair Pair, CodeReportEvidence[] Files);
internal sealed record CodeReportSnapshot(string Markdown, CodeReportProjectEvidence[] Projects);

internal static partial class VcsReader
{
    private static readonly HashSet<string> ReportAssetSuffixes = new(
        "png jpg jpeg gif webp bmp ico tga dds ktx ktx2 psd tif tiff exr hdr wav mp3 ogg flac aac m4a mp4 mov webm avi fbx gltf glb dae c3 c3_model ska sea mtl material particle zip 7z rar gz tgz tar dll exe lib obj pdb map so dylib a o class jar wasm"
            .Split(' '), StringComparer.OrdinalIgnoreCase);

    internal static async Task<CodeReportSnapshot> CollectCodeReportAsync(CodeReportRange[] ranges, DiffEncoding encoding,
        bool excludeAssets, CancellationToken token)
    {
        var report = new StringBuilder()
            .AppendLine("# " + UiText.Get("代码变更报告"))
            .AppendLine()
            .AppendLine(UiText.Get("范围为两个已提交版本之间的净变更。"))
            .AppendLine();

        var projects = new List<CodeReportProjectEvidence>();
        var remainingBytes = 8 * 1024 * 1024;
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
                var files = (await CompareFilesAsync(repository, pair, token).ConfigureAwait(false))
                    .OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ThenBy(file => file.Path, StringComparer.Ordinal).ToArray();
                AppendProject(report, range, pair, files, token);
                var evidence = new List<CodeReportEvidence>();
                foreach (var file in files)
                {
                    token.ThrowIfCancellationRequested();
                    var id = $"P{projects.Count + 1}-E{evidence.Count + 1}";
                    var entry = await CollectEvidenceAsync(id, repository, pair, file, encoding, excludeAssets, remainingBytes, token)
                        .ConfigureAwait(false);
                    evidence.Add(entry);
                    if (entry.Diff is { } diff)
                        remainingBytes -= Encoding.UTF8.GetByteCount(diff);
                }
                projects.Add(new(range, pair, evidence.ToArray()));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or System.ComponentModel.Win32Exception or System.Xml.XmlException)
            {
                throw new IOException(UiText.Format("无法采集项目 {0} 的差异。{1}", range.Path, error.Message), error);
            }
        }
        report.AppendLine("## " + UiText.Get("差异证据")).AppendLine();
        foreach (var project in projects)
        {
            report.AppendLine("### " + MarkdownText(project.Range.Path)).AppendLine();
            foreach (var entry in project.Files)
            {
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
        return new(report.ToString(), projects.ToArray());
    }

    private static async Task<CodeReportEvidence> CollectEvidenceAsync(string id, VcsRepository repository, RevisionPair pair,
        VcsChange file, DiffEncoding encoding, bool excludeAssets, int remainingBytes, CancellationToken token)
    {
        if (excludeAssets && IsExcluded(file.Path, file.IsDirectory)
            && (file.OldPath is null || IsExcluded(file.OldPath, file.IsDirectory)))
            return new(id, file, null, null, "按报告范围排除");
        if (remainingBytes == 0)
            return new(id, file, null, null, "差异超过采集容量");
        try
        {
            var patch = await ComparePatchAsync(repository, pair, file, token).ConfigureAwait(false);
            if (!patch.IsRaw || string.IsNullOrWhiteSpace(patch.Content))
                return new(id, file, null, null, "没有文本差异");
            var sha = Convert.ToHexStringLower(SHA256.HashData(patch.GetBytes()));
            if (!patch.Content.Contains("\n@@ ", StringComparison.Ordinal)
                && !patch.Content.Contains("\nProperty changes on:", StringComparison.Ordinal))
                return new(id, file, null, sha, "没有文本差异");
            var text = DisplayPatch(patch, encoding, repository.Kind, out var decodingErrors);
            if (decodingErrors)
                return new(id, file, null, sha, "差异编码无法识别");
            if (Encoding.UTF8.GetByteCount(text) > remainingBytes)
                return new(id, file, null, sha, "差异超过采集容量");
            return new(id, file, text, sha, "已采集");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return new(id, file, null, null, "差异读取失败");
        }

        static bool IsExcluded(string path, bool directory)
        {
            var parts = path.Split('/');
            var extension = Path.GetExtension(parts[^1]);
            return !directory && extension.Length > 1 && ReportAssetSuffixes.Contains(extension[1..])
                || parts.Take(directory ? parts.Length : parts.Length - 1).Contains("Test", StringComparer.Ordinal);
        }
    }

    private static string MarkdownFence(string text)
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
}
