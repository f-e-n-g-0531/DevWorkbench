using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private void PopulateGitFileMenu(ItemsControl menu, VcsRepository repository, VcsChange[] files, bool staged)
    {
        var single = files.Length == 1 ? files[0] : null;
        var submodules = files.Any(file => file.IsSubmodule);
        var fullPaths = files.Select(file => LocalFilePath(repository, file.Path)).ToArray();
        var fullPath = single is null ? null : fullPaths[0];
        var ready = !_closed && RepositoryMenuState.Ready;
        var ordinaryChanges = !submodules && files.All(file => !file.IsDirectory && file.Area != ChangeArea.Conflict);
        var tracked = files.Where(file => file.Area != ChangeArea.Untracked).ToArray();
        // A file-level discard must map one-to-one to the current selection.  Do not
        // silently remove untracked or staged rows from a mixed selection because the
        // user would then discard fewer files than were selected.
        var canDiscard = files.Length > 0 && (files.All(file => !file.IsSubmodule && file.Area == ChangeArea.Working)
            || files is [{ IsSubmodule: true, Area: ChangeArea.Working }]);

        if (single is { IsSubmodule: true } module)
            AddMenuItem(menu, "FileContextOpenSubmodule", UiText.Get("在新标签页打开子模块"),
                () => OpenSubmodule(repository, module.Path), ready && fullPath is not null && Directory.Exists(fullPath),
                "Ctrl+Shift+Alt+O");
        else if (!submodules)
            AddMenuItem(menu, "FileContextOpen", UiText.Get("打开文件"), () => OpenGitWorkingFile(repository, fullPath!),
                single is not null && File.Exists(fullPath), "Ctrl+Shift+Alt+O");

        if (!submodules)
        {
            var external = new MenuItem { Header = UiText.Get("外部对比"), IsEnabled = ready };
            AddMenuItem(external, "FileContextExternalDiff", UiText.Get("使用 Git 配置的工具"),
                async () => await RunGitFileQueryAsync(repository, UiText.Get("外部对比"),
                    token => VcsGitFiles.GitExternalDiffAsync(repository, files, token), TimeSpan.FromMinutes(30)),
                files.All(file => file.Area is ChangeArea.Working or ChangeArea.Staged));
            menu.Items.Add(external);
        }
        AddMenuItem(menu, "FileContextReveal", UiText.Get("在资源管理器中显示"), () => RevealFile(fullPath!),
            fullPath is not null && (File.Exists(fullPath) || Directory.Exists(fullPath)));
        menu.Items.Add(new Separator());

        if (!submodules)
            AddMenuItem(menu, "FileContextBlame", UiText.Get("逐行追踪 / 时间线…"),
                () => ShowGitWorkingFileDetails(repository, single!, blame: true),
                ready && single is { Area: ChangeArea.Working or ChangeArea.Staged, Status: not "A" } && File.Exists(fullPath));
        AddMenuItem(menu, "FileContextHistory", UiText.Get("文件历史…"),
            () => OpenFileHistory(repository, new("HEAD", single!.OldPath ?? single.Path)),
            ready && single is { Area: not ChangeArea.Untracked, Status: not "A" });
        if (single is { Area: ChangeArea.Conflict })
            AddMenuItem(menu, "FileContextResolve", UiText.Get("解决冲突…"),
                () => ResolveConflict(ResolveConflictButton, new RoutedEventArgs()), ready && ResolveConflictButton.IsEnabled);
        if (staged && single is { Status: not "D", IsSubmodule: false })
            AddMenuItem(menu, "FileContextSaveIndex", UiText.Get("暂存版本另存为…"), async () =>
                await SaveRepositoryFileAsync(repository, UiText.Get("另存为…"), single.DisplayName,
                    UiText.Get("所有文件 (*.*)|*.*"), (output, token) => VcsHistoryFiles.ExportHistoryFileAsync(repository,
                        new("", single.Path), output, token)), ready);
        menu.Items.Add(new Separator());

        if (staged)
        {
            AddMenuItem(menu, "FileContextStage", UiText.Get("取消暂存"),
                async () => await ChangeStageAsync(unstage: true), ready && UnstageButton.IsEnabled, "Enter");
            AddMenuItem(menu, "FileContextUnstageAll", UiText.Get("取消全部暂存"),
                async () => await UnstageAllAsync(repository), ready && _working is { HasConflicts: false });
        }
        else
        {
            AddUnstagedActions();
        }
        if (ordinaryChanges)
            AddMenuItem(menu, "FileContextSavePatch", UiText.Get("另存为文件补丁…"),
                async () => await SaveSelectedGitPatchAsync(repository, files), ready);
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "FileContextCopyRelative", UiText.Get("复制相对路径"),
            () => CopyContextText(string.Join(Environment.NewLine, files.Select(file => file.Path))), shortcut: "Ctrl+C");
        AddMenuItem(menu, "FileContextCopyPath", UiText.Get("复制完整路径"),
            () => CopyContextText(string.Join(Environment.NewLine, fullPaths)), fullPaths.All(path => path is not null), "Ctrl+Shift+C");

        void AddUnstagedActions()
        {
            AddMenuItem(menu, "FileContextStage", UiText.Get("暂存所选"),
                async () => await ChangeStageAsync(unstage: false), StageButton.IsEnabled, "Enter");
            AddDeleteUntrackedMenuItem(menu, repository, files, ready);
            if (tracked.Length > 0)
            {
                var discardTitle = tracked is [{ IsSubmodule: true }] ? "撤销子模块变更…" : "撤销文件变更…";
                AddMenuItem(menu, "FileContextDiscard", UiText.Get(discardTitle),
                    async () => await DiscardGitChangesAsync(repository, files), ready && canDiscard,
                    files.Length == 1 ? "Delete" : "");
            }
            menu.Items.Add(new Separator());
            AddMenuItem(menu, "FileContextStageAll", UiText.Get("暂存全部"), async () => await WriteSelectionAsync(repository, "暂存全部",
                token => VcsGitFiles.StageAllGitFilesAsync(repository, token)),
                ready && _working is { HasConflicts: false } state && state.Changes.Any(file => file.Area is ChangeArea.Working or ChangeArea.Untracked),
                "Ctrl+Shift+Alt+S");

            if (!submodules)
            {
                menu.Items.Add(new Separator());
                var ignore = new MenuItem { Header = UiText.Get("忽略"), IsEnabled = ready && files.All(file => file.Area == ChangeArea.Untracked) };
                AddMenuItem(ignore, "FileContextIgnoreShared", UiText.Get("加入 .gitignore"), async () => await WriteSelectionAsync(repository, "加入 .gitignore",
                    token => VcsGitFiles.IgnoreGitFilesAsync(repository, files, local: false, token)));
                AddMenuItem(ignore, "FileContextIgnoreLocal", UiText.Get("仅在本地忽略"), async () => await WriteSelectionAsync(repository, "仅在本地忽略",
                    token => VcsGitFiles.IgnoreGitFilesAsync(repository, files, local: true, token)));
                menu.Items.Add(ignore);
                var lfs = new MenuItem { Header = "LFS", IsEnabled = ready && ordinaryChanges };
                AddMenuItem(lfs, "FileContextLfsTrack", UiText.Get("使用 LFS 跟踪"), async () => await WriteSelectionAsync(repository, "使用 LFS 跟踪",
                    token => VcsGitFiles.TrackGitFilesWithLfsAsync(repository, files, token)));
                AddMenuItem(lfs, "FileContextLfsUntrack", UiText.Get("取消 LFS 跟踪模式…"),
                    async () => await RunGitActionAsync(GitAction.LfsUntrack, UiText.Get("取消 LFS 跟踪模式…"), targetRepository: repository));
                menu.Items.Add(lfs);
                menu.Items.Add(new Separator());
                AddMenuItem(menu, "FileContextStash", UiText.Format("贮藏 {0} 个文件…", files.Length),
                    async () => await StashGitChangesAsync(repository, files), ready && ordinaryChanges);
                AddStopTracking(menu, repository, files);
            }
        }
    }

    private bool HandleFileShortcut(KeyEventArgs e)
    {
        var staged = StagedFiles.IsKeyboardFocusWithin;
        if ((!staged && !ChangedFiles.IsKeyboardFocusWithin) || RepositoryTabs.SelectedItem is not VcsRepository repository)
            return false;

        var history = HistoryView.IsChecked == true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        var command = (key, modifiers) switch
        {
            (Key.Enter, ModifierKeys.None) => "FileContextStage",
            (Key.Delete, ModifierKeys.None) => "FileContextDiscard",
            (Key.C, ModifierKeys.Control) => "FileContextCopyRelative",
            (Key.C, ModifierKeys.Control | ModifierKeys.Shift) => "FileContextCopyPath",
            (Key.S, ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt) => "FileContextStageAll",
            (Key.O, ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt) => "FileContextOpen",
            _ => null
        };
        var files = (staged ? StagedFiles : ChangedFiles).SelectedItems.OfType<VcsChange>().ToArray();
        var deleteFolder = !staged && !history && command == "FileContextDiscard" && files.Length == 0;
        if (command is null || (files.Length == 0 && !deleteFolder))
            return false;
        if (deleteFolder || (!history && command == "FileContextDiscard" && files.Any(file => file.Area == ChangeArea.Untracked)))
        {
            if (files.Any(file => file.Area != ChangeArea.Untracked))
                return false;
            command = "FileContextDeleteUntracked";
        }
        if (!history && command == "FileContextOpen" && files is [{ IsSubmodule: true }])
            command = "FileContextOpenSubmodule";

        var menu = new ContextMenu();
        if (deleteFolder)
            AddGitFolderDeleteMenu(menu, repository);
        else if (history)
            PopulateHistoryFileMenu(menu, repository, files);
        else if (repository.Kind == RepositoryKind.Svn)
            PopulateSvnWorkingFileMenu(menu, repository, files);
        else
            PopulateGitFileMenu(menu, repository, files, staged);
        var item = menu.Items.OfType<MenuItem>().FirstOrDefault(item => AutomationProperties.GetAutomationId(item) == command);
        if (item?.IsEnabled != true)
            return false;
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        return e.Handled = true;
    }

    private void OpenGitWorkingFile(VcsRepository repository, string path)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
        {
            ShowGitFileError(repository, UiText.Get("打开文件"), error.Message);
        }
    }

    private async Task DiscardGitChangesAsync(VcsRepository repository, VcsChange[] files)
    {
        var module = files.Length == 1 && files[0].IsSubmodule ? files[0] : null;
        var title = UiText.Get(module is null ? "撤销文件变更" : "撤销子模块变更");
        var description = UiText.Get(module is null
            ? "撤销这些文件的未暂存变更？"
            : "清除子模块中已跟踪文件的本地变更，并检出父仓库暂存区记录的版本？");
        if (WorkbenchMessage.Show(Window.GetWindow(this), $"{description}\n\n{GitFileSelectionLabel(files)}", title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes
            || !Equals(RepositoryTabs.SelectedItem, repository) || !RepositoryMenuState.Ready)
            return;
        await RunWriteAsync(repository, title, async token =>
        {
            if (module is null)
                await VcsGitFiles.DiscardGitFilesAsync(repository, files, token);
            else
                await VcsGitFiles.DiscardGitSubmoduleAsync(repository, module.Path, token);
            return UiText.Format("{0}已完成。", title);
        });
    }

    private async Task StashGitChangesAsync(VcsRepository repository, VcsChange[] files)
    {
        var title = UiText.Get("贮藏所选文件");
        var confirmation = UiText.Get("贮藏这些文件？同一文件的已暂存变更也会进入贮藏。");
        if (WorkbenchMessage.Show(Window.GetWindow(this), $"{confirmation}\n\n{GitFileSelectionLabel(files)}", title,
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes
            || !Equals(RepositoryTabs.SelectedItem, repository) || !RepositoryMenuState.Ready)
            return;
        await RunWriteAsync(repository, title, token =>
            GitStashes.StashGitFilesAsync(repository, files, UiText.Format("贮藏 {0} 个文件", files.Length), token));
    }

    private Task SaveSelectedGitPatchAsync(VcsRepository repository, VcsChange[] files) =>
        SavePatchAsync(repository, UiText.Get("保存文件补丁"),
            files.Length == 1 ? files[0].DisplayName + ".patch" : "changes.patch",
            (output, token) => PatchExport.ExportGitFilePatchAsync(repository, files, output, token));

    private Task SavePatchAsync(VcsRepository repository, string title, string fileName,
        Func<Stream, CancellationToken, Task> export) =>
        SaveRepositoryFileAsync(repository, title, fileName, UiText.Get("补丁文件 (*.patch)|*.patch|所有文件 (*.*)|*.*"), export);

    private async Task SaveRepositoryFileAsync(VcsRepository repository, string title, string fileName, string filter,
        Func<Stream, CancellationToken, Task> export)
    {
        var dialog = new WorkbenchPathPicker(WorkbenchPathPicker.Mode.SaveFile)
        {
            Title = title, FileName = fileName,
            Filter = filter
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        var destination = dialog.FileName;
        await RunGitFileQueryAsync(repository, title, async token =>
        {
            var temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".DevWorkbench-{Guid.NewGuid():N}.tmp");
            try
            {
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
                    await export(output, token);
                token.ThrowIfCancellationRequested();
                File.Move(temporary, destination, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }, TimeSpan.FromSeconds(25));
    }

    private async Task RunGitFileQueryAsync(VcsRepository repository, string title, Func<CancellationToken, Task> operation,
        TimeSpan timeout)
    {
        try
        {
            using var request = new CancellationTokenSource(timeout);
            await Task.Run(() => operation(request.Token), request.Token);
            RecordOperation(repository, title, UiText.Format("{0}已完成。", title));
        }
        catch (OperationCanceledException)
        {
            ShowGitFileError(repository, title, UiText.Get("操作超时。"), VcsOperationResult.TimedOut);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or System.Runtime.InteropServices.ExternalException or System.Xml.XmlException)
        {
            ShowGitFileError(repository, title, error.Message);
        }
    }

    private void ShowGitFileError(VcsRepository repository, string title, string message,
        VcsOperationResult result = VcsOperationResult.Failed)
    {
        RecordOperation(repository, title, message, result);
    }

    private void ShowGitWorkingFileDetails(VcsRepository repository, VcsChange file, bool blame) =>
        ShowFileDetails(file.Path, blame ? "逐行追踪" : "文件历史",
            (mode, token) => VcsGitFiles.GitWorkingFileDetailsAsync(repository, file, mode == "逐行追踪", token));

    private void ShowFileDetails(string path, string initialTab, Func<string, CancellationToken, Task<string>> load)
    {
        var dialog = new WorkbenchDialog
        {
            Owner = Window.GetWindow(this), Title = $"{UiText.Get(initialTab)} · {path}",
            Width = 860, Height = 560, MinWidth = 450, MinHeight = 300,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        var tabs = new TabControl { Margin = new Thickness(10) };
        dialog.Content = tabs;
        using var request = new CancellationTokenSource();
        if (initialTab == "文件内容")
            AddTab(initialTab);
        if (initialTab != "文件历史")
            AddTab("逐行追踪");
        AddTab("文件历史");
        dialog.Closed += (_, _) => _ = request.CancelAsync();
        dialog.ShowDialog();

        void AddTab(string name)
        {
            var output = new TextBox
            {
                Text = UiText.Get("正在读取…"), IsReadOnly = true, FontFamily = new FontFamily("Consolas"),
                Padding = new Thickness(10), VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            output.Loaded += async (_, _) =>
            {
                if (output.Tag is not null)
                    return;
                output.Tag = true;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(25));
                try
                {
                    var text = await Task.Run(() => load(name, timeout.Token), timeout.Token);
                    output.Text = text.Length > 0 ? text : UiText.Get("此范围暂无历史记录。");
                }
                catch (OperationCanceledException)
                {
                    if (!request.IsCancellationRequested)
                        output.Text = UiText.Get("读取超时。");
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
                {
                    output.Text = error.Message;
                }
            };
            tabs.Items.Add(new TabItem { Header = UiText.Get(name), Content = output });
        }
    }

    private static string GitFileSelectionLabel(VcsChange[] files) =>
        string.Join(Environment.NewLine, files.Take(8).Select(file => file.Path)
            .Concat(files.Length > 8 ? [$"… ({files.Length})"] : Array.Empty<string>()));
}
