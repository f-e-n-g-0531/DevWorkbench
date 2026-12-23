using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class MainWindow
{
    private void UpdateRepositoryMenus()
    {
        var (kind, ready, svnAdd, svnCommit, history) = Vcs.RepositoryMenuState;
        var active = ReferenceEquals(Navigation.SelectedItem, VcsTab);
        RepositoryScanDepthMenu.IsEnabled = CanChangeScanDepth;
        ProjectAuthenticationMenu.IsEnabled = active && kind is not null && ready && !_creatingRepository;
        var showGit = active && kind == RepositoryKind.Git;
        var showSvn = active && kind == RepositoryKind.Svn;
        var commandsReady = ready && !_switching && !_creatingRepository;
        SetRepositoryMenu(GitOperationsMenu, showGit, ready);
        SetRepositoryMenu(SvnMenu, showSvn, ready);
        SetRepositoryMenu(QuickRepositoryMenu, showGit || showSvn, commandsReady);
        SetRepositoryMenu(GitFetch, showGit, commandsReady);
        SetRepositoryMenu(GitPull, showGit, commandsReady);
        SetRepositoryMenu(GitPush, showGit, commandsReady);
        SetRepositoryMenu(SvnUpdate, showSvn, commandsReady);
        SetRepositoryMenu(SvnCommit, showSvn, commandsReady && svnCommit);
        SetRepositoryMenu(SvnAdd, showSvn, ready && svnAdd);
        RepositoryActionsDivider.Visibility = showGit || showSvn ? Visibility.Visible : Visibility.Collapsed;
        AdvancedVcsDivider.Visibility = showGit ? Visibility.Visible : Visibility.Collapsed;
        SvnAdvancedDivider.Visibility = showSvn ? Visibility.Visible : Visibility.Collapsed;
        GitCompare.IsEnabled = SvnCompare.IsEnabled = history;
    }

    private void PrepareRepositoryMenu(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.OriginalSource)) return;
        if (ReferenceEquals(sender, GitOperationsMenu))
            Vcs.PrepareRepositoryMenu(GitWorkingMenu, GitPathsMenu, GitCommitMenu);
        else
            Vcs.PrepareRepositoryMenu(SvnWorkingMenu, SvnPathsMenu, SvnRevisionMenu);
    }

    private static void SetRepositoryMenu(MenuItem menu, bool visible, bool enabled)
    {
        if (!visible)
            menu.IsSubmenuOpen = false;
        menu.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        menu.IsEnabled = enabled;
    }

    private void RunGitAction(object sender, RoutedEventArgs e) => Vcs.RunGitAction(sender, e);
    private void QuickChooseRepository(object sender, RoutedEventArgs e) => Vcs.ChooseRepository();

    private void ShowGitSubmodules(object sender, RoutedEventArgs e) => Vcs.ShowGitSubmodules();
    private void ShowGitHubNotifications(object sender, RoutedEventArgs e) => Vcs.ShowGitHubNotifications(sender, e);
    private async void RunSvnAction(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string action })
            await Vcs.RunSvnActionAsync(action);
    }

    private async void UpdateSvn(object sender, RoutedEventArgs e) => await Vcs.UpdateSvnAsync();
    private void ShowChanges(object sender, RoutedEventArgs e) => Vcs.ShowRepositoryView(history: false);
    private void ShowHistory(object sender, RoutedEventArgs e) => Vcs.ShowRepositoryView(history: true);
    private void AddSvnFiles(object sender, RoutedEventArgs e) => Vcs.StageSelected(sender, e);
    private void CommitSvnFiles(object sender, RoutedEventArgs e) => Vcs.CommitSelected(sender, e);
    private void CompareRevisions(object sender, RoutedEventArgs e) => Vcs.CompareHistory(sender, e);

    private void ConfigureRepositoryAuthentication(object sender, RoutedEventArgs e) => Vcs.ConfigureAuthentication();

    private async void CreateRepository(object sender, RoutedEventArgs e)
    {
        if (_creatingRepository || Vcs.IsWriting)
            return;
        var clone = ReferenceEquals(sender, CloneRepository);
        var checkout = ReferenceEquals(sender, CheckoutSvnRepository);
        var kind = checkout ? RepositoryKind.Svn : RepositoryKind.Git;
        var initialDirectory = _workspace is { Availability: WorkspaceAvailability.Available } current ? current.Path : null;
        CloneRepositoryDialog? dialog = null;
        string destination;
        if (clone || checkout)
        {
            dialog = new CloneRepositoryDialog(_session.Credentials, initialDirectory, kind) { Owner = this };
            if (dialog.ShowDialog() != true)
                return;
            destination = dialog.Destination;
        }
        else
        {
            var picker = new WorkbenchPathPicker(WorkbenchPathPicker.Mode.Folder) { Title = UiText.Get("选择 Git 仓库目录") };
            if (initialDirectory is not null)
                picker.InitialDirectory = initialDirectory;
            if (picker.ShowDialog(this) != true)
                return;
            destination = picker.FolderName;
        }

        var repository = new VcsRepository(destination, kind);
        var operation = checkout ? UiText.Get("拉取 SVN 仓库")
            : clone ? UiText.Get("克隆 Git 仓库") : UiText.Get("初始化 Git 仓库");
        _creatingRepository = true;
        UpdateControls();
        ShowNotice(UiText.Format("正在{0}…", operation));
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            if (checkout && dialog is not null)
                await RepositorySetup.CheckoutSvnRepositoryAsync(destination, dialog.Source, dialog.EffectiveSvnAuthentication, timeout.Token);
            else if (dialog is not null)
                await RepositorySetup.CloneGitRepositoryAsync(destination, dialog.Source, dialog.PrivateKey, timeout.Token);
            else
                await RepositorySetup.InitializeGitRepositoryAsync(destination, timeout.Token);
            _session.Operations.Record(repository, operation, VcsOperationResult.Succeeded, UiText.Format("{0}已完成。", operation));
            string? authenticationError = null;
            if (dialog is not null)
            {
                try
                {
                    _session.Credentials.RememberAuthentication(repository, dialog.Authentication);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    authenticationError = UiText.Format("{0}已完成。无法保存认证设置。{1}", operation, error.Message);
                    _session.Operations.Record(repository, UiText.Get("保存认证设置"), VcsOperationResult.Failed, authenticationError);
                }
            }
            await SwitchWorkspaceAsync(token => Client.OpenWorkspaceAsync(destination, token));
            Navigation.SelectedItem = VcsTab;
            if (authenticationError is not null)
                ShowNotice(authenticationError);
        }
        catch (OperationCanceledException)
        {
            var message = UiText.Format("{0}超时。请核对目标目录。", operation);
            _session.Operations.Record(repository, operation, VcsOperationResult.TimedOut, message);
            ShowNotice(message);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
        {
            _session.Operations.Record(repository, operation, VcsOperationResult.Failed, error.Message);
            ShowNotice(error.Message);
        }
        finally
        {
            _creatingRepository = false;
            UpdateControls();
        }
    }

    private void ShowWriteProgress(VcsRepository repository, string operation)
    {
        _feedbackTimer.Stop();
        VcsFeedbackText.Text = $"{repository.Label} · {UiText.Format("正在{0}…", operation)}";
        VcsFeedbackText.ToolTip = repository.Path;
        VcsFeedbackText.SetResourceReference(ForegroundProperty, "WorkbenchAccent");
        VcsFeedback.Visibility = Visibility.Visible;
    }

    private void ShowVcsResult(VcsOperationEntry entry)
    {
        _feedbackTimer.Stop();
        var problem = entry.Result is VcsOperationResult.Failed or VcsOperationResult.TimedOut or VcsOperationResult.NeedsAttention;
        var summary = $"{entry.Repository} · {entry.Operation} · {entry.ResultLabel}";
        var detail = entry.Message.ReplaceLineEndings(" ").Replace('\t', ' ').Trim();
        VcsFeedbackText.Text = detail.Length == 0 || detail == UiText.Format("{0}已完成。", entry.Operation)
            ? summary : $"{summary}  {detail}";
        VcsFeedbackText.ToolTip = entry.RepositoryPath;
        VcsFeedbackText.SetResourceReference(ForegroundProperty, problem ? "WorkbenchWarning"
            : entry.Result == VcsOperationResult.Canceled ? "WorkbenchMuted" : "WorkbenchSuccess");
        VcsFeedback.Visibility = Visibility.Visible;
        if (!problem)
            _feedbackTimer.Start();
    }

    private void DismissVcsFeedback(object sender, RoutedEventArgs e) => HideVcsFeedback();

    private void HideVcsFeedback()
    {
        _feedbackTimer.Stop();
        VcsFeedback.Visibility = Visibility.Collapsed;
    }
}
