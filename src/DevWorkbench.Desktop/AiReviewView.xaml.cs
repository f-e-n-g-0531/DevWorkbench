using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Xml;

namespace DevWorkbench.Desktop;

public partial class AiReviewView : UserControl
{
    private CancellationTokenSource? _request;

    public AiReviewView() => InitializeComponent();

    internal bool IsRunning => _request is not null;

    internal async Task RunAsync(string scope, AiReviewSettings settings, Func<CancellationToken, Task<string>> collect)
    {
        if (IsRunning)
            return;
        using var request = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        _request = request;
        ReviewScope.Text = scope;
        ReviewScope.ToolTip = scope;
        ReviewResult.Visibility = Visibility.Collapsed;
        ReviewProgress.Visibility = Visibility.Visible;
        CancelReview.IsEnabled = true;
        ReviewStatus.Text = UiText.Get("正在收集差异…");
        try
        {
            var patch = await Task.Run(() => collect(request.Token), request.Token);
            ReviewStatus.Text = UiText.Get("正在等待 AI 审查…");
            var report = await AiCodeReview.ReviewAsync(settings, patch,
                UiText.Language == UiText.English ? "English" : "Simplified Chinese", request.Token);
            request.Token.ThrowIfCancellationRequested();
            ReviewChanges.Text = report.Changes;
            ReviewFindings.Text = report.Findings.Length == 0
                ? UiText.Get("未发现可报告的问题。")
                : string.Join(Environment.NewLine + Environment.NewLine, report.Findings.Select((item, index) => $"{index + 1}. {item}"));
            ReviewResult.Visibility = Visibility.Visible;
            ReviewStatus.Text = UiText.Get("审查完成。");
        }
        catch (OperationCanceledException)
        {
            ReviewStatus.Text = UiText.Get("审查已取消或超时。");
        }
        catch (HttpRequestException)
        {
            ReviewStatus.Text = UiText.Get("无法连接 AI 接口或读取响应。");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception or XmlException)
        {
            ReviewStatus.Text = UiText.Format("审查失败：{0}", error.Message);
        }
        finally
        {
            _request = null;
            CancelReview.IsEnabled = false;
            ReviewProgress.Visibility = Visibility.Collapsed;
        }
    }

    internal void Close() => _ = _request?.CancelAsync();

    private void Cancel(object sender, RoutedEventArgs e)
    {
        CancelReview.IsEnabled = false;
        Close();
    }
}
