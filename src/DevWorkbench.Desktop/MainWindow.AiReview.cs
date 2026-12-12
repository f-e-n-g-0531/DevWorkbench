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
        var savedEndpoint = settings.Endpoint ?? "";
        var savedModel = settings.Model ?? "";
        var savedApiKey = settings.ApiKey ?? "";
        var clearRequested = false;
        var dialog = new WorkbenchDialog
        {
            Owner = this, Title = UiText.Get("AI 审查配置…"), Width = 520, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        dialog.Content = panel;
        var endpoint = new TextBox { Text = savedEndpoint, ToolTip = "https://example.com/v1/chat/completions" };
        var model = new TextBox { Text = savedModel };
        var key = new PasswordBox();
        AutomationProperties.SetHelpText(key,
            UiText.Get("留空表示保留现有密钥；输入新密钥表示替换。"));
        var keyState = new TextBlock
        {
            Text = UiText.Get(savedApiKey.Length > 0 ? "已保存密钥" : "未保存密钥"),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        keyState.SetResourceReference(TextBlock.ForegroundProperty, "WorkbenchMuted");
        AutomationProperties.SetLiveSetting(keyState, AutomationLiveSetting.Polite);
        var clear = new Button { Content = UiText.Get("清除密钥"), MinWidth = 88, Margin = new Thickness(12, 0, 0, 0) };
        AutomationProperties.SetAutomationId(clear, "AiReviewClearApiKey");
        var keyStatusRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(clear, Dock.Right);
        keyStatusRow.Children.Add(clear);
        keyStatusRow.Children.Add(keyState);
        var keyHint = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        keyHint.SetResourceReference(TextBlock.ForegroundProperty, "WorkbenchMuted");
        AddField("Chat Completions 接口地址", endpoint, "AiReviewEndpoint");
        AddField("模型", model, "AiReviewModel");
        AddField("API 密钥（可选）", key, "AiReviewApiKey");
        key.Margin = new Thickness(0, 0, 0, 4);
        panel.Children.Add(keyStatusRow);
        panel.Children.Add(keyHint);
        var notice = new TextBlock { TextWrapping = TextWrapping.Wrap };
        notice.SetResourceReference(TextBlock.ForegroundProperty, "WorkbenchWarning");
        panel.Children.Add(notice);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var save = new Button { Content = UiText.Get("保存"), IsDefault = true, MinWidth = 80, Margin = new Thickness(0, 10, 8, 0) };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        AutomationProperties.SetAutomationId(save, "AiReviewSave");
        clear.Click += (_, _) =>
        {
            clearRequested = true;
            key.Clear();
            UpdateKeyState();
        };
        key.PasswordChanged += (_, _) =>
        {
            if (key.Password.Length > 0)
                clearRequested = false;
            UpdateKeyState();
        };
        save.Click += (_, _) =>
        {
            var candidate = new AiReviewSettings(endpoint.Text.Trim(), model.Text.Trim(),
                ResolveAiReviewApiKey(savedApiKey, key.Password, clearRequested));
            if (candidate != new AiReviewSettings() && !candidate.IsConfigured)
            {
                notice.Text = candidate.Address is null
                    ? UiText.Get("请输入有效的 HTTPS 接口地址（本机地址可用 HTTP）；地址不能包含用户名、密码、查询参数或片段。")
                    : string.IsNullOrWhiteSpace(candidate.Model)
                        ? UiText.Get("请输入模型名称。")
                        : UiText.Get("API 密钥只能包含可见 ASCII 字符，不能包含空格或换行。");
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
                notice.Text = UiText.Get("无法保存 AI 审查配置。请检查用户配置目录的写入权限和磁盘空间后重试。");
            }
        };
        buttons.Children.Add(save);
        buttons.Children.Add(new Button { Content = UiText.Get("取消"), IsCancel = true, MinWidth = 80, Margin = new Thickness(0, 10, 0, 0) });
        panel.Children.Add(buttons);
        UpdateKeyState();
        dialog.ShowDialog();

        void UpdateKeyState()
        {
            keyState.Text = UiText.Get(savedApiKey.Length > 0 && !clearRequested ? "已保存密钥" : "未保存密钥");
            clear.IsEnabled = savedApiKey.Length > 0 || key.Password.Length > 0;
            keyHint.Text = clearRequested
                ? savedApiKey.Length > 0
                    ? UiText.Get("保存后将清除已保存密钥。")
                    : UiText.Get("密钥已清除。")
                : key.Password.Length > 0
                    ? savedApiKey.Length > 0
                        ? UiText.Get("保存后将替换已保存密钥。")
                        : UiText.Get("保存后将保存新密钥。")
                    : savedApiKey.Length > 0
                        ? UiText.Get("留空表示保留现有密钥。")
                        : UiText.Get("留空表示不保存密钥；部分服务不需要密钥。");
        }

        void AddField(string label, Control control, string automationId)
        {
            var title = UiText.Get(label);
            panel.Children.Add(new Label { Content = title, Target = control, Padding = new Thickness(0, 0, 0, 4) });
            AutomationProperties.SetName(control, title);
            AutomationProperties.SetAutomationId(control, automationId);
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

    internal static string ResolveAiReviewApiKey(string savedApiKey, string enteredApiKey, bool clearRequested)
    {
        if (clearRequested)
            return "";
        return enteredApiKey.Length > 0 ? enteredApiKey : savedApiKey;
    }
}
