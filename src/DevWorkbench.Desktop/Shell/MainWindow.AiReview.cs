using System.IO;
using System.Windows;

namespace DevWorkbench.Desktop;

public partial class MainWindow
{
    private void ConfigureAiReview(object sender, RoutedEventArgs e)
    {
        AiReviewSettings saved;
        try { saved = _session.AiSettings.Read(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowNotice(error.Message);
            saved = new();
        }

        var dialog = new AiSettingsDialog(saved, _session.AiSettings) { Owner = this };
        if (dialog.ShowDialog() == true)
            ShowNotice();
    }

    internal void StartAiReview(string scope, Func<AiReviewBatch, CancellationToken, Task<string>> collect)
    {
        if (AiReview.IsRunning)
        {
            Navigation.SelectedItem = AiReviewTab;
            return;
        }
        AiReviewSettings settings;
        try { settings = _session.AiSettings.Read(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowNotice(error.Message);
            return;
        }
        if (!settings.IsConfigured)
        {
            ShowNotice(UiText.Get("请先配置 AI 接口地址和模型。"));
            return;
        }
        ShowNotice();
        Navigation.SelectedItem = AiReviewTab;
        AiReview.ShowPreparing(scope);
        _ = AiReview.RunFilteredAsync(scope, settings, collect);
    }

    internal void StartAiReview(string repository, string kind, string scope, Func<AiReviewBatch, CancellationToken, Task<string>> collect)
        => StartAiReview($"{repository} · {kind} · {scope}", collect);
}
