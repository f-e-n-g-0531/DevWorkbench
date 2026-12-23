using System.IO;
using System.Text.Json;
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
    private string? _workspaceRoot;
    private DiffFilters? _filters;

    public AiReviewView() => InitializeComponent();

    internal bool IsRunning => _request is not null;

    internal void ShowWorkspace(string? root)
    {
        if (_workspaceRoot == root)
            return;
        CancelPending();
        _request = null;
        CancelReview.IsEnabled = false;
        ReviewScope.Text = "";
        ReviewScope.ToolTip = null;
        ReviewResult.Document.Blocks.Clear();
        ReviewResult.Visibility = ReviewProgress.Visibility = Visibility.Collapsed;
        ReviewStatus.Text = UiText.Get("暂无审查任务。");
        _retry = null;
        RetryReview.IsEnabled = false;
        _workspaceRoot = root;
        LoadFilters();
    }

    private void LoadFilters()
    {
        _filters = null;
        FilterStatus.Text = "";
        if (_workspaceRoot is { } root)
        {
            try
            {
                _filters = DiffFilters.Read(DiffFilters.ReviewLocation(root));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                FilterStatus.Text = UiText.Format("无法读取排除规则，请重新配置。{0}", error.Message);
            }
        }
        UpdateFilterControls();
    }

    private void UpdateFilterControls()
    {
        FilterButton.IsEnabled = !IsRunning && _workspaceRoot is not null;
        ExcludeAssets.IsEnabled = FilterButton.IsEnabled && _filters is not null;
        ExcludeAssets.IsChecked = _filters?.Enabled ?? true;
    }

    private void ToggleFilters(object sender, RoutedEventArgs e)
    {
        if (IsRunning || _workspaceRoot is not { } root || _filters is null)
            return;
        var next = _filters with { Enabled = ExcludeAssets.IsChecked == true };
        try
        {
            WorkspaceConfigFile.Write(root, DiffFilters.ReviewLocation(root), next);
            _filters = next;
            FilterStatus.Text = "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FilterStatus.Text = UiText.Format("无法保存设置。{0}", error.Message);
            UpdateFilterControls();
        }
    }

    private void EditFilters(object sender, RoutedEventArgs e)
    {
        if (IsRunning || _workspaceRoot is not { } root)
            return;
        var dialog = new DiffFilterDialog(root, _filters ?? new(), review: true) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true)
            return;
        _filters = dialog.Filters;
        FilterStatus.SetText(() => UiText.Get("排除规则已保存到当前工作区。"));
        UpdateFilterControls();
    }

    internal Task RunFilteredAsync(string scope, AiReviewSettings settings,
        Func<AiReviewBatch, CancellationToken, Task<string>> collect)
    {
        var root = _workspaceRoot;
        var excluded = 0;
        return RunAsync(scope, settings, async token =>
        {
            LoadFilters();
            if (root is null || root != _workspaceRoot || _filters is null)
                throw new InvalidDataException(UiText.Get("请检查当前工作区的 AI 审查排除规则。"));
            var batch = new AiReviewBatch(_filters);
            var patch = await Task.Run(() => collect(batch, token), token);
            token.ThrowIfCancellationRequested();
            if (_workspaceRoot != root) throw new OperationCanceledException(token);
            excluded = batch.Excluded;
            if (excluded > 0)
            {
                FilterStatus.SetText(() => UiText.Format("已按规则排除 {0} 项变更。", excluded));
                if (string.IsNullOrWhiteSpace(patch))
                    throw new InvalidDataException(UiText.Get("所选变更均已按规则排除，未发送任何内容。"));
            }
            return patch;
        }, (candidate, token) => ShowConfirmationAsync(excluded == 0 ? candidate : candidate with
        {
            RangeHint = candidate.RangeHint + " · " + UiText.Format("已按规则排除 {0} 项变更。", excluded)
        }, token));
    }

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
        UpdateFilterControls();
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
        var progress = new Progress<AiReviewProgress>(item => ShowProgress(request, item));
        try
        {
            var result = await AiReviewWorkflow.RunAsync(scope, settings, collect, confirm, request.Token, progress);
            if (_closing || !ReferenceEquals(_request, request))
                return;
            ShowResult(result, retainForRetry);
        }
        finally
        {
            if (ReferenceEquals(_request, request))
            {
                _request = null;
                UpdateFilterControls();
                CancelReview.IsEnabled = false;
                ReviewProgress.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ShowProgress(CancellationTokenSource request, AiReviewProgress progress)
    {
        if (_closing || !ReferenceEquals(_request, request) || request.IsCancellationRequested)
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
            TextAlignment = TextAlignment.Left,
            LineHeight = 22,
            FontSize = 14
        };
        document.Blocks.Add(ReportHeading(TranslatedRun(() => UiText.Format("审查问题（{0}）", report.Findings.Length))));
        if (report.Findings.Length == 0)
            document.Blocks.Add(new Paragraph(TranslatedRun(() => UiText.Get("未发现可报告的问题。"))) { Margin = new Thickness(0, 0, 0, 16) });
        foreach (var finding in report.Findings.OrderByDescending(finding => finding.Severity))
            document.Blocks.Add(BuildFindingSection(finding));
        document.Blocks.Add(ReportHeading(TranslatedRun(() => UiText.Get("改动内容"))));
        document.Blocks.Add(new Paragraph(new Run(report.Changes)) { Margin = new Thickness(0) });
        return document;
    }

    private static Run TranslatedRun(Func<string> translate)
    {
        var run = new Run();
        run.SetBinding(Run.TextProperty, UiText.Bind(translate));
        return run;
    }

    private static Paragraph ReportHeading(Run title) => new(title)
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

        var severity = TranslatedRun(() => UiText.Get(label));
        severity.FontSize = 12;
        severity.FontWeight = FontWeights.SemiBold;
        severity.SetResourceReference(TextElement.ForegroundProperty, brush);
        section.Blocks.Add(new Paragraph(severity) { Margin = new Thickness(0, 0, 0, 4) });
        if (finding.LegacyText is { } legacy)
        {
            section.Blocks.Add(new Paragraph(new Run(legacy)) { Margin = new Thickness(0) });
            return section;
        }

        section.Blocks.Add(ReportHeading(new Run(finding.Title)));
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
        paragraph.Inlines.Add(new Bold(TranslatedRun(() => UiText.Get(label))));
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
