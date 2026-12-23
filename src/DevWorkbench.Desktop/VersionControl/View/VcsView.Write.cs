using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Xml;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    internal event Action<VcsRepository, string>? WriteStarted;

    private void SetWriteLayout(VcsRepository repository, bool history)
    {
        var git = repository.Kind == RepositoryKind.Git;
        StageButton.Visibility = history ? Visibility.Collapsed : Visibility.Visible;
        CommitPanel.Visibility = history || _diffFocused ? Visibility.Collapsed : Visibility.Visible;
        StagedPanel.Visibility = !history && git ? Visibility.Visible : Visibility.Collapsed;
        StageButton.Content = git ? UiText.Get("暂存所选") : UiText.Get("加入版本控制");
        CommitButton.Content = git ? UiText.Get("提交") : UiText.Get("提交到 SVN");

        if (_draftRepository != repository)
        {
            _draftRepository = null;
            AmendCommit.IsChecked = false;
            SignCommit.IsChecked = false;
            var draft = _drafts.GetValueOrDefault(repository);
            CommitMessage.Text = draft?.Subject ?? "";
            CommitDescription.Text = draft?.Description ?? "";
            _draftRepository = repository;
        }
        UpdateWriteControls();
    }

    private void CommitMessageChanged(object sender, TextChangedEventArgs e)
    {
        if (CommitMessage is null || CommitDescription is null)
            return;
        if (_draftRepository is { } repository)
        {
            var draft = _drafts.GetValueOrDefault(repository) ?? new CommitDraft("", "");
            _drafts[repository] = draft with { Subject = CommitMessage.Text, Description = CommitDescription.Text };
        }
        UpdateWriteControls();
    }

    private void UpdateWriteControls()
    {
        if (CommitButton is null || StagedFiles is null || CommitDescription is null)
            return;

        var git = RepositoryTabs.SelectedItem is VcsRepository { Kind: RepositoryKind.Git };
        var working = HistoryView.IsChecked != true;
        var state = _working;
        var stageCount = state?.StagedCount ?? 0;
        var pendingCount = (state?.Changes.Length ?? 0) - stageCount;
        StagedRow.Height = working && git && stageCount > 0 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        StagedFiles.Visibility = stageCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        var conflict = git && state?.HasConflicts == true;
        var selected = ChangedFiles.SelectedItems.OfType<VcsChange>().ToArray();
        var svnCount = selected.Count(RepositoryCommit.CanCommitSvnFile);
        var ready = !_writing && working && state is not null;
        var amend = git && AmendCommit.IsChecked == true;

        UnstagedHeading.Text = !working ? UiText.Get("文件") : git ? UiText.Format("待暂存 ({0})", pendingCount) : UiText.Format("变更文件 ({0})", pendingCount);
        StagedHeading.Text = UiText.Format("已暂存 ({0})", stageCount);
        CommitScope.Text = git
            ? conflict ? UiText.Get("请先处理冲突") : amend ? UiText.Format("替换上次提交 · {0} 个暂存文件", stageCount) : UiText.Format("提交全部 {0} 个已暂存文件", stageCount)
            : UiText.Format("提交 {0} 个选中文件", svnCount);
        CommitButton.Content = git ? amend ? UiText.Get("修订") : UiText.Get("提交") : UiText.Get("提交到 SVN");
        AmendCommit.Visibility = git ? Visibility.Visible : Visibility.Collapsed;
        SignCommit.Visibility = AmendCommit.Visibility;
        SignCommit.IsEnabled = ready && git;
        AmendCommit.IsEnabled = ready && state?.Index is { Head: not "(initial)" };
        StageButton.IsEnabled = ready && selected.Length > 0 &&
            (git ? selected.All(file => file.Area is ChangeArea.Working or ChangeArea.Untracked or ChangeArea.Conflict)
                : selected.All(file => file.Area == ChangeArea.Untracked));
        UnstageButton.IsEnabled = ready && git && StagedFiles.SelectedItems.Count > 0;
        CommitButton.IsEnabled = ready && !string.IsNullOrWhiteSpace(CommitMessage.Text)
            && (git ? !conflict && (amend && AmendCommit.IsEnabled || !amend && stageCount > 0)
                : svnCount > 0 && svnCount == selected.Length);
        CommitMessage.IsReadOnly = CommitDescription.IsReadOnly = _writing;
        RepositoryTabs.IsEnabled = !_writing && RepositoryTabs.HasItems;
        ReferenceList.IsEnabled = !_writing;
        WorkingView.IsEnabled = HistoryView.IsEnabled = !_writing && RepositoryTabs.SelectedItem is VcsRepository;
        ChangedFiles.IsEnabled = StagedFiles.IsEnabled = !_writing;
        SvnSwitchBranch.IsEnabled = _svnBranchReady && RepositoryMenuState.Ready;
        NotifyRepositoryMenuChanged();
        UpdateHunkButton();
        UpdateConflictButton();
    }

    private async void ChangeAmend(object sender, RoutedEventArgs e)
    {
        UpdateWriteControls();
        if (AmendCommit?.IsChecked != true || _working?.Index is not { Head: not "(initial)" } index
            || RepositoryTabs.SelectedItem is not VcsRepository repository
            || CommitMessage.Text.Length > 0 || CommitDescription.Text.Length > 0)
            return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var previous = await RepositoryCommit.GitCommitMessageAsync(repository, index.Head, timeout.Token);
            if (!_closed && _working?.Index == index && _draftRepository == repository && AmendCommit.IsChecked == true
                && CommitMessage.Text.Length == 0 && CommitDescription.Text.Length == 0)
            {
                var draft = CommitDraft.FromMessage(previous);
                CommitMessage.Text = draft.Subject;
                CommitDescription.Text = draft.Description;
                _drafts[repository] = draft;
            }
        }
        catch (OperationCanceledException)
        {
            RecordOperation(repository, UiText.Get("读取上次提交说明"), UiText.Get("读取上次提交说明超时。"), VcsOperationResult.TimedOut);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or Win32Exception)
        {
            RecordOperation(repository, UiText.Get("读取上次提交说明"), error.Message, VcsOperationResult.Failed);
        }
    }

    internal async void StageSelected(object sender, RoutedEventArgs e) => await ChangeStageAsync(unstage: false);
    private async void UnstageSelected(object sender, RoutedEventArgs e) => await ChangeStageAsync(unstage: true);

    private async Task ChangeStageAsync(bool unstage)
    {
        var button = unstage ? UnstageButton : StageButton;
        if (!button.IsEnabled || RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;

        var list = unstage ? StagedFiles : ChangedFiles;
        var chosen = list.SelectedItems.OfType<VcsChange>().ToArray();
        var git = repository.Kind == RepositoryKind.Git;
        var result = unstage ? UiText.Get("已取消暂存。") : git ? UiText.Get("已暂存所选文件。") : UiText.Get("已将所选项加入版本控制。");
        if (git && _previewFile is { } file)
            _rememberedFile = file with { Area = unstage ? ChangeArea.Working : ChangeArea.Staged };
        var operation = unstage ? UiText.Get("取消暂存") : git ? UiText.Get("暂存文件") : UiText.Get("加入版本控制");
        await RunWriteAsync(repository, operation, async token =>
        {
            await RepositoryCommit.StageAsync(repository, chosen, unstage, token);
            return result;
        }, workingOnly: true);
    }

    internal async void CommitSelected(object sender, RoutedEventArgs e)
    {
        if (!CommitButton.IsEnabled || _working is not { } state || RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;

        await CommitFilesAsync(repository, state, ChangedFiles.SelectedItems.OfType<VcsChange>().ToArray());
    }

    private Task CommitFilesAsync(VcsRepository repository, VcsWorkingState state, VcsChange[] selected)
    {
        var message = (_drafts.GetValueOrDefault(repository) ?? new(CommitMessage.Text, CommitDescription.Text)).Message;
        var amend = repository.Kind == RepositoryKind.Git && AmendCommit.IsChecked == true;
        var sign = repository.Kind == RepositoryKind.Git && SignCommit.IsChecked == true;
        return RunWriteAsync(repository, amend ? UiText.Get("修订提交") : UiText.Get("提交"), async token =>
        {
            var result = await RepositoryCommit.CommitAsync(repository, state.Index, selected, message, token, amend, sign);
            var output = result.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var headline = repository.Kind == RepositoryKind.Git ? output.FirstOrDefault() : output.LastOrDefault();
            return headline is null ? UiText.Get("提交成功。") : UiText.Format("提交成功 · {0}", headline.Trim());
        }, committed: true);
    }

    internal Task UpdateSvnAsync() =>
        RepositoryTabs.SelectedItem is VcsRepository { Kind: RepositoryKind.Svn } repository
            ? UpdateSvnAsync(repository) : Task.CompletedTask;

    private async Task UpdateSvnAsync(VcsRepository repository, VcsCommit? revision = null)
    {
        if (_closed || _writing || _comparingVersions || !Equals(RepositoryTabs.SelectedItem, repository))
            return;
        var confirmation = new SvnUpdateDialog(repository.Path, revision?.Abbreviation) { Owner = Window.GetWindow(this) };
        if (confirmation.ShowDialog() != true || _closed || !Equals(RepositoryTabs.SelectedItem, repository))
            return;

        await RunWriteAsync(repository, UiText.Get("更新工作副本"),
            token => SvnOperations.UpdateSvnAsync(repository, token, revision?.Id));
    }

    private async Task RunWriteAsync(VcsRepository repository, string operation,
        Func<CancellationToken, Task<string>> write, bool committed = false, string? checkedOutBranch = null,
        bool showResult = false, bool workingOnly = false, bool switchWorkingCopy = false, bool showFailure = false)
    {
        if (_closed || _writing)
            return;

        var workspace = _workspace?.Id;
        _read.Cancel();
        _ = _workingChangesRequest?.CancelAsync();
        _writing = true;
        UpdateWriteControls();
        try
        {
            WriteStarted?.Invoke(repository, operation);
            var (outcome, result) = await ExecuteWriteAsync(write);
            if (committed && outcome == VcsOperationResult.Succeeded)
            {
                if (_draftRepository == repository)
                {
                    AmendCommit.IsChecked = false;
                    CommitMessage.Clear();
                    CommitDescription.Clear();
                }
                _drafts.Remove(repository);
            }
            RecordOperation(repository, operation, result, outcome);
            if (_closed || _workspace?.Id != workspace || !Equals(RepositoryTabs.SelectedItem, repository))
                return;
            if (outcome == VcsOperationResult.Succeeded && checkedOutBranch is not null)
            {
                LocateBranch(checkedOutBranch, revealReference: true);
                return;
            }
            if (committed && outcome == VcsOperationResult.Succeeded)
            {
                _rememberedCommit = null;
                ResetHistoryScope(clearReferences: false);
            }
            if (showResult || (showFailure && outcome != VcsOperationResult.Succeeded))
                WorkbenchMessage.Show(Window.GetWindow(this), VcsOperationLog.DisplayMessage(result), operation, MessageBoxButton.OK,
                    outcome == VcsOperationResult.Succeeded ? MessageBoxImage.Information : MessageBoxImage.Warning);
            if (switchWorkingCopy)
                LoadRepository();
            else if (HistoryView.IsChecked == true)
                LoadRepository((ComparisonParent.SelectedItem as ParentChoice)?.Id, refresh: true);
            else
            {
                _lastRepositoryRead = System.Diagnostics.Stopwatch.GetTimestamp();
                if (!workingOnly && repository.Kind == RepositoryKind.Svn)
                    RefreshSvnBranch(repository);
                await LoadWorkingAsync(repository, refresh: true, afterWrite: true, workingOnly: workingOnly);
            }
        }
        finally
        {
            _writing = false;
            if (!_closed)
                UpdateWriteControls();
        }
    }

    private static async Task<(VcsOperationResult Outcome, string Message)> ExecuteWriteAsync(Func<CancellationToken, Task<string>> write)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            return (VcsOperationResult.Succeeded, await Task.Run(() => write(timeout.Token), timeout.Token));
        }
        catch (OperationCanceledException)
        {
            return (VcsOperationResult.TimedOut, UiText.Get("操作超时。列表将刷新，请核对当前状态和历史。"));
        }
        catch (VcsAttentionException error)
        {
            return (VcsOperationResult.NeedsAttention, error.Message);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or Win32Exception or XmlException)
        {
            return (VcsOperationResult.Failed, error.Message);
        }
    }

    private void RecordOperation(VcsRepository? repository, string operation, string message,
        VcsOperationResult result = VcsOperationResult.Succeeded) =>
        _operations?.Record(repository, operation, result, message);
}
