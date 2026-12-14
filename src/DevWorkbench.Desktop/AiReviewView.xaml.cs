using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;

namespace DevWorkbench.Desktop;

public partial class AiReviewView : UserControl
{
    private CancellationTokenSource? _request;
    private AiReviewRetry? _retry;
    private bool _closing;

    public AiReviewView() => InitializeComponent();

    internal bool IsRunning => _request is not null;

    internal async Task RunAsync(string scope, AiReviewSettings settings, Func<CancellationToken, Task<string>> collect,
        Func<AiReviewConfirmation, CancellationToken, Task<bool>>? confirm = null)
    {
        await RunReviewAsync(scope, settings, token => collect(token),
            (candidate, token) => confirm is null ? ShowConfirmationAsync(candidate, token) : confirm(candidate, token),
            retainForRetry: true);
    }

    internal void ShowPreparing(string scope)
    {
        _retry = null;
        ReviewScope.Text = scope;
        ReviewScope.ToolTip = scope;
        SetStage(AiReviewStage.Collecting, UiText.Get("正在准备差异…"), 15);
        ReviewResult.Visibility = Visibility.Collapsed;
        RetryReview.IsEnabled = false;
        CancelReview.IsEnabled = false;
    }

    internal void CancelPending()
    {
        if (_request is not null)
            _ = _request.CancelAsync();
    }

    internal void Close()
    {
        _closing = true;
        CancelPending();
    }

