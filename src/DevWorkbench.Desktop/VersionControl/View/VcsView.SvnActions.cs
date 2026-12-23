using System.Xml;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private bool CanRunSvn(VcsRepository repository) => !_closed && RepositoryMenuState.Ready
        && repository.Kind == RepositoryKind.Svn && Equals(RepositoryTabs.SelectedItem, repository);

    private async void SwitchSvnBranch(object sender, RoutedEventArgs e) => await RunSvnActionAsync("SwitchBranch");

    internal async Task RunSvnActionAsync(string action)
    {
        if (RepositoryTabs.SelectedItem is not VcsRepository repository || !CanRunSvn(repository))
            return;
        switch (action)
        {
            case "Browse":
                await OpenSvnBrowserAsync(repository, null);
                break;
            case "SwitchBranch":
                await OpenSvnBrowserAsync(repository, "root");
                break;
            case "Incoming":
                if (ShowRepositoryOutput(repository, "检查远端更新", token => SvnOperations.SvnIncomingAsync(repository, token),
                        "更新工作副本") && CanRunSvn(repository))
                    await UpdateSvnAsync(repository);
                break;
            case "Details":
                ShowSvnDetails(repository, ".");
                break;
            case "CopyUrl":
                await CopySvnFileUrlAsync(repository, async token => (await SvnOperations.SvnLocationAsync(repository, token)).Url);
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

    private async Task OpenSvnBrowserAsync(VcsRepository repository, string? initialDirectory)
    {
        if (!CanRunSvn(repository)) return;
        if (initialDirectory == "root")
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                initialDirectory = (await SvnOperations.SvnLocationAsync(repository, timeout.Token)).Root;
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or InvalidDataException
                or UnauthorizedAccessException or System.ComponentModel.Win32Exception or XmlException)
            {
                RecordOperation(repository, UiText.Get("切换工作副本"),
                    error is OperationCanceledException ? UiText.Get("读取超时。") : error.Message,
                    error is OperationCanceledException ? VcsOperationResult.TimedOut : VcsOperationResult.Failed);
                return;
            }
            if (!CanRunSvn(repository)) return;
        }
        var browser = new SvnBrowserDialog(repository, CopyContextText, initialDirectory) { Owner = Window.GetWindow(this) };
        if (browser.ShowDialog() != true || !CanRunSvn(repository)) return;
        if (browser.Export is { } file)
            await SaveRepositoryFileAsync(repository, UiText.Get("另存为…"), file.Path,
                UiText.Get("所有文件 (*.*)|*.*"), (output, token) =>
                    VcsHistoryFiles.ExportHistoryFileAsync(repository, file, output, token));
        else if (browser.SwitchTarget is { } target)
            await ConfirmSvnAsync(repository, "切换工作副本", UiText.Format(
                "将整个工作副本从 {0} 切换到 {1}？本地修改会参与合并，可能产生冲突。",
                target.Location.Url, target.Directory),
                token => SvnOperations.SwitchSvnAsync(repository, target.Location, target.Directory, token), switchWorkingCopy: true);
    }

    private void AddSvnIncoming(ItemsControl menu, VcsRepository repository, string[] paths) =>
        AddMenuItem(menu, "SvnPathIncoming", UiText.Get("检查所选路径的远端更新…"), async () =>
        {
            if (ShowRepositoryOutput(repository, "检查远端更新", token => SvnOperations.SvnIncomingAsync(repository, token, paths),
                    "更新所选路径") && CanRunSvn(repository))
                await UpdateSvnPathsAsync(repository, paths);
        });

    private void AddSvnLists(ItemsControl menu, VcsRepository repository, VcsChange[] files)
    {
        var targets = files.Where(file => file.Area == ChangeArea.Working && file.Status is "M" or "A" or "R"
            && File.Exists(LocalFilePath(repository, file.Path))).ToArray();
        if (targets.Length == 0) return;
        var lists = new MenuItem { Header = UiText.Format("变更列表（{0} 个文件）", targets.Length) };
        AddMenuItem(lists, "SvnAssignList", UiText.Get("移入变更列表…"), async () =>
        {
            var dialog = new GitActionDialog(UiText.Get("移入变更列表"), GitFileSelectionLabel(targets), null, null,
                UiText.Get("变更列表名称"), null, null, true) { Owner = Window.GetWindow(this) };
            if (dialog.ShowDialog() == true && CanRunSvn(repository))
            {
                var name = dialog.Input;
                await WriteSelectionAsync(repository, "移入变更列表", token => VcsSvnFiles.ChangeSvnListAsync(repository, targets, name, token));
            }
        });
        AddMenuItem(lists, "SvnRemoveList", UiText.Get("从变更列表中移除…"), async () =>
            await WriteSelectionAsync(repository, "从变更列表中移除", token => VcsSvnFiles.ChangeSvnListAsync(repository, targets, null, token),
                targets, "移除以下文件的变更列表关联？文件内容和本地修改会保留。"));
        menu.Items.Add(lists);
    }

    private void ShowSvnDetails(VcsRepository repository, string path) =>
        ShowRepositoryOutput(repository, "信息与属性", token => SvnOperations.SvnDetailsAsync(repository, path, token));

    private async Task ConfirmSvnAsync(VcsRepository repository, string title, string prompt,
        Func<CancellationToken, Task<string>> operation, bool switchWorkingCopy = false)
    {
        var caption = UiText.Get(title);
        if (!CanRunSvn(repository) || WorkbenchMessage.Show(Window.GetWindow(this), $"{prompt}\n\n{repository.Path}",
                caption, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes
            || !CanRunSvn(repository)) return;
        await RunWriteAsync(repository, caption, async token =>
        {
            var result = await operation(token);
            return string.IsNullOrWhiteSpace(result) ? UiText.Format("{0}已完成。", caption) : result.TrimEnd();
        }, showResult: true, switchWorkingCopy: switchWorkingCopy);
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
            token => SvnOperations.ChangeSvnLockAsync(repository, path, unlock, token));
    }

    private Task UpdateSvnPathsAsync(VcsRepository repository, string[] paths) =>
        ConfirmSvnAsync(repository, "更新所选路径", UiText.Get("更新到最新修订？目录将递归更新，本地修改会参与合并。")
            + "\n\n" + string.Join('\n', paths), token => SvnOperations.UpdateSvnPathsAsync(repository, paths, token));

    private async Task ReverseSvnRevisionAsync(VcsRepository repository, VcsCommit commit)
    {
        SvnLocation? target = null;
        if (ShowRepositoryOutput(repository, "反向合并预览", async token =>
            {
                var location = await SvnOperations.SvnLocationAsync(repository, token);
                var result = await SvnOperations.ReverseSvnRevisionAsync(repository, commit.Id, location, preview: true, token);
                target = location;
                return result;
            }, "反向合并…") && target is not null)
            await ConfirmSvnAsync(repository, "反向合并", UiText.Format(
                "将 {0} 的反向变更合并到当前工作副本？此操作可能产生冲突，需要自行检查并提交。", commit.Abbreviation),
                token => SvnOperations.ReverseSvnRevisionAsync(repository, commit.Id, target, preview: false, token));
    }
}
