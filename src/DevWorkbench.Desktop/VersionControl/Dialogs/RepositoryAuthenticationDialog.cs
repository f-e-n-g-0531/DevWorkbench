using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed class RepositoryAuthentication(string? privateKey = null, string? username = null, string? password = null)
{
    public string? PrivateKey { get; } = privateKey;
    public string? Username { get; } = username;
    public string? Password { get; } = password;

    internal static RepositoryAuthentication? FromSvnInput(string username, string password, bool allowDefault = false)
    {
        var user = username.Trim();
        if (allowDefault && user.Length == 0 && password.Length == 0)
            return null;
        if (user.Length == 0 || user.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
            throw new InvalidDataException(UiText.Get("请输入有效的 SVN 用户名。"));
        if (password.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
            throw new InvalidDataException(UiText.Get("SVN 密码须为单行文本。"));
        return new(username: user, password: password);
    }
}

internal sealed class RepositoryAuthenticationDialog : WorkbenchDialog
{
    internal RepositoryAuthentication? Authentication { get; private set; }

    internal static bool Edit(Window owner, RepositoryCredentials credentials, RepositoryKind kind, VcsRepository? repository,
        out bool usesDefault)
    {
        RepositoryAuthentication? existing = null;
        string? readError = null;
        try
        {
            existing = repository is null ? credentials.ReadDefaultAuthentication(kind) : credentials.ReadAuthentication(repository);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            readError = error.Message;
        }

        var dialog = new RepositoryAuthenticationDialog(kind, repository?.Path, existing, readError, Persist)
            { Owner = owner };
        var saved = dialog.ShowDialog() == true;
        usesDefault = dialog.Authentication is null;
        return saved;

        void Persist(RepositoryAuthentication? authentication)
        {
            if (repository is null)
                credentials.RememberDefaultAuthentication(kind, authentication);
            else
                credentials.RememberAuthentication(repository, authentication);
        }
    }

    private RepositoryAuthenticationDialog(RepositoryKind kind, string? repositoryPath,
        RepositoryAuthentication? existing, string? readError, Action<RepositoryAuthentication?> persist)
    {
        var git = kind == RepositoryKind.Git;
        var settingsTitle = git ? UiText.Get("Git SSH 设置") : UiText.Get("SVN 账号设置");
        Title = repositoryPath is null ? UiText.Format("默认{0}", settingsTitle) : settingsTitle;
        Width = 510;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var panel = new StackPanel { Margin = new(22) };
        Content = panel;
        var context = new TextBlock
        {
            Text = repositoryPath ?? UiText.Get("适用于未单独配置认证的项目。"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new(0, 0, 0, 14)
        };
        context.SetResourceReference(TextBlock.ForegroundProperty, "WorkbenchMuted");
        panel.Children.Add(context);

        var privateKey = new TextBox { Text = existing?.PrivateKey ?? "" };
        var username = new TextBox { Text = existing?.Username ?? "" };
        var password = new PasswordBox { Password = existing?.Password ?? "" };
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 10) };
        password.SetResourceReference(Control.ForegroundProperty, "WorkbenchText");
        password.SetResourceReference(Control.BackgroundProperty, "WorkbenchEditor");
        password.SetResourceReference(Control.BorderBrushProperty, "WorkbenchLine");
        if (git)
        {
            var row = new DockPanel();
            var browse = new Button { Content = UiText.Get("浏览…"), Margin = new(8, 0, 0, 0), MinWidth = 70 };
            DockPanel.SetDock(browse, Dock.Right);
            row.Children.Add(browse);
            row.Children.Add(privateKey);
            browse.Click += (_, _) =>
            {
                var picker = new WorkbenchPathPicker(WorkbenchPathPicker.Mode.OpenFile) { Title = UiText.Get("选择 OpenSSH 私钥") };
                if (picker.ShowDialog(this) == true)
                    privateKey.Text = picker.FileName;
            };
            var keyLabel = repositoryPath is null ? UiText.Get("SSH 私钥文件") : UiText.Get("SSH 私钥文件（留空使用默认设置）");
            AddField(keyLabel, "RepositorySshKey", privateKey, row);

            var keyActions = new WrapPanel { Margin = new(0, 0, 0, 10) };
            var generate = new Button { Content = UiText.Get("生成 SSH 密钥…"), Margin = new(0, 0, 8, 0) };
            var copy = new Button { Content = UiText.Get("复制公钥"), IsEnabled = privateKey.Text.Length > 0 };
            privateKey.TextChanged += (_, _) => copy.IsEnabled = !string.IsNullOrWhiteSpace(privateKey.Text);
            generate.Click += (_, _) =>
            {
                if (GitSshKeys.Create(this) is { } path)
                {
                    privateKey.Text = path;
                    ShowFeedback(UiText.Get("已生成密钥，可复制公钥并保存配置。"), success: true);
                }
            };
            copy.Click += (_, _) =>
            {
                try
                {
                    GitSshKeys.CopyPublicKey(privateKey.Text);
                    ShowFeedback(UiText.Get("公钥已复制。"), success: true);
                }
                catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or InvalidDataException or ExternalException)
                {
                    ShowFeedback(problem.Message);
                }
            };
            keyActions.Children.Add(generate);
            keyActions.Children.Add(copy);
            panel.Children.Add(keyActions);
        }
        else
        {
            AddField(UiText.Get("用户名"), "RepositorySvnUsername", username);
            AddField(UiText.Get("密码"), "RepositorySvnPassword", password);
        }

        panel.Children.Add(feedback);
        ShowFeedback(readError);

        var buttons = new DockPanel { LastChildFill = false };
        var useDefault = new Button { Content = repositoryPath is null ? UiText.Get("清除默认配置") : UiText.Get("使用默认认证") };
        useDefault.Click += (_, _) => Finish(null);
        DockPanel.SetDock(useDefault, Dock.Left);
        buttons.Children.Add(useDefault);
        var save = new Button { Content = UiText.Get("保存"), IsDefault = true, MinWidth = 78 };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        AutomationProperties.SetAutomationId(save, "RepositoryAuthSave");
        save.Click += (_, _) => Save();
        DockPanel.SetDock(save, Dock.Right);
        buttons.Children.Add(save);
        var cancel = new Button { Content = UiText.Get("取消"), IsCancel = true, MinWidth = 78, Margin = new(0, 0, 8, 0) };
        DockPanel.SetDock(cancel, Dock.Right);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Loaded += (_, _) => (git ? privateKey : username).Focus();

        void AddField(string label, string id, Control field, UIElement? row = null)
        {
            AutomationProperties.SetAutomationId(field, id);
            field.MinHeight = 31;
            panel.Children.Add(new Label { Content = label, Target = field, Padding = new(0, 0, 0, 4) });
            var container = new Border { Child = row ?? field, Margin = new(0, 0, 0, 10) };
            panel.Children.Add(container);
        }

        void ShowFeedback(string? message, bool success = false)
        {
            feedback.SetResourceReference(TextBlock.ForegroundProperty, success ? "WorkbenchSuccess" : "WorkbenchWarning");
            feedback.Text = message ?? "";
            feedback.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        }

        void Save()
        {
            RepositoryAuthentication? authentication;
            if (git)
            {
                var key = privateKey.Text.Trim();
                if (key.Length > 0 && (!Path.IsPathFullyQualified(key) || !File.Exists(key)))
                {
                    ShowFeedback(UiText.Get("请选择一个存在的 SSH 私钥文件。"));
                    return;
                }
                authentication = key.Length == 0 ? null : new(privateKey: Path.GetFullPath(key));
            }
            else
            {
                try
                {
                    authentication = RepositoryAuthentication.FromSvnInput(username.Text, password.Password);
                }
                catch (InvalidDataException problem)
                {
                    ShowFeedback(problem.Message);
                    return;
                }
            }
            Finish(authentication);
        }

        void Finish(RepositoryAuthentication? authentication)
        {
            try
            {
                persist(authentication);
            }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                ShowFeedback(UiText.Format("无法保存认证设置。{0}", problem.Message));
                return;
            }
            Authentication = authentication;
            DialogResult = true;
        }
    }
}
