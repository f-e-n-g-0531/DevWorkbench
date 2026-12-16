using System.IO;
using System.Windows;
using System.Windows.Controls;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private bool CanRunSvn(VcsRepository repository) => !_closed && RepositoryMenuState.Ready
        && repository.Kind == RepositoryKind.Svn && Equals(RepositoryTabs.SelectedItem, repository);

    internal async Task RunSvnActionAsync(string action)
    {
        if (RepositoryTabs.SelectedItem is not VcsRepository repository || !CanRunSvn(repository))
            return;
        switch (action)
        {
            case "Browse":
                var browser = new SvnBrowserDialog(repository, CopyContextText) { Owner = Window.GetWindow(this) };
                if (browser.ShowDialog() != true || !CanRunSvn(repository)) return;
                if (browser.Export is { } file)
                    await SaveRepositoryFileAsync(repository, UiText.Get("另存为…"), file.Path,
                        UiText.Get("所有文件 (*.*)|*.*"), (output, token) =>
                            VcsReader.ExportHistoryFileAsync(repository, file, output, token));
                else if (browser.SwitchTarget is { } target)
                    await ConfirmSvnAsync(repository, "切换工作副本", UiText.Format(
                        "将整个工作副本从 {0} 切换到 {1}？本地修改会参与合并，可能产生冲突。",
                        target.Location.Url, target.Directory),
                        token => VcsReader.SwitchSvnAsync(repository, target.Location, target.Directory, token));
                break;
            case "Incoming":
                if (ShowSvnOutput(repository, "检查远端更新", token => VcsReader.SvnIncomingAsync(repository, token),
                        "更新工作副本") && CanRunSvn(repository))
                    await UpdateSvnAsync(repository);
                break;
            case "Details":
                ShowSvnDetails(repository, ".");
                break;
            case "CopyUrl":
                await CopySvnFileUrlAsync(repository, async token => (await VcsReader.SvnLocationAsync(repository, token)).Url);
                break;
            case "Cleanup":
                await ConfirmSvnAsync(repository, "清理工作副本",
                    UiText.Get("继续未完成的 SVN 操作并清理工作副本管理锁？请先关闭其他正在操作此目录的 SVN 客户端。未跟踪和已忽略的文件会保留。"),
                    token => RepositoryCommand.CheckedAsync(repository, token, "cleanup", "--", "."));
                break;
            case "Lock":
            case "Unlock":
                var picker = new WorkbenchPathPicker(WorkbenchPathPicker.Mode.OpenFile)
                {
                    Title = UiText.Get(action == "Lock" ? "锁定文件" : "解除文件锁"),
                    InitialDirectory = repository.Path
                };
                if (picker.ShowDialog(Window.GetWindow(this)) == true)
                    await ChangeSvnLockAsync(repository, Path.GetRelativePath(repository.Path, picker.FileName).Replace('\\', '/'),
                        action == "Unlock");
                break;
        }
    }

    private void ShowSvnDetails(VcsRepository repository, string path) =>
        ShowSvnOutput(repository, "信息与属性", token => VcsReader.SvnDetailsAsync(repository, path, token));

    private bool ShowSvnOutput(VcsRepository repository, string title, Func<CancellationToken, Task<string>> read,
        string? action = null)
    {
        if (!CanRunSvn(repository)) return false;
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

    private async Task ConfirmSvnAsync(VcsRepository repository, string title, string prompt,
        Func<CancellationToken, Task<string>> operation)
    {
        var caption = UiText.Get(title);
        if (!CanRunSvn(repository) || WorkbenchMessage.Show(Window.GetWindow(this), $"{prompt}\n\n{repository.Path}",
                caption, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes
            || !CanRunSvn(repository)) return;
        await RunWriteAsync(repository, caption, async token =>
        {
            var result = await operation(token);
            return string.IsNullOrWhiteSpace(result) ? UiText.Format("{0}已完成。", caption) : result.TrimEnd();
        }, showResult: true);
    }

    private Task ChangeSvnLockAsync(VcsRepository repository, string path, bool unlock)
    {
        if (LocalFilePath(repository, path) is null)
        {
            WorkbenchMessage.Show(Window.GetWindow(this), UiText.Get("请选择当前工作副本中的受控文件。"),
                "SVN", MessageBoxButton.OK, MessageBoxImage.Warning);
            return Task.CompletedTask;
        }
        return ConfirmSvnAsync(repository, unlock ? "解除文件锁" : "锁定文件",
            UiText.Format(unlock ? "在仓库中解除文件锁？\n{0}" : "在仓库中锁定文件？\n{0}", path),
            token => VcsReader.ChangeSvnLockAsync(repository, path, unlock, token));
    }

    private Task UpdateSvnPathsAsync(VcsRepository repository, string[] paths) =>
        ConfirmSvnAsync(repository, "更新所选路径", UiText.Get("更新到最新修订？目录将递归更新，本地修改会参与合并。")
            + "\n\n" + string.Join('\n', paths), token => VcsReader.UpdateSvnPathsAsync(repository, paths, token));

    private async Task ReverseSvnRevisionAsync(VcsRepository repository, VcsCommit commit)
    {
        if (ShowSvnOutput(repository, "反向合并预览",
                token => VcsReader.ReverseSvnRevisionAsync(repository, commit.Id, preview: true, token), "反向合并…"))
            await ConfirmSvnAsync(repository, "反向合并", UiText.Format(
                "将 {0} 的反向变更合并到当前工作副本？此操作可能产生冲突，需要自行检查并提交。", commit.Abbreviation),
                token => VcsReader.ReverseSvnRevisionAsync(repository, commit.Id, preview: false, token));
    }
}
