using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Xml;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private void SetWriteLayout(VcsRepository repository, bool history)
    {
        var git = repository.Kind == RepositoryKind.Git;
        StageButton.Visibility = CommitPanel.Visibility = history ? Visibility.Collapsed : Visibility.Visible;
        StagedPanel.Visibility = !history && git ? Visibility.Visible : Visibility.Collapsed;
        StagedRow.Height = !history && git ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        StageButton.Content = git ? "暂存所选" : "加入版本控制";
        CommitButton.Content = git ? "提交" : "提交到 SVN";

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

        var git = Repositories.SelectedItem is VcsRepository { Kind: RepositoryKind.Git };
        var working = HistoryView.IsChecked != true;
        var state = _working;
        var files = state?.Changes ?? [];
        var stageCount = files.Count(file => file.Area == ChangeArea.Staged);
        var pendingCount = files.Length - stageCount;
        WorkingView.Content = state is null ? "工作区变更" : $"工作区变更 ({files.Length})";
        var conflict = git && files.Any(file => file.Area == ChangeArea.Conflict);
        var selected = ChangedFiles.SelectedItems.OfType<VcsChange>().ToArray();
        var svnCount = selected.Count(VcsReader.CanCommitSvnFile);
        var ready = !_writing && working && state is not null;
        var amend = git && AmendCommit.IsChecked == true;

        UnstagedHeading.Text = !working ? "文件" : git ? $"待暂存 ({pendingCount})" : $"变更文件 ({pendingCount})";
        StagedHeading.Text = $"已暂存 ({stageCount})";
        CommitScope.Text = git
            ? conflict ? "请先处理冲突" : amend ? $"替换上次提交 · {stageCount} 个暂存文件" : $"提交全部 {stageCount} 个已暂存文件"
            : $"提交 {svnCount} 个选中文件";
        CommitButton.Content = git ? amend ? "修订" : "提交" : "提交到 SVN";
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
        Repositories.IsEnabled = !_writing && Repositories.HasItems;
        RepositoryTabs.IsEnabled = Repositories.IsEnabled;
        ReferenceList.IsEnabled = !_writing;
        VcsRefresh.IsEnabled = !_writing && _workspace is { Availability: WorkspaceAvailability.Available };
        WorkingView.IsEnabled = HistoryView.IsEnabled = !_writing && Repositories.SelectedItem is VcsRepository;
        ChangedFiles.IsEnabled = StagedFiles.IsEnabled = !_writing;
        UpdateGitToolbar();
        UpdateHunkButton();
        UpdateConflictButton();
        UpdateImageButton();
    }

    private async void ChangeAmend(object sender, RoutedEventArgs e)
    {
        UpdateWriteControls();
        if (AmendCommit?.IsChecked != true || _working?.Index is not { Head: not "(initial)" } index
            || Repositories.SelectedItem is not VcsRepository repository
            || CommitMessage.Text.Length > 0 || CommitDescription.Text.Length > 0)
            return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var previous = await VcsReader.GitCommitMessageAsync(repository, index.Head, timeout.Token);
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
            ShowWriteStatus("读取上次提交说明超时。");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or Win32Exception)
        {
            ShowWriteStatus(error.Message);
        }
    }

    private async void StageSelected(object sender, RoutedEventArgs e) => await ChangeStageAsync(unstage: false);
    private async void UnstageSelected(object sender, RoutedEventArgs e) => await ChangeStageAsync(unstage: true);

    private async Task ChangeStageAsync(bool unstage)
    {
        var button = unstage ? UnstageButton : StageButton;
        if (!button.IsEnabled || Repositories.SelectedItem is not VcsRepository repository)
            return;

        var list = unstage ? StagedFiles : ChangedFiles;
        var chosen = list.SelectedItems.OfType<VcsChange>().ToArray();
        var git = repository.Kind == RepositoryKind.Git;
        var result = unstage ? "已取消暂存。" : git ? "已暂存所选文件。" : "已将所选项加入版本控制。";
        if (git && _previewFile is { } file)
            _rememberedFile = file with { Area = unstage ? ChangeArea.Working : ChangeArea.Staged };
        await RunWriteAsync(repository, async token =>
        {
            await VcsReader.StageAsync(repository, chosen, unstage, token);
            return result;
        });
    }

    private async void CommitSelected(object sender, RoutedEventArgs e)
    {
        if (!CommitButton.IsEnabled || _working is not { } state || Repositories.SelectedItem is not VcsRepository repository)
            return;

        var message = (_drafts.GetValueOrDefault(repository) ?? new(CommitMessage.Text, CommitDescription.Text)).Message;
        var amend = repository.Kind == RepositoryKind.Git && AmendCommit.IsChecked == true;
        var sign = repository.Kind == RepositoryKind.Git && SignCommit.IsChecked == true;
        var selected = ChangedFiles.SelectedItems.OfType<VcsChange>().ToArray();
        await RunWriteAsync(repository, async token =>
        {
            var result = await VcsReader.CommitAsync(repository, state.Index, selected, message, token, amend, sign);
            var output = result.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var headline = repository.Kind == RepositoryKind.Git ? output.FirstOrDefault() : output.LastOrDefault();
            return headline is null ? "提交成功。" : $"提交成功 · {headline.Trim()}";
        }, committed: true);
    }

    private async Task RunWriteAsync(VcsRepository repository, Func<CancellationToken, Task<string>> write, bool committed = false)
    {
        if (_closed || _writing)
            return;

        var workspace = _workspace?.Id;
        var didCommit = false;
        ResetRead();
        _writing = true;
        UpdateWriteControls();
        ShowWriteStatus(committed ? "正在提交…" : "正在更新文件状态…");
        string result;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            result = await write(timeout.Token);
            if (committed)
            {
                didCommit = true;
                if (_draftRepository == repository)
                {
                    AmendCommit.IsChecked = false;
                    CommitMessage.Clear();
                    CommitDescription.Clear();
                }
                _drafts.Remove(repository);
            }
        }
        catch (OperationCanceledException)
        {
            result = "操作超时。列表将刷新，请核对当前状态和历史。";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or Win32Exception or XmlException)
        {
            result = error.Message;
        }
        finally
        {
            _writing = false;
        }

        if (_closed)
            return;
        UpdateWriteControls();
        if (_workspace?.Id == workspace && Equals(Repositories.SelectedItem, repository))
        {
            if (didCommit)
            {
                _rememberedCommit = null;
                ResetHistoryScope();
            }
            ShowWriteStatus(result);
            LoadRepository();
        }
    }

    private void ShowWriteStatus(string message)
    {
        WriteStatus.Text = message;
        WriteStatus.ToolTip = message;
        WriteStatus.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
