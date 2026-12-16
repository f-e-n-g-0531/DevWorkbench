using System.IO;
using System.Windows;
using System.Windows.Controls;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private static string? FolderPath(object? item) => item switch
    {
        ChangeFolder folder => folder.Path.TrimEnd('/'),
        VcsChange { IsDirectory: true } directory => directory.Path.TrimEnd('/'),
        _ => null
    };

    private void PopulateChangeFolderMenu(ContextMenu menu, VcsRepository repository, string[] folders,
        bool staged, bool history)
    {
        var fullPaths = folders.Select(folder => LocalFilePath(repository, folder)).ToArray();
        var files = _fileTree.InFolders(folders, staged);
        var ready = !_closed && RepositoryMenuState.Ready && fullPaths.All(path => path is not null) && files.Length > 0;
        if (fullPaths is [string path])
            AddMenuItem(menu, "FolderContextReveal", UiText.Get("在资源管理器中显示"),
                () => RevealFile(path), Directory.Exists(path));

        if (!history && _working is { } working && ready)
        {
            if (repository.Kind == RepositoryKind.Git)
                AddGitActions();
            else
                AddSvnActions(working);
            AddMenuItem(menu, "FolderContextAiReview", UiText.Get("AI 代码审查"),
                () => ReviewFiles(repository, files));
        }
        else if (history && ready)
        {
            var commit = (CommitList.SelectedItem as HistoryRow)?.Commit;
            var parent = repository.Kind == RepositoryKind.Git && commit is not null ? SelectedGitParent(commit) : null;
            var comparison = ActiveComparison;
            if (commit is not null || comparison is not null)
                AddMenuItem(menu, "FolderContextAiReview", UiText.Get("AI 代码审查"),
                    () => ReviewFiles(repository, files, commit, parent, comparison, CurrentDiffEncoding));
        }

        if (menu.Items.Count > 0)
            menu.Items.Add(new Separator());
        AddMenuItem(menu, "FolderContextCopyRelative", UiText.Get("复制相对路径"),
            () => CopyContextText(string.Join(Environment.NewLine, folders)));
        AddMenuItem(menu, "FolderContextCopyPath", UiText.Get("复制完整路径"),
            () => CopyContextText(string.Join(Environment.NewLine, fullPaths)), fullPaths.All(path => path is not null));

        void AddGitActions()
        {
            var stageTitle = staged ? "取消暂存文件夹" : "暂存文件夹";
            AddMenuItem(menu, "FolderContextStage", UiText.Get(stageTitle),
                async () => await Write(stageTitle, token => VcsReader.StageAsync(repository, files, staged, token)));
            if (!staged)
            {
                var tracked = files.Where(file => file.Area == ChangeArea.Working && !file.IsSubmodule).ToArray();
                if (tracked.Length > 0)
                    AddMenuItem(menu, "FolderContextDiscard", UiText.Get("撤销文件夹内的变更…"),
                        async () => await DiscardGitChangesAsync(repository, tracked));

                AddGitFolderDeleteMenu(menu, repository, folders);

                if (files.All(file => !file.IsDirectory && !file.IsSubmodule
                    && file.Area is ChangeArea.Working or ChangeArea.Untracked))
                    AddMenuItem(menu, "FolderContextStash", UiText.Get("贮藏文件夹…"),
                        async () => await StashGitChangesAsync(repository, files));
            }
            if (files.All(file => !file.IsDirectory && !file.IsSubmodule && file.Area != ChangeArea.Conflict))
                AddMenuItem(menu, "FolderContextSavePatch", UiText.Get("另存为文件补丁…"),
                    async () => await SaveSelectedGitPatchAsync(repository, files));
        }

        void AddSvnActions(VcsWorkingState working)
        {
            var untracked = files.Where(file => file.Area == ChangeArea.Untracked).ToArray();
            if (untracked.Length > 0)
                AddMenuItem(menu, "FolderContextStage", UiText.Get("加入版本控制"),
                    async () => await Write("加入版本控制", token => VcsReader.AddSvnFolderChangesAsync(repository, untracked, token)));
            if (!untracked.Any(file => file.IsDirectory && folders.Contains(file.Path.TrimEnd('/'), StringComparer.Ordinal)))
            {
                AddMenuItem(menu, "SvnFolderUpdate", UiText.Get("更新所选路径…"),
                    async () => await UpdateSvnPathsAsync(repository, folders));
                if (folders.Length == 1)
                    AddMenuItem(menu, "SvnFolderDetails", UiText.Get("信息与属性…"), () => ShowSvnDetails(repository, folders[0]));
            }
            var untrackedFolders = untracked.Where(file => file.IsDirectory
                && folders.Contains(file.Path.TrimEnd('/'), StringComparer.Ordinal)).ToArray();
            AddDeleteUntrackedMenuItem(menu, repository, untrackedFolders, ready);
            var parents = untrackedFolders.Select(file => Path.GetDirectoryName(file.Path) is { Length: > 0 } parent ? parent : ".")
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (parents is [var parentDirectory])
                AddMenuItem(menu, "SvnFolderContextIgnore", UiText.Get("加入目录的 svn:ignore"),
                    async () => await Write("加入目录的 svn:ignore", token =>
                        VcsReader.IgnoreSvnFilesAsync(repository, untrackedFolders, parentDirectory, token)));

            var tracked = files.Where(VcsReader.CanCommitSvnFile).OrderByDescending(file => file.Path.Length).ToArray();
            if (tracked.Length > 0)
            {
                AddMenuItem(menu, "SvnFolderContextCommit", UiText.Get("提交所选文件…"), async () =>
                {
                    if (_closed || HistoryView.IsChecked == true || !Equals(RepositoryTabs.SelectedItem, repository)
                        || !RepositoryMenuState.Ready)
                        return;
                    if (string.IsNullOrWhiteSpace(CommitMessage.Text))
                    {
                        CommitMessage.Focus();
                        return;
                    }
                    await CommitFilesAsync(repository, working, tracked);
                });
                AddMenuItem(menu, "FolderContextDiscard", UiText.Get("撤销文件夹内的变更…"), async () =>
                {
                    var title = UiText.Get("撤销文件变更");
                    var prompt = UiText.Get("还原所选项目的本地变更？撤销新增登记后，文件仍保留在磁盘上。");
                    if (WorkbenchMessage.Show(Window.GetWindow(this), $"{prompt}\n\n{GitFileSelectionLabel(tracked)}", title,
                            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
                        await Write("撤销文件变更", token => VcsReader.ApplySvnFileCommandAsync(repository, ["revert"], tracked, token));
                });
                AddMenuItem(menu, "FolderContextSavePatch", UiText.Get("另存为文件补丁…"), async () =>
                    await SavePatchAsync(repository, UiText.Get("保存文件补丁"), "changes.patch",
                        (output, token) => VcsReader.ExportSvnWorkingPatchAsync(repository, tracked, output, token)));
            }
            var conflicts = files.Where(file => file.Area == ChangeArea.Conflict).ToArray();
            if (conflicts.Length > 0)
                AddMenuItem(menu, "SvnFolderContextResolve", UiText.Get("标记为已解决…"), async () =>
                {
                    var title = UiText.Get("标记为已解决");
                    var prompt = UiText.Get("将所选冲突标记为已解决，并保留工作副本中的内容？");
                    if (WorkbenchMessage.Show(Window.GetWindow(this), $"{prompt}\n\n{GitFileSelectionLabel(conflicts)}", title,
                            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
                        await Write("标记为已解决", token =>
                            VcsReader.ApplySvnFileCommandAsync(repository, ["resolve", "--accept", "working"], conflicts, token));
                });
            if (folders is [var folder] && untracked.All(file => !string.Equals(FolderPath(file), folder, StringComparison.Ordinal)))
                AddMenuItem(menu, "FolderContextCopySvnUrl", UiText.Get("复制仓库地址"),
                    async () => await CopySvnFileUrlAsync(repository, token =>
                        VcsReader.SvnWorkingFileUrlAsync(repository, new(folder, "", ChangeArea.Working), token)));
        }

        async Task Write(string label, Func<CancellationToken, Task> action)
        {
            if (_closed || HistoryView.IsChecked == true || !Equals(RepositoryTabs.SelectedItem, repository) || !RepositoryMenuState.Ready)
                return;
            var title = UiText.Get(label);
            await RunWriteAsync(repository, title, async token =>
            {
                await action(token);
                return UiText.Format("{0}已完成。", title);
            });
        }
    }
}
