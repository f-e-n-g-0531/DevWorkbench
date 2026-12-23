using System.IO;
using System.Security.Cryptography;
using System.Text;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record CodeReportRevision(string Id, string Label, string Scope, string Caption, string? SvnTarget = null);
internal sealed record CodeReportRange(VcsRepository Repository, string Path, CodeReportRevision Baseline, CodeReportRevision Target);
internal sealed record CodeReportEvidence(string Id, VcsChange File, string? Diff, string? Sha256, string Status);
internal sealed record CodeReportProjectEvidence(CodeReportRange Range, RevisionPair Pair, CodeReportEvidence[] Files);
internal sealed record CodeReportSnapshot(string Markdown, CodeReportProjectEvidence[] Projects, DiffEncoding Encoding = DiffEncoding.Auto);

internal static class CodeReportCollector
{
    internal static async Task<CodeReportSnapshot> CollectAsync(CodeReportRange[] ranges, DiffEncoding encoding,
        DiffFilters filters, CancellationToken token)
    {
        var projects = new List<CodeReportProjectEvidence>();
        var remainingBytes = 8 * 1024 * 1024;
        foreach (var range in ranges)
        {
            token.ThrowIfCancellationRequested();
            var repository = range.Repository;
            try
            {
                if (repository.Kind == RepositoryKind.Git)
                    await GitRepositoryState.RequireRootAsync(repository, token).ConfigureAwait(false);
                else if (!Directory.Exists(Path.Combine(repository.Path, ".svn")))
                    throw new InvalidDataException(UiText.Get("项目目录已不是 SVN 工作副本。"));

                var pair = repository.Kind == RepositoryKind.Git
                    ? new RevisionPair(range.Baseline.Id, range.Target.Id)
                    : await VcsCompare.ResolveSvnComparisonAsync(repository, range.Baseline.Id, range.Target.Id, token,
                        fromTarget: range.Baseline.SvnTarget, toTarget: range.Target.SvnTarget).ConfigureAwait(false);
                var files = (await VcsCompare.CompareFilesAsync(repository, pair, token).ConfigureAwait(false))
                    .OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ThenBy(file => file.Path, StringComparer.Ordinal).ToArray();
                var evidence = new List<CodeReportEvidence>();
                foreach (var file in files)
                {
                    token.ThrowIfCancellationRequested();
                    var id = $"P{projects.Count + 1}-E{evidence.Count + 1}";
                    var entry = await CollectEvidenceAsync(id, repository, pair, file, encoding, filters, remainingBytes, token)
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
        var collected = projects.ToArray();
        return new(ReportMarkdown.Render(collected, token), collected, encoding);
    }

    private static async Task<CodeReportEvidence> CollectEvidenceAsync(string id, VcsRepository repository, RevisionPair pair,
        VcsChange file, DiffEncoding encoding, DiffFilters filters, int remainingBytes, CancellationToken token)
    {
        if (filters.Excludes(file))
            return new(id, file, null, null, "按报告范围排除");
        if (remainingBytes == 0)
            return new(id, file, null, null, "差异超过采集容量");
        try
        {
            var patch = await PatchPreview.ComparePatchAsync(repository, pair, file, token).ConfigureAwait(false);
            if (!patch.IsRaw || string.IsNullOrWhiteSpace(patch.Content))
                return new(id, file, null, null, "没有文本差异");
            var sha = Convert.ToHexString(SHA256.HashData(patch.GetBytes())).ToLowerInvariant();
            if (!patch.Content.Contains("\n@@ ", StringComparison.Ordinal)
                && !patch.Content.Contains("\nProperty changes on:", StringComparison.Ordinal))
                return new(id, file, null, sha, "没有文本差异");
            var text = PatchPreview.DisplayPatch(patch, encoding, repository.Kind, out var decodingErrors);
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
    }
}
