using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace DevWorkbench.Desktop;

public partial class MainWindow
{
    private void OpenAiReview(object sender, RoutedEventArgs e) => Navigation.SelectedItem = AiReviewTab;

    private void ConfigureAiReview(object sender, RoutedEventArgs e)
    {
        AiReviewSettings settings;
        try { settings = _session.ReadAiReviewSettings(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowNotice(error.Message);
            settings = new();
        }
        var dialog = new WorkbenchDialog
        {
            Owner = this, Title = UiText.Get("AI 审查配置…"), Width = 520, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        dialog.Content = panel;
        var endpoint = new TextBox { Text = settings.Endpoint, ToolTip = "https://example.com/v1/chat/completions" };
        var model = new TextBox { Text = settings.Model };
        var key = new PasswordBox { Password = settings.ApiKey };
        AddField("Chat Completions 接口地址", endpoint);
        AddField("模型", model);
        AddField("API 密钥（可选）", key);
        var notice = new TextBlock { TextWrapping = TextWrapping.Wrap };
        notice.SetResourceReference(TextBlock.ForegroundProperty, "WorkbenchWarning");
        panel.Children.Add(notice);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var save = new Button { Content = UiText.Get("保存"), IsDefault = true, MinWidth = 80, Margin = new Thickness(0, 10, 8, 0) };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        save.Click += (_, _) =>
        {
            var candidate = new AiReviewSettings(endpoint.Text.Trim(), model.Text.Trim(), key.Password.Trim());
            if (candidate != new AiReviewSettings() && !candidate.IsConfigured)
            {
                notice.Text = UiText.Get("请输入有效的 HTTPS（本机可用 HTTP）接口地址、模型和密钥。");
                return;
            }
            try
            {
                _session.RememberAiReviewSettings(candidate);
                ShowNotice();
                dialog.DialogResult = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
            {
                notice.Text = UiText.Get("无法保存 AI 审查配置。");
            }
        };
        buttons.Children.Add(save);
        buttons.Children.Add(new Button { Content = UiText.Get("取消"), IsCancel = true, MinWidth = 80, Margin = new Thickness(0, 10, 0, 0) });
        panel.Children.Add(buttons);
        dialog.ShowDialog();

        void AddField(string label, Control control)
        {
            var title = UiText.Get(label);
            panel.Children.Add(new Label { Content = title, Target = control, Padding = new Thickness(0, 0, 0, 4) });
            AutomationProperties.SetName(control, title);
            control.Margin = new Thickness(0, 0, 0, 10);
            panel.Children.Add(control);
        }
    }

    internal void StartAiReview(VcsRepository repository, string scope, Func<CancellationToken, Task<string>> collect)
    {
        if (AiReview.IsRunning)
        {
            Navigation.SelectedItem = AiReviewTab;
            return;
        }
        AiReviewSettings settings;
        try { settings = _session.ReadAiReviewSettings(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowNotice(error.Message);
            return;
        }
        if (settings.Address is not { } address || !settings.IsConfigured)
        {
            ShowNotice(UiText.Get("请先配置 AI 接口地址和模型。"));
            return;
        }
        var label = $"{repository.Label} · {scope}";
        if (MessageBox.Show(this, UiText.Format("将把 {0} 的差异发送到 {1}。是否继续？", label, address),
                UiText.Get("AI 代码审查"), MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;
        ShowNotice();
        Navigation.SelectedItem = AiReviewTab;
        _ = AiReview.RunAsync(label, settings, collect);
    }
}
