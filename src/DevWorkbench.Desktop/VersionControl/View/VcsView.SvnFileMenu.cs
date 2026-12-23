using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private void PopulateSvnWorkingFileMenu(ItemsControl menu, VcsRepository repository, VcsChange[] files)
    {
        var ready = !_closed && RepositoryMenuState.Ready;
        var allUntracked = files.All(file => file.Area == ChangeArea.Untracked);
        var allTrackedChanges = files.All(RepositoryCommit.CanCommitSvnFile);
        var paths = files.Select(file => LocalFilePath(repository, file.Path)).ToArray();
        var validPaths = paths.All(path => path is not null);
        if (files is [var file])
        {
            var path = paths[0];
            var hasLocalFile = File.Exists(path);
            var location = hasLocalFile || Directory.Exists(path) ? path : Path.GetDirectoryName(path);
            var baseline = file.Status is "M" or "D" or "R" or "U" ? new HistoryFileVersion("BASE", file.Path) : null;
            var encoding = CurrentDiffEncoding;

            AddMenuItem(menu, "FileContextOpen", UiText.Get("打开文件"), () => OpenGitWorkingFile(repository, path!),
                hasLocalFile, "Ctrl+Shift+Alt+O");
            var external = new MenuItem
            {
                Header = UiText.Get("外部对比"),
                IsEnabled = ready && !Directory.Exists(path) && (hasLocalFile || baseline is not null)
            };
            AddMenuItem(external, "FileContextExternalDiff", UiText.Get("使用 Git 配置的工具"),
                async () => await RunGitFileQueryAsync(repository, UiText.Get("外部对比"),
                    token => VcsHistoryFiles.CompareHistoryFileExternallyAsync(repository, file, baseline, null,
                        hasLocalFile ? path : null, token), TimeSpan.FromMinutes(30)));
            menu.Items.Add(external);
            AddMenuItem(menu, "FileContextReveal", UiText.Get("在资源管理器中显示"), () => RevealFile(location!),
                File.Exists(location) || Directory.Exists(location));
            menu.Items.Add(new Separator());
            AddMenuItem(menu, "FileContextBlame", UiText.Get("逐行追踪 / 时间线…"), () => Inspect("逐行追踪"),
                ready && baseline is not null && !Directory.Exists(path));
            AddMenuItem(menu, "FileContextHistory", UiText.Get("文件历史…"), () => OpenFileHistory(repository, baseline!),
                ready && baseline is not null && !file.IsDirectory);
            AddMenuItem(menu, "FileContextSaveAs", UiText.Get("另存为…"), async () =>
                await SaveRepositoryFileAsync(repository, UiText.Get("另存为…"), file.DisplayName,
                    UiText.Get("所有文件 (*.*)|*.*"), async (output, token) =>
                    {
                        if (!hasLocalFile)
                        {
                            await VcsHistoryFiles.ExportHistoryFileAsync(repository, baseline!, output, token);
                            return;
                        }
                        await using var input = File.OpenRead(path!);
                        await input.CopyToAsync(output, token);
                    }), ready && !Directory.Exists(path) && (hasLocalFile || baseline is not null));
            AddMenuItem(menu, "FileContextCopySvnUrl", UiText.Get("复制仓库地址"),
                async () => await CopySvnFileUrlAsync(repository, token => VcsSvnFiles.SvnWorkingFileUrlAsync(repository, file, token)),
                ready && !allUntracked);
            menu.Items.Add(new Separator());

            void Inspect(string tab) => ShowFileDetails(file.Path, tab,
                (mode, token) => VcsHistoryFiles.HistoryFileDetailsAsync(repository, baseline!, mode, encoding, token));
        }

        if (ready && validPaths)
            AddSvnLists(menu, repository, files);
        if (ready && validPaths && files.All(item => item.Area != ChangeArea.Untracked))
        {
            AddSvnIncoming(menu, repository, files.Select(item => item.Path).ToArray());
            AddMenuItem(menu, "SvnUpdatePaths", UiText.Get("更新所选路径…"),
                async () => await UpdateSvnPathsAsync(repository, files.Select(item => item.Path).ToArray()));
            if (files is [var selected])
            {
                AddMenuItem(menu, "SvnDetails", UiText.Get("信息与属性…"), () => ShowSvnDetails(repository, selected.Path));
                if (selected.Status is "M" or "U" && File.Exists(paths[0]))
                {
                    AddMenuItem(menu, "SvnLock", UiText.Get("锁定文件…"),
                        async () => await ChangeSvnLockAsync(repository, selected.Path, false));
                    AddMenuItem(menu, "SvnUnlock", UiText.Get("解除文件锁…"),
                        async () => await ChangeSvnLockAsync(repository, selected.Path, true));
                }
            }
            menu.Items.Add(new Separator());
        }

        AddMenuItem(menu, "FileContextStage", UiText.Get("加入版本控制"),
            async () => await WriteSelectionAsync(repository, "加入版本控制", async token =>
            {
                await VcsSvnFiles.ValidateSvnFileSelectionAsync(repository, files, token);
                await RepositoryCommit.StageAsync(repository, files, unstage: false, token);
            }), ready && validPaths && allUntracked && StageButton.IsEnabled, "Enter");
        AddMenuItem(menu, "SvnFileContextCommit", UiText.Get("提交所选文件…"), () =>
        {
            if (!Equals(RepositoryTabs.SelectedItem, repository) || !ChangedFiles.SelectedItems.OfType<VcsChange>().SequenceEqual(files))
                return;
            if (CommitButton.IsEnabled)
                CommitSelected(CommitButton, new RoutedEventArgs());
            else
            {
                SetDiffFocus(false);
                CommitMessage.Focus();
                RecordOperation(repository, UiText.Get("提交到 SVN"), UiText.Get("请输入提交说明。"), VcsOperationResult.NeedsAttention);
            }
        }, ready && validPaths && allTrackedChanges);
        AddDeleteUntrackedMenuItem(menu, repository, files, ready);
        var tracked = files.Where(file => file.Area != ChangeArea.Untracked).ToArray();
        if (tracked.Length > 0)
            AddMenuItem(menu, "FileContextDiscard", UiText.Get("撤销文件变更…"),
                async () => await WriteSelectionAsync(repository, "撤销文件变更",
                    token => VcsSvnFiles.ApplySvnFileCommandAsync(repository, ["revert"], tracked, token), tracked,
                    "还原所选项目的本地变更？撤销新增登记后，文件仍保留在磁盘上。"),
                ready && tracked.All(file => RepositoryCommit.CanCommitSvnFile(file) && LocalFilePath(repository, file.Path) is not null),
                tracked.Length == files.Length ? "Delete" : "");
        AddMenuItem(menu, "SvnFileContextResolve", UiText.Get("标记为已解决…"),
            async () => await WriteSelectionAsync(repository, "标记为已解决",
                token => VcsSvnFiles.ApplySvnFileCommandAsync(repository, ["resolve", "--accept", "working"], files, token), files,
                "将所选冲突标记为已解决，并保留工作副本中的内容？"),
            ready && validPaths && files.All(file => file.Area == ChangeArea.Conflict));
        var folders = files.Select(file => Path.GetDirectoryName(file.Path) is { Length: > 0 } folder ? folder : ".")
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var ignore = new MenuItem { Header = UiText.Get("忽略"), IsEnabled = ready && validPaths && allUntracked && folders.Length == 1 };
        AddMenuItem(ignore, "SvnFileContextIgnore", UiText.Get("加入目录的 svn:ignore"),
            async () => await WriteSelectionAsync(repository, "加入目录的 svn:ignore",
                token => VcsSvnFiles.IgnoreSvnFilesAsync(repository, files, folders[0], token)));
        menu.Items.Add(ignore);
        AddMenuItem(menu, "FileContextSavePatch", UiText.Get("另存为文件补丁…"),
            async () => await SavePatchAsync(repository, UiText.Get("保存文件补丁"),
                files.Length == 1 ? files[0].DisplayName + ".patch" : "changes.patch",
                (output, token) => PatchExport.ExportSvnWorkingPatchAsync(repository, files, output, token)),
            ready && validPaths && allTrackedChanges);
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "FileContextCopyRelative", UiText.Get("复制相对路径"),
            () => CopyContextText(string.Join(Environment.NewLine, files.Select(file => file.Path))), shortcut: "Ctrl+C");
        AddMenuItem(menu, "FileContextCopyPath", UiText.Get("复制完整路径"),
            () => CopyContextText(string.Join(Environment.NewLine, paths)), validPaths, "Ctrl+Shift+C");
    }

    private Task CopySvnFileUrlAsync(VcsRepository repository, Func<CancellationToken, Task<string>> resolve) =>
        RunGitFileQueryAsync(repository, UiText.Get("复制仓库地址"), async token =>
        {
            var url = await resolve(token);
            await Dispatcher.InvokeAsync(() => { if (!_closed) Clipboard.SetText(url); });
        }, TimeSpan.FromSeconds(25));
}
