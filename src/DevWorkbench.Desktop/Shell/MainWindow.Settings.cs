using System.IO;
using System.Windows;
using System.Windows.Controls;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class MainWindow
{
    private void SyncSettings()
    {
        var theme = ((App)Application.Current).CurrentTheme;
        DarkThemeOption.IsChecked = theme == DesktopTheme.Dark;
        LightThemeOption.IsChecked = theme == DesktopTheme.Light;
        ChineseLanguageOption.IsChecked = UiText.Language == UiText.Chinese;
        EnglishLanguageOption.IsChecked = UiText.Language == UiText.English;
        SyncScanDepthMenu();
    }

    private bool CanChangeScanDepth => !_switching && !_creatingRepository && Vcs.RepositoryMenuState.Ready
        && _workspace is { Availability: WorkspaceAvailability.Available };

    private void SyncScanDepthMenu()
    {
        RepositoryScanDepthMenu.IsEnabled = CanChangeScanDepth;
        RepositoryScanDepthMenu.Header = _workspace is { Availability: WorkspaceAvailability.Available } workspace
            ? UiText.Format("仓库扫描深度（{0}）…", _session.Repositories.ReadRepositoryScanDepth(workspace.Id))
            : UiText.Get("仓库扫描深度") + "…";
    }

    private void ChangeTheme(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string value } || !Enum.TryParse<DesktopTheme>(value, out var theme))
            return;

        SaveSetting(() =>
        {
            _session.Preferences.RememberTheme(theme);
            ((App)Application.Current).SetTheme(theme);
        });
    }

    private void ChangeLanguage(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string language } || language == UiText.Language)
        {
            SyncSettings();
            return;
        }

        SaveSetting(() =>
        {
            _session.Preferences.RememberLanguage(language);
            UiText.SetLanguage(language);
            Language = System.Windows.Markup.XmlLanguage.GetLanguage(language);
            if (_vcsOperationLog is not null)
                _vcsOperationLog.Language = Language;
            UpdateWorkspaceLabel();
            ShowConnectionState(_connecting ? null : _host is not null);
            Vcs.RefreshLanguage();
            CodeReport.RefreshLanguage();
        });
    }

    private void ChangeRepositoryScanDepth(object sender, RoutedEventArgs e)
    {
        if (!CanChangeScanDepth || _workspace is not { } workspace) return;
        var current = _session.Repositories.ReadRepositoryScanDepth(workspace.Id);
        var dialog = new RepositoryScanDepthDialog(workspace.Path, current) { Owner = this };
        if (dialog.ShowDialog() != true || current == dialog.Depth || !CanChangeScanDepth || _workspace?.Id != workspace.Id)
            return;

        SaveSetting(() =>
        {
            _session.Repositories.RememberRepositoryScanDepth(workspace.Id, dialog.Depth);
            _activationRefresh.Stop();
            Vcs.ShowWorkspace(workspace, refresh: true);
            if (ReferenceEquals(Navigation.SelectedItem, CodeReportTab))
                CodeReport.ShowWorkspace(workspace, _reports);
        });
    }

    private void SyncDiffLayoutSettings(object sender, RoutedEventArgs e)
    {
        var layout = Vcs.CurrentDiffLayout;
        UnifiedDiffOption.IsChecked = layout == "Unified";
        SplitDiffOption.IsChecked = layout == "Split";
        RawDiffOption.IsChecked = layout == "Raw";
    }

    private void ChangeDiffLayout(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string layout })
            Vcs.SetDiffLayout(layout);
        SyncDiffLayoutSettings(sender, e);
    }

    private void SyncDiffEncodingSettings(object sender, RoutedEventArgs e)
    {
        var encoding = Vcs.CurrentDiffEncoding;
        AutoEncodingOption.IsChecked = encoding == DiffEncoding.Auto;
        Utf8EncodingOption.IsChecked = encoding == DiffEncoding.Utf8;
        GbkEncodingOption.IsChecked = encoding == DiffEncoding.Gbk;
    }

    private void ChangeDiffEncoding(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string value } && Enum.TryParse<DiffEncoding>(value, out var encoding))
            Vcs.SetDiffEncoding(encoding);
        SyncDiffEncodingSettings(sender, e);
    }

    private void SaveSetting(Action save)
    {
        try
        {
            save();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowNotice(UiText.Format("无法保存设置。{0}", error.Message));
        }
        finally
        {
            SyncSettings();
        }
    }

    internal bool CanRestartForUpdate => !Vcs.IsWriting && !_creatingRepository;

    private void ShowUpdateWindow(object sender, RoutedEventArgs e)
    {
        if (new UpdateWindow(_session) { Owner = this }.ShowDialog() == true)
        {
            // The update worker shuts down the installed host after the desktop exits.
            _allowClose = true;
            Close();
        }
    }

    private void ShowVcsOperationLog(object sender, RoutedEventArgs e)
    {
        if (_vcsOperationLog is { } window)
        {
            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;
            window.Activate();
            if (ReferenceEquals(sender, FeedbackLog))
                window.ShowLatest();
            return;
        }
        _vcsOperationLog = new VcsOperationLogWindow(_session.Operations) { Owner = this };
        _vcsOperationLog.Closed += (_, _) => _vcsOperationLog = null;
        _vcsOperationLog.Show();
    }

    private void ConfigureDefaultAuthentication(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: RepositoryKind kind }
            && RepositoryAuthenticationDialog.Edit(this, _session.Credentials, kind, repository: null, out _)
            && ReferenceEquals(Navigation.SelectedItem, VcsTab) && Vcs.RepositoryMenuState.Kind == kind)
            Vcs.TryRefreshWhenIdle();
    }
}
