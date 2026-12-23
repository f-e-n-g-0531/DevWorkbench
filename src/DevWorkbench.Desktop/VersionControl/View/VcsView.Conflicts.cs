using System.ComponentModel;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private void UpdateConflictButton()
    {
        if (ResolveConflictButton is null)
            return;
        var conflict = _previewFile?.Area == ChangeArea.Conflict && HistoryView.IsChecked != true
            && RepositoryTabs.SelectedItem is VcsRepository { Kind: RepositoryKind.Git };
        ResolveConflictButton.Visibility = conflict ? Visibility.Visible : Visibility.Collapsed;
        ResolveConflictButton.IsEnabled = conflict && !_writing && !_openingGitAction;
    }

    private async void ResolveConflict(object sender, RoutedEventArgs e)
    {
        if (!ResolveConflictButton.IsEnabled || RepositoryTabs.SelectedItem is not VcsRepository repository
            || _previewFile is not { } file)
            return;
        _openingGitAction = true;
        NotifyRepositoryMenuChanged();
        UpdateConflictButton();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var conflict = await VcsConflicts.GitConflictAsync(repository, file, timeout.Token);
            if (_closed || !Equals(RepositoryTabs.SelectedItem, repository) || _previewFile != file)
                return;
            var dialog = CreateConflictDialog(file, conflict, out var sources, out var editor);
            if (dialog.ShowDialog() != true || sources.SelectedItem is not ConflictSide side)
                return;
            var resolution = side.Stage == -1 ? editor.Text : null;
            await RunWriteAsync(repository, UiText.Get("解决冲突"), async token =>
            {
                await VcsConflicts.ResolveGitConflictAsync(repository, file, conflict, side, token, resolution);
                return UiText.Format("已暂存冲突解决结果 · {0}", file.Path);
            });
        }
        catch (OperationCanceledException)
        {
            RecordOperation(repository, UiText.Get("解决冲突"), UiText.Get("读取冲突版本超时。"), VcsOperationResult.TimedOut);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
        {
            RecordOperation(repository, UiText.Get("解决冲突"), error.Message, VcsOperationResult.Failed);
        }
        finally
        {
            _openingGitAction = false;
            NotifyRepositoryMenuChanged();
            UpdateConflictButton();
        }
    }

    private Window CreateConflictDialog(VcsChange file, GitConflict conflict, out ComboBox sources, out TextBox editor)
    {
        var choices = conflict.Sides.Where(side => side.Stage != 1).ToList();
        if (conflict.EditableText is not null)
            choices.Add(new(-1, UiText.Get("使用编辑结果"), null, ""));
        var picker = new ComboBox
        {
            ItemsSource = choices,
            DisplayMemberPath = nameof(ConflictSide.Label), SelectedIndex = -1, MinWidth = 165, Margin = new(0, 0, 8, 0)
        };
        sources = picker;
        var tabs = new TabControl { Margin = new(0, 0, 0, 10) };
        foreach (var side in conflict.Sides.Where(side => side.Stage != 0))
            tabs.Items.Add(new TabItem { Header = side.Label, Content = new TextBox
            {
                Text = side.Text, IsReadOnly = true,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
            } });
        var workingEditor = new TextBox { Text = conflict.EditableText, AcceptsReturn = true, AcceptsTab = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
        editor = workingEditor;
        if (conflict.EditableText is not null)
        {
            var panel = new DockPanel();
            var controls = new WrapPanel { Margin = new(0, 0, 0, 6) };
            DockPanel.SetDock(controls, Dock.Top);
            foreach (var (action, label) in new[] { ("ours", UiText.Get("本块取 Ours")), ("theirs", UiText.Get("本块取 Theirs")), ("both", UiText.Get("本块保留两侧")) })
            {
                var button = new Button { Content = label, Padding = new(8, 3, 8, 3), Margin = new(0, 0, 6, 0) };
                button.Click += (_, _) =>
                {
                    try
                    {
                        var block = ConflictMarkers.AtOrAfter(workingEditor.Text ?? "", workingEditor.CaretIndex, action);
                        if (block is not { } edit)
                            return;
                        workingEditor.Select(edit.Start, edit.Length);
                        workingEditor.SelectedText = edit.Replacement;
                        workingEditor.CaretIndex = edit.Start + edit.Replacement.Length;
                        workingEditor.Focus();
                        picker.SelectedItem = choices[^1];
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        workingEditor.Focus();
                    }
                };
                controls.Children.Add(button);
            }
            panel.Children.Add(controls);
            panel.Children.Add(workingEditor);
            tabs.Items.Add(new TabItem { Header = UiText.Get("编辑工作文件"), Content = panel });
        }
        var window = new WorkbenchDialog
        {
            Owner = Window.GetWindow(this), Title = UiText.Format("解决冲突 · {0}", file.Path), Width = 750, Height = 510,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        var layout = new DockPanel { Margin = new(12) };
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(buttons, Dock.Bottom);
        var confirm = new Button { Content = UiText.Get("采用所选版本并暂存"), IsEnabled = false, Padding = new(8, 3, 8, 3) };
        var cancel = new Button { Content = UiText.Get("取消"), IsCancel = true, Margin = new(8, 0, 0, 0), Padding = new(8, 3, 8, 3) };
        picker.SelectionChanged += (_, _) => confirm.IsEnabled = picker.SelectedItem is ConflictSide;
        confirm.Click += (_, _) => window.DialogResult = true;
        buttons.Children.Add(picker);
        buttons.Children.Add(confirm);
        buttons.Children.Add(cancel);
        layout.Children.Add(buttons);
        layout.Children.Add(tabs);
        window.Content = layout;
        return window;
    }
}
