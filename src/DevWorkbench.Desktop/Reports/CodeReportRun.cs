using System.IO;

namespace DevWorkbench.Desktop;

internal sealed record CodeReportRunKey(string ProfileId, Uri Address, AiReviewProtocol Protocol,
    AiReviewModel Model, string Prompt);

internal sealed class CodeReportRun(CodeReportRunKey key, CodeReportBatch[] batches)
{
    private readonly List<CodeReportAnalysis> _completed = [];
    internal CodeReportRunKey Key => key;
    internal int Completed => _completed.Count;
    internal int Total => batches.Length;
    internal IEnumerable<CodeReportBatch> Remaining => batches.Skip(Completed);

    internal AiReviewConfirmation Confirmation(CodeReportSnapshot snapshot, AiReviewSettings settings)
    {
        var projects = snapshot.Projects.Select(project => project.Range.Path).ToArray();
        var pending = Remaining.ToArray();
        var evidenceCount = pending.SelectMany(batch => batch.EvidenceIds).Distinct(StringComparer.Ordinal).Count();
        var scope = UiText.Format("发布报告 · {0} 个项目、{1} 条文本证据、{2} 次请求，预计输入 {3:N0} Token · {4}",
            projects.Length, evidenceCount, pending.Length, pending.Sum(batch => (long)batch.InputTokens), string.Join("、", projects));
        if (Completed > 0)
            scope += " · " + UiText.Format("已完成 {0}/{1} 批，本次仅发送剩余内容。", Completed, Total);
        return AiReviewConfirmation.Create(scope, settings, "") with { PayloadBytes = pending.Sum(batch => batch.RequestBytes) };
    }

    internal async Task<CodeReportAnalysis> AnalyzeAsync(
        Func<CodeReportBatch, CancellationToken, Task<CodeReportAnalysis>> send,
        IProgress<int> progress, CancellationToken token)
    {
        while (Completed < Total)
        {
            token.ThrowIfCancellationRequested();
            var batch = batches[Completed];
            progress.Report(Completed + 1);
            try
            {
                var analysis = await send(batch, token).ConfigureAwait(false);
                CodeReportAi.Validate(analysis, batch.EvidenceIds);
                _completed.Add(analysis);
            }
            catch (Exception error) when (error is AiReviewTimeoutException or InvalidDataException)
            {
                token.ThrowIfCancellationRequested();
                throw new InvalidDataException(UiText.Format(
                    "第 {0}/{1} 批失败。{2} 已完成 {3} 批，再次生成将从本批继续。",
                    Completed + 1, Total, error.Message, Completed), error);
            }
        }
        token.ThrowIfCancellationRequested();
        return CodeReportAi.Combine(_completed);
    }
}
