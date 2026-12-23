using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Xml;

namespace DevWorkbench.Desktop;

internal sealed record AiReviewConfirmation(string ServiceAddress, string ServiceHost, string Model,
    string RepositoryScope, string RangeHint, int PayloadBytes)
{
    internal string PayloadSize => AiReviewWorkflow.FormatPayloadSize(PayloadBytes);

    internal static AiReviewConfirmation Create(string scope, AiReviewSettings settings, string patch, string? language = null)
    {
        if (settings.ActiveProfile is not { IsConfigured: true, RequestAddress: { } address, DefaultModel: { } model } profile)
            throw new InvalidDataException(UiText.Get("请先配置 AI 接口地址和模型。"));
        AiCodeReview.CheckCapacity(patch.Length);
        var payload = patch.Length == 0 ? [] : AiCodeReview.CreateRequestBody(profile, model, patch, language ?? AiReviewWorkflow.ReviewLanguage);
        if (payload.Length > 0 && (payload.Length > 8 * 1024 * 1024
            || AiTokenBudget.ForModel(model).CountTokens(Encoding.UTF8.GetString(payload))
                + (long)(model.MaxOutputTokens ?? 4096) + 1024 > (model.ContextTokens ?? 64000)))
            throw new InvalidDataException(UiText.Get("审查内容超过容量，请缩小选择范围。"));
        return new(address.AbsoluteUri, address.Host, model.Label, scope,
            AiReviewWorkflow.BuildRepositoryScopeHint(scope), payload.Length);
    }
}

internal enum AiReviewStage { Collecting, Confirming, WaitingForAi, Completed, Failed, Cancelled, TimedOut }

internal sealed record AiReviewProgress(AiReviewStage Stage, string Status);

internal sealed record AiReviewRunResult(AiReviewStage Stage, AiReviewReport? Report, string Message);

internal static class AiReviewWorkflow
{
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(3);

    internal static async Task<AiReviewRunResult> RunAsync(string scope, AiReviewSettings settings,
        Func<CancellationToken, Task<string>> collect,
        Func<AiReviewConfirmation, CancellationToken, Task<bool>> confirm,
        CancellationToken cancellationToken, IProgress<AiReviewProgress>? progress = null, TimeSpan? timeout = null)
    {
        var sent = false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(timeout ?? DefaultTimeout);
        try
        {
            progress?.Report(new(AiReviewStage.Collecting, UiText.Get("正在收集差异…")));
            var patch = await collect(budget.Token);
            budget.Token.ThrowIfCancellationRequested();
            AiServiceClient.CheckInputSize(patch);

            progress?.Report(new(AiReviewStage.Confirming, UiText.Get("本地差异已收集，等待发送确认…")));
            var language = ReviewLanguage;
            var confirmation = await Task.Run(() => AiReviewConfirmation.Create(scope, settings, patch, language), budget.Token);
            budget.Token.ThrowIfCancellationRequested();
            if (!await confirm(confirmation, budget.Token))
                return Result(AiReviewStage.Cancelled, UiText.Get("已取消发送，未发送任何内容。"));

            budget.Token.ThrowIfCancellationRequested();
            sent = true;
            progress?.Report(new(AiReviewStage.WaitingForAi, UiText.Get("正在等待 AI 审查…")));
            var report = await AiCodeReview.ReviewAsync(settings.ActiveProfile!, patch, language, budget.Token);
            budget.Token.ThrowIfCancellationRequested();
            return Result(AiReviewStage.Completed, UiText.Get("审查完成。"), report);
        }
        catch (OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested)
                return Result(AiReviewStage.Cancelled, sent
                    ? UiText.Get("已取消等待 AI 响应；请求可能已发送。")
                    : UiText.Get("已取消审查，未发送任何内容。"));
            if (budget.IsCancellationRequested)
                return Result(AiReviewStage.TimedOut, sent
                    ? UiText.Get("等待 AI 审查超时；请求可能已发送，请勿立即重复发送。")
                    : UiText.Get("审查超时，未发送任何内容。"));
            return Result(AiReviewStage.Cancelled, UiText.Get("已取消审查，未发送任何内容。"));
        }
        catch (AiReviewTimeoutException error)
        {
            return Result(AiReviewStage.TimedOut, error.Message);
        }
        catch (InvalidDataException error)
        {
            return Result(AiReviewStage.Failed, error.Message);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or XmlException
                                      or HttpRequestException)
        {
            return Result(AiReviewStage.Failed, UiText.Get("审查失败，无法读取本地差异或配置。请检查文件权限后重试。"));
        }
        catch (Exception)
        {
            return Result(AiReviewStage.Failed, UiText.Get("审查失败。请检查配置和网络后重试。"));
        }
    }

    internal static string BuildRepositoryScopeHint(string scope)
    {
        var separator = scope.IndexOf(" · ", StringComparison.Ordinal);
        if (separator < 0)
            return scope.Contains("提交", StringComparison.Ordinal) || scope.Contains("commit", StringComparison.OrdinalIgnoreCase)
                ? UiText.Get("按所选提交/修订收集差异。")
                : UiText.Get("按所选文件收集差异。");
        return separator + 3 >= scope.Length ? UiText.Get("按所选范围收集差异。") : scope[(separator + 3)..];
    }

    internal static string BuildFileRangeHint(IEnumerable<string> files)
    {
        var labels = files.Distinct(StringComparer.Ordinal).ToArray();
        if (labels.Length == 0)
            return UiText.Get("未选择文件。");
        var shown = string.Join("、", labels.Take(5));
        return labels.Length <= 5
            ? UiText.Format("{0} 个文件 · {1}", labels.Length, shown)
            : UiText.Format("{0} 个文件 · {1} 等", labels.Length, shown);
    }

    internal static string BuildCommitRangeHint(IEnumerable<string> ids, string? parent = null)
    {
        var shortIds = ids.Select(ShortId).Distinct(StringComparer.Ordinal).ToArray();
        if (shortIds.Length == 0)
            return UiText.Get("未选择提交或修订。");
        var shown = string.Join("、", shortIds.Take(6));
        var range = shortIds.Length == 1
            ? UiText.Format("提交/修订 {0}", shown)
            : UiText.Format("{0} 个提交/修订 · {1}{2}", shortIds.Length, shown, shortIds.Length > 6 ? " …" : "");
        return parent is null ? range : UiText.Format("{0} · 父提交 {1}", range, ShortId(parent));
    }

    internal static string FormatPayloadSize(int bytes) => bytes < 1024
        ? UiText.Format("{0} 字节", bytes)
        : UiText.Format("{0:0.0} KiB（{1:N0} 字节）", bytes / 1024d, bytes);

    private static string ShortId(string id) => id.Length <= 10 ? id : id[..10];

    internal static string ReviewLanguage => UiText.Language == UiText.English ? "English" : "Simplified Chinese";

    private static AiReviewRunResult Result(AiReviewStage stage, string message, AiReviewReport? report = null) =>
        new(stage, report, message);
}
