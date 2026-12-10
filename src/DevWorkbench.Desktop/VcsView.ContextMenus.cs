using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Microsoft.Win32;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private void SetUpContextMenus()
    {
        Attach(ChangedFiles, FileMenu);
        Attach(StagedFiles, FileMenu);
        Attach(SideBySide, DiffMenu);
        Attach(RawDiff, DiffMenu);

        static void Attach(Control owner, Action<Control, ContextMenu> populate)
        {
            var menu = new ContextMenu { PlacementTarget = owner };
            owner.ContextMenu = menu;
            owner.ContextMenuOpening += (_, e) =>
            {
                if (owner is ItemsControl list)
                {
                    var target = e.CursorLeft < 0 ? Keyboard.FocusedElement : Mouse.DirectlyOver;
                    var row = target is DependencyObject element ? ItemsControl.ContainerFromElement(list, element) : null;
                    if (row is not ListBoxItem { Content: VcsChange } && row is not DataGridRow { Item: DiffLine })
                    {
                        e.Handled = true;
                        return;
                    }
                    // Keep a multi-selection when opening the menu on one of its rows.
                    if (row is ListBoxItem { IsSelected: false } fileRow)
                        ((ListBox)list).SelectedItem = fileRow.Content;
                    if (row is DataGridRow { IsSelected: false } diffRow)
                        ((DataGrid)list).SelectedItem = diffRow.Item;
                }

                menu.Items.Clear();
                populate(owner, menu);
                e.Handled = menu.Items.Count == 0;
            };
        }
    }

    private void FileMenu(Control owner, ContextMenu menu)
    {
        var list = (ListBox)owner;
        var selected = list.SelectedItems.OfType<VcsChange>().ToArray();
        if (selected.Length == 0 || RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;

        var staged = ReferenceEquals(list, StagedFiles);
        var button = staged ? UnstageButton : StageButton;
        if (HistoryView.IsChecked != true)
        {
            AddMenuItem(menu, "FileContextStage", (string)button.Content,
                async () => await ChangeStageAsync(staged), button.IsEnabled);
            menu.Items.Add(new Separator());
        }
        AddMenuItem(menu, "FileContextCopyRelative", "复制相对路径",
            () => CopyContextText(string.Join(Environment.NewLine, selected.Select(file => file.Path))));
        var localPaths = selected.Select(file => LocalFilePath(repository, file.Path)).ToArray();
        AddMenuItem(menu, "FileContextCopyPath", "复制完整路径",
            () => CopyContextText(string.Join(Environment.NewLine, localPaths)), localPaths.All(path => path is not null));
        if (localPaths is [string path])
        {
            AddMenuItem(menu, "FileContextReveal", "在资源管理器中显示", () => RevealFile(path),
                File.Exists(path) || Directory.Exists(path));
        }
    }

    private void DiffMenu(Control owner, ContextMenu menu)
    {
        if (ReferenceEquals(owner, RawDiff))
        {
            menu.Items.Add(new MenuItem { Header = "复制选中文本", Command = ApplicationCommands.Copy, CommandTarget = RawDiff });
            menu.Items.Add(new MenuItem { Header = "全选", Command = ApplicationCommands.SelectAll, CommandTarget = RawDiff });
        }
        else if (ApplyHunkButton.Visibility == Visibility.Visible)
        {
            AddMenuItem(menu, "DiffContextApplyLines", (string)ApplyLinesButton.Content,
                async () => await ApplyDiffSelection(linesOnly: true), ApplyLinesButton.IsEnabled);
            AddMenuItem(menu, "DiffContextApplyHunk", (string)ApplyHunkButton.Content,
                async () => await ApplyDiffSelection(linesOnly: false), ApplyHunkButton.IsEnabled);
            if (_previewFile?.Area == ChangeArea.Working)
            {
                AddMenuItem(menu, "DiffContextDiscardLines", "撤销所选行…",
                    async () => await ApplyDiffSelection(linesOnly: true, discard: true), ApplyLinesButton.IsEnabled);
                AddMenuItem(menu, "DiffContextDiscardHunk", "撤销变更块…",
                    async () => await ApplyDiffSelection(linesOnly: false, discard: true), ApplyHunkButton.IsEnabled);
            }
        }

        var patch = RawDiff.Text;
        if (!_hasDiff || _refreshingPreview || _previewPatch is not { IsRaw: true } source
            || _previewFile is not { Area: not ChangeArea.Untracked and not ChangeArea.Conflict } file
            || !(source.Content.StartsWith("diff --git ", StringComparison.Ordinal) || source.Content.StartsWith("Index: ", StringComparison.Ordinal))
            || source.Content.Split('\n').Any(line => line.StartsWith("Binary files ", StringComparison.Ordinal)
                || line.StartsWith("Cannot display:", StringComparison.Ordinal)))
            return;

        if (menu.Items.Count > 0)
            menu.Items.Add(new Separator());
        AddMenuItem(menu, "DiffContextCopyPatch", "复制文件补丁", () => CopyContextText(patch), !_patchDecodingErrors);
        AddMenuItem(menu, "DiffContextSavePatch", "另存为文件补丁…", async () =>
        {
            var repository = RepositoryTabs.SelectedItem as VcsRepository;
            var dialog = new SaveFileDialog
            {
                Title = "另存为文件补丁", FileName = file.DisplayName + ".patch",
                Filter = "补丁文件 (*.patch)|*.patch|所有文件 (*.*)|*.*"
            };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true)
                return;
            try
            {
                await File.WriteAllBytesAsync(dialog.FileName, source.GetBytes());
                RecordOperation(repository, "保存文件补丁", "已保存文件补丁。");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                RecordOperation(repository, "保存文件补丁", error.Message, VcsOperationResult.Failed);
            }
        });
    }

    private static void AddMenuItem(ContextMenu menu, string id, string title, Action action, bool enabled = true)
    {
        var item = new MenuItem { Header = title, IsEnabled = enabled };
        AutomationProperties.SetAutomationId(item, id);
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    private void CopyContextText(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (ExternalException error)
        {
            RecordOperation(RepositoryTabs.SelectedItem as VcsRepository, "复制到剪贴板",
                $"无法复制到剪贴板。{error.Message}", VcsOperationResult.Failed);
        }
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
            RecordOperation(RepositoryTabs.SelectedItem as VcsRepository, "定位文件", error.Message, VcsOperationResult.Failed);
        }
    }
}