    private async Task RunReviewAsync(string scope, AiReviewSettings settings,
        Func<CancellationToken, Task<string>> collect, Func<AiReviewConfirmation, CancellationToken, Task<bool>> confirm,
        bool retainForRetry)
    {
        if (IsRunning)
            return;
        _closing = false;
        using var request = new CancellationTokenSource();
        _request = request;
        if (retainForRetry)
            _retry = new(scope, settings, collect, confirm);
        else
            _retry = null;
        ReviewScope.Text = scope;
        ReviewScope.ToolTip = scope;
        ReviewResult.Visibility = Visibility.Collapsed;
        ReviewResult.Document.Blocks.Clear();
        RetryReview.IsEnabled = false;
        CancelReview.IsEnabled = true;
        SetStage(AiReviewStage.Collecting, UiText.Get("正在收集差异…"), 20);
        var progress = new Progress<AiReviewProgress>(item => ShowProgress(request.Token, item));
        try
        {
            var result = await AiReviewWorkflow.RunAsync(scope, settings, collect, confirm, request.Token, progress);
            if (_closing || request.IsCancellationRequested)
                return;
            ShowResult(result, retainForRetry);
        }
        finally
        {
            if (ReferenceEquals(_request, request))
            {
                _request = null;
                CancelReview.IsEnabled = false;
                if (!request.IsCancellationRequested)
                    ReviewProgress.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ShowProgress(CancellationToken token, AiReviewProgress progress)
    {
        if (_closing || token.IsCancellationRequested)
            return;
        var percent = progress.Stage switch
        {
            AiReviewStage.Collecting => 20,
            AiReviewStage.Confirming => 40,
            AiReviewStage.WaitingForAi => 70,
            _ => 100
        };
        SetStage(progress.Stage, progress.Status, percent);
    }

    private void SetStage(AiReviewStage stage, string status, int percent)
    {
        ReviewStatus.Text = status;
        ReviewStatus.Visibility = Visibility.Visible;
        ReviewProgress.Visibility = Visibility.Visible;
        ReviewProgress.IsIndeterminate = stage is AiReviewStage.Collecting or AiReviewStage.Confirming or AiReviewStage.WaitingForAi;
        ReviewProgress.Minimum = 0;
        ReviewProgress.Maximum = 100;
        ReviewProgress.Value = percent;
        AutomationProperties.SetName(ReviewProgress, UiText.Format("{0}，{1}%", status, percent));
        AutomationProperties.SetHelpText(ReviewProgress, status);
        CancelReview.IsEnabled = _request is not null;
    }

    private void ShowResult(AiReviewRunResult result, bool canRetry)
    {
        ReviewStatus.Text = result.Message;
        ReviewStatus.Visibility = Visibility.Visible;
        ReviewProgress.IsIndeterminate = false;
        ReviewProgress.Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(ReviewProgress, result.Message);
        RetryReview.IsEnabled = canRetry && result.Report is null && _retry is not null;
        if (result.Report is not { } report)
            return;
        ReviewResult.Document = BuildReportDocument(report);
        ReviewResult.Visibility = Visibility.Visible;
        ReviewResult.ScrollToHome();
    }

    private static FlowDocument BuildReportDocument(AiReviewReport report)
    {
        var document = new FlowDocument
        {
            PagePadding = new Thickness(0, 16, 12, 16),
            LineHeight = 22,
            FontSize = 14
        };
        document.Blocks.Add(ReportHeading(UiText.Format("审查问题（{0}）", report.Findings.Length)));
        if (report.Findings.Length == 0)
            document.Blocks.Add(new Paragraph(new Run(UiText.Get("未发现可报告的问题。"))) { Margin = new Thickness(0, 0, 0, 16) });
        foreach (var finding in report.Findings.OrderByDescending(finding => finding.Severity))
            document.Blocks.Add(BuildFindingSection(finding));
        document.Blocks.Add(ReportHeading(UiText.Get("改动内容")));
        document.Blocks.Add(new Paragraph(new Run(report.Changes)) { Margin = new Thickness(0) });
        return document;
    }

    private static Paragraph ReportHeading(string title) => new(new Run(title))
    {
        FontWeight = FontWeights.SemiBold,
        FontSize = 17,
        Margin = new Thickness(0, 0, 0, 9)
    };

    private static Section BuildFindingSection(AiReviewFinding finding)
    {
        var (label, brush) = finding.Severity switch
        {
            AiReviewSeverity.High => ("严重程度：高", "WorkbenchDanger"),
            AiReviewSeverity.Medium => ("严重程度：中", "WorkbenchWarning"),
            AiReviewSeverity.Low => ("严重程度：低", "WorkbenchAccent"),
            _ => ("严重程度未标注", "WorkbenchMuted")
        };
        var section = new Section
        {
            Margin = new Thickness(0, 0, 0, 12),
            Padding = new Thickness(16, 11, 16, 12),
            BorderThickness = new Thickness(3, 0, 0, 0)
        };
        section.SetResourceReference(TextElement.BackgroundProperty, "WorkbenchSidebar");
        section.SetResourceReference(Block.BorderBrushProperty, brush);

        var severity = new Run(UiText.Get(label)) { FontSize = 12, FontWeight = FontWeights.SemiBold };
        severity.SetResourceReference(TextElement.ForegroundProperty, brush);
        section.Blocks.Add(new Paragraph(severity) { Margin = new Thickness(0, 0, 0, 4) });
        if (finding.LegacyText is { } legacy)
        {
            section.Blocks.Add(new Paragraph(new Run(legacy)) { Margin = new Thickness(0) });
            return section;
        }

        section.Blocks.Add(ReportHeading(finding.Title));
        AddFindingField(section, "文件位置", finding.Location);
        AddFindingField(section, "触发条件", finding.Trigger);
        AddFindingField(section, "实际影响", finding.Impact);
        AddFindingField(section, "修复建议", finding.Fix);
        return section;
    }

    private static void AddFindingField(Section section, string label, string? text)
    {
        if (text is null)
            return;

        var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 5) };
        paragraph.Inlines.Add(new Bold(new Run(UiText.Get(label))));
        paragraph.Inlines.Add(new Run($"  {text}"));
        section.Blocks.Add(paragraph);
    }

    private async Task<bool> ShowConfirmationAsync(AiReviewConfirmation confirmation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Window.GetWindow(this) is not Window owner)
            return false;
        var closed = false;
        using var registration = token.Register(() => Dispatcher.BeginInvoke(() =>
        {
            if (closed || Application.Current.Windows.OfType<AiReviewConfirmDialog>().FirstOrDefault() is not { } open)
                return;
            closed = true;
            open.Close();
        }, DispatcherPriority.Send));
        return await Dispatcher.InvokeAsync(() =>
        {
            if (token.IsCancellationRequested)
                return false;
            var dialog = new AiReviewConfirmDialog(confirmation) { Owner = owner };
            var accepted = dialog.ShowDialog() == true;
            closed = true;
            return accepted && !token.IsCancellationRequested;
        }, DispatcherPriority.Normal).Task;
    }

    private async void Retry(object sender, RoutedEventArgs e) => await RetryAsync();

    internal async Task RetryAsync()
    {
        if (IsRunning || _retry is not { } retry)
            return;
        await RunReviewAsync(retry.Scope, retry.Settings, retry.Collect, retry.Confirm, retainForRetry: true);
    }

    private void Cancel(object sender, RoutedEventArgs e)
    {
        if (!IsRunning)
            return;
        CancelReview.IsEnabled = false;
        ReviewStatus.Text = UiText.Get("正在取消…");
        CancelPending();
    }

    private sealed record AiReviewRetry(string Scope, AiReviewSettings Settings,
        Func<CancellationToken, Task<string>> Collect, Func<AiReviewConfirmation, CancellationToken, Task<bool>> Confirm);
}
