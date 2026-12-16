using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private void SetUpContextMenus()
    {
        Attach(ChangedFiles, FileMenu);
        Attach(StagedFiles, FileMenu);
        Attach(CommitList, CommitMenu);
        ChangedFiles.PreviewMouseDown += HandleFileDoubleClick;
        StagedFiles.PreviewMouseDown += HandleFileDoubleClick;
        CommitList.PreviewMouseDown += ShowCommitOnDoubleClick;
        var commitMenu = new ContextMenu();
        AddMenuItem(commitMenu, "PendingCommitAiReview", UiText.Get("AI 代码审查"), ReviewPendingCommit);
        CommitButton.ContextMenu = commitMenu;
        ContextMenuService.SetShowOnDisabled(CommitButton, true);
        CommitButton.ContextMenuOpening += (_, e) => e.Handled = PendingReviewFiles().Length == 0;
        Attach(SideBySide, DiffMenu);
        Attach(RawDiff, DiffMenu);

        void Attach(Control owner, Action<Control, ContextMenu> populate)
        {
            var menu = new ContextMenu { PlacementTarget = owner };
            owner.ContextMenu = menu;
            owner.ContextMenuOpening += (_, e) =>
            {
                var target = e.CursorLeft < 0 ? Keyboard.FocusedElement : Mouse.DirectlyOver;
                object? clickedFolder = null;
                if (owner is ItemsControl list)
                {
                    var row = target is DependencyObject element ? ItemsControl.ContainerFromElement(list, element) : null;
                    if (row is not ListBoxItem { Content: VcsChange or ChangeFolder } && row is not DataGridRow { Item: DiffLine or HistoryRow }
                        && !(ReferenceEquals(owner, SideBySide) && HasDiffTextSelection))
                    {
                        e.Handled = true;
                        return;
                    }
                    // Keep a multi-selection when opening the menu on one of its rows.
                    if (row is ListBoxItem { IsSelected: false } fileRow)
                        ((ListBox)list).SelectedItem = fileRow.Content;
                    if (row is ListBoxItem { Content: ChangeFolder or VcsChange { IsDirectory: true } } folderRow)
                        clickedFolder = folderRow.Content;
                    if (row is DataGridRow { IsSelected: false } diffRow
                        && (!ReferenceEquals(list, SideBySide) || !IsDiffTextRowSelected(diffRow.GetIndex())))
                        ((DataGrid)list).SelectedItem = diffRow.Item;
                }

                menu.Tag = clickedFolder ?? FindDiffTextBox(target as DependencyObject);
                menu.Items.Clear();
                populate(owner, menu);
                e.Handled = menu.Items.Count == 0;
            };
        }
    }

    private static bool IsRowDoubleClick(FrameworkElement row, MouseButtonEventArgs e) => IsRowClick(row, e, 2);

    private static bool IsRowClick(FrameworkElement row, MouseButtonEventArgs e, int count)
    {
        if (e.ClickCount != count || e.ChangedButton != MouseButton.Left || Keyboard.Modifiers != ModifierKeys.None)
            return false;
        for (var node = e.OriginalSource as DependencyObject; node is not null; node =
            node is Visual or Visual3D ? VisualTreeHelper.GetParent(node) : (node as FrameworkContentElement)?.Parent)
        {
            if (ReferenceEquals(node, row))
                return true;
            if (node is ButtonBase or ScrollBar or TextBoxBase or TreeViewItem or ListBoxItem or DataGridRow)
                return false;
        }
        return false;
    }

    private async void HandleFileDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || _closed || !RepositoryMenuState.Ready || sender is not ListBox list
            || e.OriginalSource is not DependencyObject hit
            || ItemsControl.ContainerFromElement(list, hit) is not ListBoxItem { Content: VcsChange file } row
            || !IsRowDoubleClick(row, e) || RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;

        if (HistoryView.IsChecked == true)
        {
            var commit = (CommitList.SelectedItem as HistoryRow)?.Commit;
            var parent = repository.Kind == RepositoryKind.Git && commit is not null ? SelectedGitParent(commit) : null;
            var (before, after) = HistoryFileVersions(repository, file, commit, parent, ActiveComparison);
            e.Handled = OpenHistoryFile(repository, file, after ?? before, CurrentDiffEncoding);
            return;
        }

        if (repository.Kind == RepositoryKind.Git)
        {
            e.Handled = true;
            if (list.SelectedItems.Count != 1 || !Equals(list.SelectedItem, file))
            {
                list.UnselectAll();
                list.SelectedItem = file;
            }
            await ChangeStageAsync(unstage: ReferenceEquals(list, StagedFiles));
            return;
        }

        if (file.IsSubmodule)
        {
            e.Handled = true;
            OpenSubmodule(repository, file.Path);
        }
        else if (LocalFilePath(repository, file.Path) is { } path && File.Exists(path))
        {
            e.Handled = true;
            OpenGitWorkingFile(repository, path);
        }
    }

    private void ShowCommitOnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || _closed || !RepositoryMenuState.Ready || _revisionPair is not null
            || e.OriginalSource is not DependencyObject hit
            || ItemsControl.ContainerFromElement(CommitList, hit) is not DataGridRow { Item: HistoryRow commit } row
            || !IsRowDoubleClick(row, e) || CommitList.SelectedItems.Count != 1
            || !ReferenceEquals(CommitList.SelectedItem, commit))
            return;

        e.Handled = true;
        CommitDetails.IsChecked = true;
    }

    private void FileMenu(Control owner, ContextMenu menu)
    {
        var list = (ListBox)owner;
        if (RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;
        var staged = ReferenceEquals(list, StagedFiles);
        var history = !staged && HistoryView.IsChecked == true;
        if (FolderPath(menu.Tag) is { } folder)
        {
            var selection = list.SelectedItems.Cast<object>().Select(FolderPath).ToArray();
            var folders = selection.Length > 0 && selection.All(path => path is not null)
                ? selection.OfType<string>().ToArray() : [folder];
            PopulateChangeFolderMenu(menu, repository, folders, staged, history);
            return;
        }
        var selected = list.SelectedItems.OfType<VcsChange>().ToArray();
        if (selected.Length == 0)
        {
            if (list == ChangedFiles)
                AddGitFolderDeleteMenu(menu, repository);
            return;
        }
        if (history)
        {
            PopulateHistoryFileMenu(menu, repository, selected);
            return;
        }
        AddMenuItem(menu, "FileContextAiReview", UiText.Get("AI 代码审查"),
            () => ReviewFiles(repository, selected), !_closed && RepositoryMenuState.Ready);
        menu.Items.Add(new Separator());
        if (repository.Kind == RepositoryKind.Svn)
        {
            PopulateSvnWorkingFileMenu(menu, repository, selected);
            return;
        }
        if (!staged && HistoryView.IsChecked != true && repository.Kind == RepositoryKind.Git)
        {
            PopulateGitUnstagedMenu(menu, repository, selected);
            return;
        }
        var button = staged ? UnstageButton : StageButton;
        if (HistoryView.IsChecked != true)
        {
            AddMenuItem(menu, "FileContextStage", (string)button.Content,
                async () => await ChangeStageAsync(staged), button.IsEnabled);
            if (selected is [VcsChange { IsSubmodule: true } module])
                AddMenuItem(menu, "FileContextOpenSubmodule", UiText.Get("打开子模块仓库"),
                    () => OpenSubmodule(repository, module.Path), RepositoryMenuState.Ready);
            menu.Items.Add(new Separator());
        }
        AddMenuItem(menu, "FileContextCopyRelative", UiText.Get("复制相对路径"),
            () => CopyContextText(string.Join(Environment.NewLine, selected.Select(file => file.Path))));
        var localPaths = selected.Select(file => LocalFilePath(repository, file.Path)).ToArray();
        AddMenuItem(menu, "FileContextCopyPath", UiText.Get("复制完整路径"),
            () => CopyContextText(string.Join(Environment.NewLine, localPaths)), localPaths.All(path => path is not null));
        if (localPaths is [string path])
        {
            AddMenuItem(menu, "FileContextReveal", UiText.Get("在资源管理器中显示"), () => RevealFile(path),
                File.Exists(path) || Directory.Exists(path));
        }
    }

    private void DiffMenu(Control owner, ContextMenu menu)
    {
        if (ReferenceEquals(owner, RawDiff))
        {
            menu.Items.Add(new MenuItem { Header = UiText.Get("复制选中文本"), Command = ApplicationCommands.Copy, CommandTarget = RawDiff });
            menu.Items.Add(new MenuItem { Header = UiText.Get("全选"), Command = ApplicationCommands.SelectAll, CommandTarget = RawDiff });
        }
        else
        {
            var text = SelectedDiffText() ?? (menu.Tag is DiffCodeTextBox { SelectionLength: > 0 } box ? box.SelectedSourceText : null);
            if (!string.IsNullOrEmpty(text))
                AddMenuItem(menu, "DiffContextCopyText", UiText.Get("复制选中文本"), () => CopyContextText(text), shortcut: "Ctrl+C");
            if (OldDiffColumn.Visibility == Visibility.Visible)
            {
                AddMenuItem(menu, "DiffContextCopyBefore", UiText.Get("复制所选行（之前）"), () => CopyDiffRows("Before"));
                AddMenuItem(menu, "DiffContextCopyAfter", UiText.Get("复制所选行（之后）"), () => CopyDiffRows("After"));
            }
            else
                AddMenuItem(menu, "DiffContextCopyLines", UiText.Get("复制所选行"), () => CopyDiffRows(null));
            AddMenuItem(menu, "DiffContextSelectAll", UiText.Get("全选"), SelectAllDiffRows, shortcut: "Ctrl+A");
        }

        if (ReferenceEquals(owner, SideBySide) && SelectedDiffActions() is { } actions)
        {
            var staged = _previewFile?.Area == ChangeArea.Staged;
            var hasChanges = actions.Changes.Length > 0;
            menu.Items.Add(new Separator());
            AddMenuItem(menu, "DiffContextApplyLines", UiText.Get(staged ? "取消暂存所选行" : "暂存所选行"),
                async () => await ApplyDiffSelection(linesOnly: true), hasChanges);
            AddMenuItem(menu, "DiffContextApplyHunk", UiText.Get(staged ? "取消暂存此块" : "暂存此块"),
                async () => await ApplyDiffSelection(linesOnly: false), actions.Hunk >= 0);
            if (!staged)
            {
                AddMenuItem(menu, "DiffContextDiscardLines", UiText.Get("撤销所选行…"),
                    async () => await ApplyDiffSelection(linesOnly: true, discard: true), hasChanges);
                AddMenuItem(menu, "DiffContextDiscardHunk", UiText.Get("撤销变更块…"),
                    async () => await ApplyDiffSelection(linesOnly: false, discard: true), actions.Hunk >= 0);
            }
        }

        var patch = _decodedDiffText;
        if (!_hasDiff || _refreshingPreview || _loadedDiffOptions.IgnoreWhitespace || _previewPatch is not { IsRaw: true } source
            || _previewFile is not { Area: not ChangeArea.Untracked and not ChangeArea.Conflict } file
            || !(source.Content.StartsWith("diff --git ", StringComparison.Ordinal) || source.Content.StartsWith("Index: ", StringComparison.Ordinal))
            || source.Content.Split('\n').Any(line => line.StartsWith("Binary files ", StringComparison.Ordinal)
                || line.StartsWith("Cannot display:", StringComparison.Ordinal)))
            return;

        if (menu.Items.Count > 0)
            menu.Items.Add(new Separator());
        AddMenuItem(menu, "DiffContextCopyPatch", UiText.Get("复制文件补丁"), () => CopyContextText(patch), !_patchDecodingErrors);
        AddMenuItem(menu, "DiffContextSavePatch", UiText.Get("另存为文件补丁…"), async () =>
        {
            var repository = RepositoryTabs.SelectedItem as VcsRepository;
            var dialog = new WorkbenchPathPicker(WorkbenchPathPicker.Mode.SaveFile)
            {
                Title = UiText.Get("另存为文件补丁"), FileName = file.DisplayName + ".patch",
                Filter = UiText.Get("补丁文件 (*.patch)|*.patch|所有文件 (*.*)|*.*")
            };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true)
                return;
            try
            {
                await File.WriteAllBytesAsync(dialog.FileName, source.GetBytes());
                RecordOperation(repository, UiText.Get("保存文件补丁"), UiText.Get("已保存文件补丁。"));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                RecordOperation(repository, UiText.Get("保存文件补丁"), error.Message, VcsOperationResult.Failed);
            }
        });
    }

    private void HandleDiffSelectionShortcut(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control)
            return;

        if (e.Key == Key.A)
            SelectAllDiffRows();
        else if (e.Key is Key.C or Key.Insert)
            CopyFormattedDiff(e.OriginalSource as DependencyObject);
        else
            return;
        e.Handled = true;
    }

    private void CopyFormattedDiff(DependencyObject? source)
    {
        var text = FindDiffTextBox(source);
        if (SelectedDiffText() is { Length: > 0 } range)
            CopyContextText(range);
        else if (text is DiffCodeTextBox { SelectionLength: > 0 } box)
            CopyContextText(box.SelectedSourceText);
        else
        {
            var side = OldDiffColumn.Visibility == Visibility.Visible
                ? (text?.Tag as string ?? (SideBySide.CurrentColumn == OldDiffColumn ? "Before" : "After"))
                : null;
            CopyDiffRows(side);
        }
    }

    private void CopyDiffRows(string? side)
    {
        var selected = SideBySide.SelectedItems.OfType<DiffLine>().ToHashSet(ReferenceEqualityComparer.Instance);
        var lines = SideBySide.Items.OfType<DiffLine>().Where(selected.Contains);
        var text = side switch
        {
            "Before" => lines.Where(line => line.LeftNumber is not null).Select(line => line.Left),
            "After" => lines.Where(line => line.RightNumber is not null).Select(line => line.Right),
            _ => lines.Select(line => line.InlineText)
        };
        var result = text.ToArray();
        if (result.Length > 0)
            CopyContextText(string.Join(Environment.NewLine, result));
    }

    private static TextBox? FindDiffTextBox(DependencyObject? hit)
    {
        for (var node = hit; node is not null && node is not DataGridRow; node = node is Visual visual
            ? VisualTreeHelper.GetParent(visual) : (node as FrameworkContentElement)?.Parent)
        {
            if (node is TextBox textBox)
                return textBox;
        }
        return null;
    }

    private static MenuItem AddMenuItem(ItemsControl menu, string id, string title, Action action, bool enabled = true,
        string shortcut = "")
    {
        var item = new MenuItem { Header = title, IsEnabled = enabled, InputGestureText = shortcut };
        AutomationProperties.SetAutomationId(item, id);
        item.Click += (_, _) => action();
        menu.Items.Add(item);
        return item;
    }

    private void CopyContextText(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (ExternalException error)
        {
            RecordOperation(RepositoryTabs.SelectedItem as VcsRepository, UiText.Get("复制到剪贴板"),
                UiText.Format("无法复制到剪贴板。{0}", error.Message), VcsOperationResult.Failed);
        }
    }

    private void AddGitFolderDeleteMenu(ContextMenu menu, VcsRepository repository, string[]? folders = null)
    {
        if (HistoryView.IsChecked == true || repository.Kind != RepositoryKind.Git || _working is null)
            return;

        folders ??= ChangedFiles.SelectedItems.Cast<object>().Select(FolderPath).OfType<string>().ToArray();
        var files = _working.Changes.Where(file => file is { Area: ChangeArea.Untracked, IsDirectory: false, IsSubmodule: false }
            && folders.Any(folder => VcsReader.IsWithinGitFolder(file.Path, folder))).ToArray();
        if (files.Length == 0)
            return;

        var title = UiText.Get("删除文件夹中的未跟踪文件");
        AddMenuItem(menu, "FileContextDeleteUntracked", title + "…", async () =>
        {
            if (!CanDelete())
                return;
            var prompt = UiText.Get("永久删除以下未跟踪文件？已跟踪和已忽略的内容会保留，删空的目录会移除。");
            if (WorkbenchMessage.Show(Window.GetWindow(this), $"{prompt}\n\n{GitFileSelectionLabel(files)}", title,
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes
                || !CanDelete())
                return;
            await RunWriteAsync(repository, title, async token =>
            {
                await VcsReader.DeleteUntrackedGitFolderFilesAsync(repository, folders, files, token);
                return UiText.Format("已删除 {0} 个未跟踪项。", files.Length);
            });
        }, CanDelete(), "Delete");

        bool CanDelete() => !_closed && HistoryView.IsChecked != true && Equals(RepositoryTabs.SelectedItem, repository)
            && RepositoryMenuState.Ready;
    }

    private void AddDeleteUntrackedMenuItem(ContextMenu menu, VcsRepository repository, VcsChange[] files, bool ready)
    {
        var untracked = files.Where(file => file.Area == ChangeArea.Untracked).ToArray();
        if (untracked.Length == 0)
            return;

        var folders = untracked.Count(file => file.IsDirectory);
        var title = UiText.Get(folders == 0 ? "删除未跟踪文件" :
            folders == untracked.Length ? "删除未跟踪文件夹" : "删除未跟踪文件和文件夹");
        AddMenuItem(menu, "FileContextDeleteUntracked", title + "…", async () =>
        {
            if (_closed || HistoryView.IsChecked == true || !Equals(RepositoryTabs.SelectedItem, repository) || !RepositoryMenuState.Ready)
                return;
            var prompt = UiText.Get(folders == 0 ? "永久删除以下未跟踪文件？" :
                "永久删除以下未跟踪项？所选文件夹及其全部内容将从磁盘删除，无法撤销。");
            var paths = string.Join(Environment.NewLine, untracked.Select(file => file.IsDirectory ? file.Path.TrimEnd('/') + "/" : file.Path));
            if (WorkbenchMessage.Show(Window.GetWindow(this), $"{prompt}\n\n{paths}", title,
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes
                || _closed || HistoryView.IsChecked == true || !Equals(RepositoryTabs.SelectedItem, repository) || !RepositoryMenuState.Ready)
                return;
            await RunWriteAsync(repository, title, async token =>
            {
                await VcsReader.DeleteUntrackedFilesAsync(repository, untracked, token);
                return UiText.Format("已删除 {0} 个未跟踪项。", untracked.Length);
            });
        }, ready && untracked.All(file => !file.IsSubmodule && LocalFilePath(repository, file.Path) is { } path
            && (file.IsDirectory ? Directory.Exists(path) : File.Exists(path))),
            untracked.Length == files.Length ? "Delete" : "");
    }

    private static string? LocalFilePath(VcsRepository repository, string name)
    {
        if (name.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            return null;
        var path = Path.GetFullPath(name, repository.Path);
        var relative = Path.GetRelativePath(repository.Path, path);
        return Path.IsPathRooted(relative) || relative == ".."
            || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ? null : path;
    }

    private void RevealFile(string path)
    {
        try
        {
            using var explorer = Process.Start(new ProcessStartInfo("explorer.exe")
            {
                Arguments = Directory.Exists(path) ? $"\"{Path.TrimEndingDirectorySeparator(path)}\"" : $"/select,\"{path}\"",
                UseShellExecute = true
            });
        }
        catch (Win32Exception error)
        {
            RecordOperation(RepositoryTabs.SelectedItem as VcsRepository, UiText.Get("定位文件"), error.Message, VcsOperationResult.Failed);
        }
    }
}
