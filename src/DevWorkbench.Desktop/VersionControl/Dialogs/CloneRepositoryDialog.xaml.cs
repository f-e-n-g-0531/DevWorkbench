using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed partial class CloneRepositoryDialog : WorkbenchDialog
{
    private readonly RepositoryCredentials _credentials;
    private readonly bool _svn;
    private CancellationTokenSource? _connectionCheck;
    private string _suggestedName = "";
    private bool _closed;
    private bool _initialized;

    internal string Source { get; private set; } = "";
    internal string Destination { get; private set; } = "";
    internal string? PrivateKey { get; private set; }
    internal RepositoryAuthentication? Authentication { get; private set; }
    internal RepositoryAuthentication? EffectiveSvnAuthentication { get; private set; }

    internal CloneRepositoryDialog(RepositoryCredentials credentials, string? initialDirectory, RepositoryKind kind)
    {
        _credentials = credentials;
        _svn = kind == RepositoryKind.Svn;
        InitializeComponent();
        if (_svn)
        {
            Title = UiText.Get("拉取 SVN 仓库");
            Description.Text = UiText.Get("将 SVN 仓库检出为本地工作副本");
            RepositoryUrl.Tag = UiText.Get("SVN 仓库 URL");
            CloneButton.Content = UiText.Get("拉取");
            GitAuthentication.Visibility = Visibility.Collapsed;
            SvnAuthentication.Visibility = Visibility.Visible;
        }
        ParentFolder.Text = Directory.Exists(initialDirectory) ? initialDirectory!
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _initialized = true;
        UpdateButtons();
        Loaded += (_, _) => RepositoryUrl.Focus();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _connectionCheck?.Cancel();
        base.OnClosed(e);
    }

    private void ChangeSource(object sender, TextChangedEventArgs e)
    {
        if (!_initialized)
            return;

        var suggestion = SuggestName(RepositoryUrl.Text.Trim());
        if (RepositoryName.Text.Length == 0 || RepositoryName.Text == _suggestedName)
            RepositoryName.Text = suggestion;
        _suggestedName = suggestion;
        ChangeField(sender, e);
    }

    private void ChangeField(object sender, RoutedEventArgs e)
    {
        if (!_initialized)
            return;

        ConnectionStatus.Text = "";
        ClearValidation();
    }

    private void ChangeName(object sender, TextChangedEventArgs e) => ClearValidation();

    private void ClearValidation()
    {
        if (!_initialized)
            return;

        ShowValidation(null);
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var hasSource = !string.IsNullOrWhiteSpace(RepositoryUrl.Text);
        var ready = _connectionCheck is null && hasSource && !string.IsNullOrWhiteSpace(ParentFolder.Text);
        TestConnectionButton.IsEnabled = ready;
        CloneButton.IsEnabled = ready && !string.IsNullOrWhiteSpace(RepositoryName.Text);
    }

    private void BrowseParent(object sender, RoutedEventArgs e)
    {
        var picker = new WorkbenchPathPicker(WorkbenchPathPicker.Mode.Folder) { Title = UiText.Get("选择父目录") };
        if (Directory.Exists(ParentFolder.Text.Trim()))
            picker.InitialDirectory = ParentFolder.Text.Trim();
        if (picker.ShowDialog(this) == true)
            ParentFolder.Text = picker.FolderName;
    }

    private void BrowsePrivateKey(object sender, RoutedEventArgs e)
    {
        var picker = new WorkbenchPathPicker(WorkbenchPathPicker.Mode.OpenFile) { Title = UiText.Get("选择 OpenSSH 私钥") };
        if (picker.ShowDialog(this) == true)
            SshKey.Text = picker.FileName;
    }

    private async void TestConnection(object sender, RoutedEventArgs e)
    {
        if (_connectionCheck is not null)
            return;
        ShowValidation(null);
        var parent = ParentFolder.Text.Trim();
        if (!TryReadSettings(parent, out _, out var privateKey, out var svnAuthentication))
            return;

        using var check = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _connectionCheck = check;
        Form.IsEnabled = false;
        UpdateButtons();
        SetConnectionStatus(UiText.Get("正在测试连接…"), "WorkbenchMuted");
        try
        {
            var source = RepositoryUrl.Text.Trim();
            if (_svn)
                await RepositorySetup.TestSvnConnectionAsync(parent, source, svnAuthentication, check.Token);
            else
                await RepositorySetup.TestGitConnectionAsync(parent, source, privateKey, check.Token);
            if (!_closed)
                SetConnectionStatus(UiText.Get("连接成功"), "WorkbenchSuccess");
        }
        catch (OperationCanceledException)
        {
            if (!_closed)
                SetConnectionStatus(UiText.Get("连接超时。"), "WorkbenchWarning");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
        {
            if (!_closed)
            {
                SetConnectionStatus(UiText.Get("连接失败"), "WorkbenchWarning");
                ShowValidation(error.Message);
            }
        }
        finally
        {
            _connectionCheck = null;
            if (!_closed)
            {
                Form.IsEnabled = true;
                UpdateButtons();
            }
        }
    }

    private void ConfirmClone(object sender, RoutedEventArgs e)
    {
        var parent = ParentFolder.Text.Trim();
        if (!TryReadSettings(parent, out var authentication, out var privateKey, out var svnAuthentication))
            return;

        var name = RepositoryName.Text.Trim();
        if (!WindowsFileName.IsValid(name))
        {
            ShowValidation(UiText.Get("请输入可用作文件夹名称的仓库名。"));
            return;
        }

        try
        {
            var destination = Path.Combine(parent, name);
            if (File.Exists(destination) || (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any()))
            {
                ShowValidation(UiText.Get("目标已存在且不是空文件夹，请更改仓库名称或父目录。"));
                return;
            }

            Source = RepositoryUrl.Text.Trim();
            Destination = destination;
            Authentication = authentication;
            PrivateKey = privateKey;
            EffectiveSvnAuthentication = svnAuthentication;
            DialogResult = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowValidation(error.Message);
        }
    }

    private bool TryReadSettings(string parent, out RepositoryAuthentication? authentication, out string? privateKey,
        out RepositoryAuthentication? svnAuthentication)
    {
        authentication = null;
        privateKey = null;
        svnAuthentication = null;
        if (!Path.IsPathFullyQualified(parent) || !Directory.Exists(parent))
        {
            ShowValidation(UiText.Get("请选择一个存在的父目录。"));
            return false;
        }

        if (_svn)
        {
            var source = RepositoryUrl.Text.Trim();
            if (!source.Contains("://", StringComparison.Ordinal) || !Uri.TryCreate(source, UriKind.Absolute, out var uri)
                || (uri.Scheme is not ("http" or "https" or "svn" or "file") && !uri.Scheme.StartsWith("svn+", StringComparison.Ordinal))
                || uri.UserInfo.Contains(':'))
            {
                ShowValidation(UiText.Get("请输入有效的 SVN 仓库 URL，并在认证区填写密码。"));
                return false;
            }
            try
            {
                authentication = RepositoryAuthentication.FromSvnInput(SvnUsername.Text, SvnPassword.Password, allowDefault: true);
                svnAuthentication = authentication ?? _credentials.ReadDefaultAuthentication(RepositoryKind.Svn);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                ShowValidation(error.Message);
                return false;
            }
        }

        var key = SshKey.Text.Trim();
        if (key.Length > 0)
        {
            if (!Path.IsPathFullyQualified(key) || !File.Exists(key))
            {
                ShowValidation(UiText.Get("请选择一个存在的 SSH 私钥文件。"));
                return false;
            }
            privateKey = Path.GetFullPath(key);
            authentication = new(privateKey: privateKey);
            return true;
        }

        try
        {
            privateKey = _credentials.ReadDefaultAuthentication(RepositoryKind.Git)?.PrivateKey;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowValidation(UiText.Format("无法读取默认 SSH 设置。{0}", error.Message));
            return false;
        }
    }

    private void SetConnectionStatus(string message, string color)
    {
        ConnectionStatus.Text = message;
        ConnectionStatus.SetResourceReference(TextBlock.ForegroundProperty, color);
    }

    private void ShowValidation(string? message)
    {
        ValidationMessage.Text = message ?? "";
        ValidationMessage.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private string SuggestName(string source)
    {
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && !uri.IsFile
            && source.Contains("://", StringComparison.Ordinal))
            source = Uri.UnescapeDataString(uri.AbsolutePath);

        var path = source.TrimEnd('/', '\\');
        var separator = path.LastIndexOfAny(['/', '\\']);
        if (separator < 0)
            separator = path.LastIndexOf(':');
        var name = path[(separator + 1)..];
        if (!_svn && name.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        return WindowsFileName.IsValid(name) ? name : "";
    }
}
