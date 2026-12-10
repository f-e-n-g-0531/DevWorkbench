using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using DevWorkbench.Core;
using Microsoft.Win32;

namespace DevWorkbench.Desktop;

internal sealed class RepositoryAuthentication(string? privateKey = null, string? username = null, string? password = null)
{
    public string? PrivateKey { get; } = privateKey;
    public string? Username { get; } = username;
    public string? Password { get; } = password;
}

internal sealed class RepositoryAuthenticationDialog : WorkbenchDialog
{
    internal RepositoryAuthentication? Authentication { get; private set; }
    internal string? Source { get; private set; }

    internal RepositoryAuthenticationDialog() : this(RepositoryKind.Git, repositoryPath: null, clone: true)
    {
    }

    internal static bool Edit(Window owner, DesktopSession session, RepositoryKind kind, VcsRepository? repository,
        out bool usesDefault)
    {
        RepositoryAuthentication? existing = null;
        string? readError = null;
        try
        {
            existing = repository is null ? session.ReadDefaultAuthentication(kind) : session.ReadAuthentication(repository);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            readError = error.Message;
        }

        var dialog = new RepositoryAuthenticationDialog(kind, repository?.Path, clone: false, existing, readError, Persist)
            { Owner = owner };
        var saved = dialog.ShowDialog() == true;
        usesDefault = dialog.Authentication is null;
        return saved;

        void Persist(RepositoryAuthentication? authentication)
        {
            if (repository is null)
                session.RememberDefaultAuthentication(kind, authentication);
            else
                session.RememberAuthentication(repository, authentication);
        }
    }

    private RepositoryAuthenticationDialog(RepositoryKind kind, string? repositoryPath, bool clone,
        RepositoryAuthentication? existing = null, string? readError = null,
        Action<RepositoryAuthentication?>? persist = null)
    {
        var git = kind == RepositoryKind.Git;
        var settingsTitle = git ? "Git SSH 设置" : "SVN 账号设置";
        Title = clone ? "克隆 Git 仓库" : repositoryPath is null ? $"默认{settingsTitle}" : settingsTitle;
        Width = 510;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var panel = new StackPanel { Margin = new(22) };
        Content = panel;
        if (!clone)
        {
            var context = new TextBlock
            {
                Text = repositoryPath ?? "适用于未单独配置认证的项目。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new(0, 0, 0, 14)
            };
            context.SetResourceReference(TextBlock.ForegroundProperty, "WorkbenchMuted");
            panel.Children.Add(context);
        }

        var source = new TextBox();
        var privateKey = new TextBox { Text = existing?.PrivateKey ?? "" };
        var username = new TextBox { Text = existing?.Username ?? "" };
        var password = new PasswordBox { Password = existing?.Password ?? "" };
        password.SetResourceReference(Control.ForegroundProperty, "WorkbenchText");
        password.SetResourceReference(Control.BackgroundProperty, "WorkbenchEditor");
        password.SetResourceReference(Control.BorderBrushProperty, "WorkbenchLine");
        if (clone)
            AddField("仓库地址", "GitActionInput", source);
        if (git)
        {
            var row = new DockPanel();
            var browse = new Button { Content = "浏览…", Margin = new(8, 0, 0, 0), MinWidth = 70 };
            DockPanel.SetDock(browse, Dock.Right);
            row.Children.Add(browse);
            row.Children.Add(privateKey);
            browse.Click += (_, _) =>
            {
                var picker = new OpenFileDialog { Title = "选择 OpenSSH 私钥", CheckFileExists = true };
                if (picker.ShowDialog(this) == true)
                    privateKey.Text = picker.FileName;
            };
            var keyLabel = !clone && repositoryPath is null ? "SSH 私钥文件" : "SSH 私钥文件（留空使用默认设置）";
            AddField(keyLabel, "RepositorySshKey", privateKey, row);
        }
        else
        {
            AddField("用户名", "RepositorySvnUsername", username);
            AddField("密码", "RepositorySvnPassword", password);
        }

        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 10) };
        error.SetResourceReference(TextBlock.ForegroundProperty, "WorkbenchWarning");
        panel.Children.Add(error);
        ShowError(readError);

        var buttons = new DockPanel { LastChildFill = false };
        if (!clone)
        {
            var useDefault = new Button { Content = repositoryPath is null ? "清除默认配置" : "使用默认认证" };
            useDefault.Click += (_, _) => Finish(null);
            DockPanel.SetDock(useDefault, Dock.Left);
            buttons.Children.Add(useDefault);
        }
        var save = new Button { Content = clone ? "下一步" : "保存", IsDefault = true, MinWidth = 78 };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        AutomationProperties.SetAutomationId(save, clone ? "GitActionConfirm" : "RepositoryAuthSave");
        save.Click += (_, _) => Save();
        DockPanel.SetDock(save, Dock.Right);
        buttons.Children.Add(save);
        var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 78, Margin = new(0, 0, 8, 0) };
        DockPanel.SetDock(cancel, Dock.Right);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Loaded += (_, _) => (clone ? source : git ? privateKey : username).Focus();

        void AddField(string label, string id, Control field, UIElement? row = null)
        {
            AutomationProperties.SetAutomationId(field, id);
            field.MinHeight = 31;
            panel.Children.Add(new Label { Content = label, Target = field, Padding = new(0, 0, 0, 4) });
            var container = new Border { Child = row ?? field, Margin = new(0, 0, 0, 10) };
            panel.Children.Add(container);
        }

        void ShowError(string? message)
        {
            error.Text = message ?? "";
            error.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        }

        void Save()
        {
            if (clone && string.IsNullOrWhiteSpace(source.Text))
            {
                ShowError("请输入仓库地址。");
                return;
            }
            RepositoryAuthentication? authentication;
            if (git)
            {
                var key = privateKey.Text.Trim();
                if (key.Length > 0 && (!Path.IsPathFullyQualified(key) || !File.Exists(key)))
                {
                    ShowError("请选择一个存在的 SSH 私钥文件。");
                    return;
                }
                authentication = key.Length == 0 ? null : new(privateKey: Path.GetFullPath(key));
            }
            else
            {
                var user = username.Text.Trim();
                var secret = password.Password;
                if (user.Length == 0 || user.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
                {
                    ShowError("请输入有效的 SVN 用户名。");
                    return;
                }
                if (secret.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
                {
                    ShowError("SVN 密码须为单行文本。");
                    return;
                }
                authentication = new(username: user, password: secret);
            }
            Source = clone ? source.Text.Trim() : null;
            Finish(authentication);
        }

        void Finish(RepositoryAuthentication? authentication)
        {
            try
            {
                persist?.Invoke(authentication);
            }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                ShowError($"无法保存认证设置。{problem.Message}");
                return;
            }
            Authentication = authentication;
            DialogResult = true;
        }
    }
}
