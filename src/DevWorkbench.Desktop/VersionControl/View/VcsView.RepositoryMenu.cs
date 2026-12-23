using System.Windows;
using System.Windows.Controls;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    internal void PrepareRepositoryMenu(MenuItem working, MenuItem paths, MenuItem commits)
    {
        working.Items.Clear();
        paths.Items.Clear();
        commits.Items.Clear();
        if (RepositoryTabs.SelectedItem is VcsRepository repository && RepositoryMenuState.Ready)
        {
            PopulateWorkingMenu(working, repository);
            var list = StagedFiles.SelectedItems.Count > 0 ? StagedFiles : ChangedFiles;
            var selection = list.SelectedItems.Cast<object>().ToArray();
            if (selection.Length > 0)
            {
                if (selection.All(item => FolderPath(item) is null) || selection.All(item => FolderPath(item) is not null))
                    FileMenu(list, paths, selection[0]);
                else
                    paths.Items.Add(new MenuItem { Header = UiText.Get("请分别选择文件或文件夹"), IsEnabled = false });
            }
            if (HistoryView.IsChecked == true && _revisionPair is null)
                CommitMenu(commits);
        }
        working.IsEnabled = working.HasItems;
        paths.IsEnabled = paths.HasItems;
        commits.IsEnabled = commits.HasItems;
    }

    private void PopulateWorkingMenu(MenuItem menu, VcsRepository repository)
    {
        var git = repository.Kind == RepositoryKind.Git;
        AddMenuItem(menu, "WorkingStatus", UiText.Get("查看工作区状态…"), () => ShowRepositoryOutput(repository,
            "查看工作区状态", token => git
                ? RepositoryCommand.CheckedAsync(repository, token, "-c", "core.quotePath=false", "status", "--short", "--branch", "--ignored", "--untracked-files=normal")
                : RepositoryCommand.CheckedAsync(repository, token, "status", "--no-ignore", "--ignore-externals", "--", ".")));
        if (git)
        {
            AddMenuItem(menu, "GitWorktrees", UiText.Get("查看工作树…"), () => ShowRepositoryOutput(repository,
                "查看工作树", token => RepositoryCommand.CheckedAsync(repository, token, "worktree", "list")));
            AddMenuItem(menu, "GitBranches", UiText.Get("查看分支跟踪关系…"), () => ShowRepositoryOutput(repository,
                "查看分支跟踪关系", token => RepositoryCommand.CheckedAsync(repository, token, "branch", "-vv", "--no-color")));
        }
        else
            AddMenuItem(menu, "SvnLists", UiText.Get("查看变更列表…"), () => ShowRepositoryOutput(repository,
                "查看变更列表", token => VcsSvnFiles.SvnListsAsync(repository, token)));
        if (HistoryView.IsChecked == true || _working is not { } state) return;
        menu.Items.Add(new Separator());
        var changes = state.Changes;
        var untracked = changes.Where(file => file.Area == ChangeArea.Untracked).ToArray();
        var tracked = changes.Where(file => file.Area == ChangeArea.Working).ToArray();
        var review = git ? changes.Where(file => file.Area == ChangeArea.Staged).ToArray()
            : tracked.Where(RepositoryCommit.CanCommitSvnFile).ToArray();
        if (git)
        {
            var staged = review;
            AddMenuItem(menu, "GitStageAll", UiText.Get("暂存全部"),
                async () => await WriteSelectionAsync(repository, "暂存全部", token => VcsGitFiles.StageAllGitFilesAsync(repository, token)),
                !state.HasConflicts && tracked.Length + untracked.Length > 0);
            AddMenuItem(menu, "GitStageTracked", UiText.Get("仅暂存已跟踪文件"),
                async () => await WriteSelectionAsync(repository, "仅暂存已跟踪文件", token => RepositoryCommit.StageAsync(repository, tracked, false, token)),
                tracked.Length > 0);
            AddMenuItem(menu, "GitUnstageAll", UiText.Get("取消全部暂存"), async () => await UnstageAllAsync(repository),
                staged.Length > 0 && !state.HasConflicts);
            AddMenuItem(menu, "GitCommitStaged", UiText.Get("准备提交暂存区…"), () =>
            {
                SetDiffFocus(false);
                CommitMessage.Focus();
            }, !state.HasConflicts && (staged.Length > 0 || AmendCommit.IsChecked == true));
            var unstaged = tracked.Where(file => !file.IsSubmodule).ToArray();
            AddMenuItem(menu, "GitDiscardTracked", UiText.Get("撤销全部未暂存文件变更…"),
                async () => await DiscardGitChangesAsync(repository, unstaged), unstaged.Length > 0);
            menu.Items.Add(new Separator());
            AddMenuItem(menu, "GitWorkingPatch", UiText.Get("导出未暂存的受控文件补丁…"),
                async () => await SaveSelectedGitPatchAsync(repository, tracked), tracked.Length > 0);
            AddMenuItem(menu, "GitIndexPatch", UiText.Get("导出暂存区补丁…"),
                async () => await SaveSelectedGitPatchAsync(repository, staged), staged.Length > 0);
        }
        else
        {
            AddMenuItem(menu, "SvnAddSelected", UiText.Get("加入版本控制"),
                async () => await ChangeStageAsync(false), StageButton.IsEnabled);
            AddMenuItem(menu, "SvnCommitSelected", UiText.Get("提交所选文件…"),
                () => CommitSelected(CommitButton, new RoutedEventArgs()), CommitButton.IsEnabled);
            AddMenuItem(menu, "SvnAddAll", UiText.Get("全部加入版本控制…"),
                async () => await WriteSelectionAsync(repository, "全部加入版本控制",
                    token => VcsSvnFiles.AddSvnFolderChangesAsync(repository, untracked, token), untracked,
                    "将全部未跟踪项加入版本控制？目录会递归添加。"), untracked.Length > 0);
            var versioned = review;
            AddMenuItem(menu, "SvnWorkingPatch", UiText.Get("导出工作副本补丁…"), async () =>
                await SavePatchAsync(repository, UiText.Get("保存文件补丁"), "changes.patch",
                    (output, token) => PatchExport.ExportSvnWorkingPatchAsync(repository, versioned, output, token)), versioned.Length > 0);
        }
        AddMenuItem(menu, "WorkingReview", UiText.Get(git ? "审查全部已暂存文件" : "审查全部可提交变更"),
            () => ReviewFiles(repository, review), review.Length > 0);
    }

    private bool ShowRepositoryOutput(VcsRepository repository, string title, Func<CancellationToken, Task<string>> read,
        string? action = null)
    {
        if (_closed || !RepositoryMenuState.Ready || !Equals(RepositoryTabs.SelectedItem, repository)) return false;
        var dialog = new WorkbenchDialog
        {
            Title = $"{UiText.Get(title)} · {repository.Name}", Owner = Window.GetWindow(this),
            Width = 760, Height = 490, MinWidth = 420, MinHeight = 280,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        var panel = new DockPanel { Margin = new Thickness(14) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0) };
        var next = new Button { Content = action is null ? "" : UiText.Get(action), IsEnabled = false,
            Visibility = action is null ? Visibility.Collapsed : Visibility.Visible, Margin = new Thickness(0, 0, 8, 0) };
        next.SetResourceReference(StyleProperty, "PrimaryButton");
        next.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(next);
        buttons.Children.Add(new Button { Content = UiText.Get("关闭"), IsCancel = true, MinWidth = 76 });
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(buttons);
        var output = new TextBox { IsReadOnly = true, Text = UiText.Get("正在读取…"), Padding = new Thickness(12),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new System.Windows.Media.FontFamily("Consolas, Microsoft YaHei UI") };
        panel.Children.Add(output);
        dialog.Content = panel;
        var request = new RepositoryRead();
        dialog.Closed += (_, _) => request.Close();
        dialog.Loaded += async (_, _) => await request.RunAsync(read, result =>
        {
            output.Text = string.IsNullOrWhiteSpace(result) ? UiText.Get("没有可应用的变更。") : result;
            next.IsEnabled = !string.IsNullOrWhiteSpace(result);
        }, error => output.Text = error);
        return dialog.ShowDialog() == true;
    }

    private Task UnstageAllAsync(VcsRepository repository) => _working is { HasConflicts: false } state
        ? WriteSelectionAsync(repository, "取消全部暂存", token => RepositoryCommit.StageAsync(repository,
            state.Changes.Where(file => file.Area == ChangeArea.Staged).ToArray(), true, token)) : Task.CompletedTask;

    private void AddStopTracking(ItemsControl menu, VcsRepository repository, VcsChange[] files)
    {
        if (_working is not { } state) return;
        var targets = VcsGitFiles.StopTrackingCandidates(files, state.Changes);
        if (targets.Length == 0) return;
        AddMenuItem(menu, "GitStopTracking", UiText.Format("停止跟踪 {0} 个文件（保留本地）…", targets.Length),
            async () => await WriteSelectionAsync(repository, "停止跟踪", token => VcsGitFiles.StopTrackingAsync(repository, targets, token),
                targets, "将以下文件的删除操作放入暂存区？磁盘文件会保留，提交后仓库中将不再包含这些文件。"), RepositoryMenuState.Ready);
    }

    private async Task WriteSelectionAsync(VcsRepository repository, string title, Func<CancellationToken, Task> operation,
        VcsChange[]? targets = null, string? prompt = null)
    {
        bool Ready() => !_closed && HistoryView.IsChecked != true && Equals(RepositoryTabs.SelectedItem, repository) && RepositoryMenuState.Ready;
        if (!Ready()) return;
        var caption = UiText.Get(title);
        if (targets is not null && prompt is not null && (WorkbenchMessage.Show(Window.GetWindow(this),
                $"{UiText.Get(prompt)}\n\n{GitFileSelectionLabel(targets)}", caption, MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes || !Ready())) return;
        await RunWriteAsync(repository, caption, async token =>
        {
            await operation(token);
            return UiText.Format("{0}已完成。", caption);
        }, workingOnly: true);
    }
}
