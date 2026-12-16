using System.ComponentModel;
using System.IO;
using System.Net.Mail;
using System.Windows;
using System.Windows.Controls;

namespace DevWorkbench.Desktop;

internal sealed partial class GitSshKeyDialog : WorkbenchDialog
{
    private bool _generating;
    internal string? PrivateKey { get; private set; }

    internal GitSshKeyDialog()
    {
        InitializeComponent();
        Loaded += (_, _) => KeyFileName.Focus();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_generating)
            e.Cancel = true;
    }

    private void ChangeInput(object sender, TextChangedEventArgs e)
    {
        if (GenerateButton is null)
            return;
        Feedback.Visibility = Visibility.Collapsed;
        GenerateButton.IsEnabled = !_generating && !string.IsNullOrWhiteSpace(KeyFileName.Text)
            && !string.IsNullOrWhiteSpace(Email.Text);
    }

    private async void Generate(object sender, RoutedEventArgs e)
    {
        var name = KeyFileName.Text.Trim();
        var email = Email.Text.Trim();
        if (!WindowsFileName.IsValid(name))
        {
            ShowFeedback(UiText.Get("请输入有效的密钥文件名。"));
            KeyFileName.Focus();
            return;
        }
        if (email.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0
            || !MailAddress.TryCreate(email, out var address) || address.Address != email)
        {
            ShowFeedback(UiText.Get("请输入有效的邮箱地址。"));
            Email.Focus();
            return;
        }

        _generating = true;
        Fields.IsEnabled = GenerateButton.IsEnabled = CancelButton.IsEnabled = false;
        Feedback.Visibility = Visibility.Collapsed;
        try
        {
            PrivateKey = await GitSshKeys.GenerateAsync(name, email);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            ShowFeedback(error.Message);
        }
        finally
        {
            _generating = false;
            Fields.IsEnabled = GenerateButton.IsEnabled = CancelButton.IsEnabled = true;
        }
        if (PrivateKey is not null)
            DialogResult = true;
    }

    private void ShowFeedback(string message)
    {
        Feedback.Text = message;
        Feedback.Visibility = Visibility.Visible;
    }
}
